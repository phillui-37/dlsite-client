namespace DlsiteClient.App

open System
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices
open System.Threading
open Avalonia
open Avalonia.Media
open DlsiteClient.Core.Services
open DlsiteClient.App.Services

module Program =

    [<DllImport("user32.dll", CharSet = CharSet.Unicode)>]
    extern int private MessageBoxW(nativeint hWnd, string text, string caption, uint32 typ)

    let private showFatal (title: string) (msg: string) =
        Console.Error.WriteLine(String.Concat(title, ": ", msg))
        if RuntimeInformation.IsOSPlatform OSPlatform.Windows then
            MessageBoxW(0n, msg, title, 0x10u) |> ignore
        elif RuntimeInformation.IsOSPlatform OSPlatform.OSX then
            try
                let psi =
                    ProcessStartInfo(
                        FileName = "/usr/bin/osascript",
                        UseShellExecute = false,
                        CreateNoWindow = true)
                psi.ArgumentList.Add("-e")
                psi.ArgumentList.Add("on run argv\ndisplay alert (item 1 of argv) message (item 2 of argv) as critical\nend run")
                psi.ArgumentList.Add("--")
                psi.ArgumentList.Add(title)
                psi.ArgumentList.Add(msg)
                use p = Process.Start(psi)
                if not (isNull p) then p.WaitForExit(15_000) |> ignore
            with _ -> ()
        else
            try
                let psi =
                    ProcessStartInfo(
                        FileName = "zenity",
                        UseShellExecute = false,
                        CreateNoWindow = true)
                psi.ArgumentList.Add("--error")
                psi.ArgumentList.Add("--title")
                psi.ArgumentList.Add(title)
                psi.ArgumentList.Add("--text")
                psi.ArgumentList.Add(msg)
                use p = Process.Start(psi)
                if not (isNull p) then p.WaitForExit(15_000) |> ignore
            with _ -> ()

    let internal createFontManagerOptions (isMacOS: bool) (locale: string | null) : FontManagerOptions option =
        if not isMacOS then
            None
        else
            let normalizedLocale =
                match Option.ofObj locale with
                | Some value -> value.Trim()
                | None -> ""
            let families =
                match normalizedLocale with
                | "zh-TW" | "zh_TW" | "zh-Hant" ->
                    [| "PingFang TC"; "Hiragino Sans"; "PingFang SC" |]
                | _ ->
                    [| "Hiragino Sans"; "PingFang TC"; "PingFang SC" |]
            let fallbacks =
                families |> Array.map (fun family -> FontFallback(FontFamily = FontFamily(family)))
            Some (FontManagerOptions(FontFallbacks = (fallbacks :> System.Collections.Generic.IReadOnlyList<FontFallback>)))

    let internal configurePlatformFonts (locale: string | null) (builder: AppBuilder) : AppBuilder =
        match createFontManagerOptions (OperatingSystem.IsMacOS()) locale with
        | Some options -> builder.With(options)
        | None -> builder

    let private startDesktop (svc: AppServices) argv =
        AppDomain.CurrentDomain.UnhandledException.Add(fun args ->
            let ex = args.ExceptionObject :?> Exception
            showFatal "DLsite Client" ("Unhandled: " + ex.ToString()))

        let builder = AppBuilder.Configure<App>()
        configurePlatformFonts svc.Settings.Current.UiLocale builder |> ignore
        if OperatingSystem.IsLinux() &&
           (not (Directory.Exists "/dev/dri") ||
            Directory.GetFiles("/dev/dri", "renderD*").Length = 0) then
            builder.With(X11PlatformOptions(RenderingMode = [| X11RenderingMode.Software |])) |> ignore

        let exitCode =
            builder
                .UsePlatformDetect()
                .WithInterFont()
                .LogToTrace()
                .StartWithClassicDesktopLifetime(argv)
        let result =
            try
                Views.SettingsView.flushPendingSettings().GetAwaiter().GetResult()
                svc.Settings.FlushAsync().GetAwaiter().GetResult()
                exitCode
            with ex ->
                Console.Error.WriteLine("Settings shutdown flush failed: " + ex.ToString())
                if exitCode = 0 then 1 else exitCode
        svc.Launcher.WaitForActiveOwnedSessionsAsync().GetAwaiter().GetResult()
        Services.closeLogging ()
        result

    let internal dispatchLaunch protocol argv isExternalMedia (openMedia: string -> MediaOpenResult) showMediaError showMissing startDesktop launchGame =
        let struct (isSteamLaunch, workno) =
            DlsiteClient.Platform.AppProtocol.ParseLaunchArguments(protocol, argv)
        match Option.ofObj workno with
        | None when isSteamLaunch ->
            showMissing ()
            1
        | None -> startDesktop ()
        | Some workno when isExternalMedia workno ->
            let exitCode =
                try
                    let result = openMedia workno
                    if result.HelperStillRunning then
                        let exitCode = nonNull result.HelperExitCode
                        if isSteamLaunch then
                            let code =
                                try exitCode.GetAwaiter().GetResult()
                                with ex ->
                                    Console.Error.WriteLine("Media open helper wait failed: " + ex.Message)
                                    raise (MediaOpenException "mediaOpen.openFailed")
                            if code <> 0 then raise (MediaOpenException "mediaOpen.openFailed")
                        else
                            task {
                                try
                                    let! code = exitCode
                                    if code <> 0 then
                                        Console.Error.WriteLine(String.Format("Warning: media open helper exited with code {0}", code))
                                with ex ->
                                    Console.Error.WriteLine("Warning: media open helper wait failed: " + ex.Message)
                            } |> ignore
                    0
                with ex ->
                    showMediaError ex
                    1
            if isSteamLaunch then exitCode else startDesktop ()
        | Some workno -> launchGame isSteamLaunch workno

    // WebView2 needs STA on Windows. Harmless on Linux.
    [<STAThread>]
    [<EntryPoint>]
    let main argv =
        if OperatingSystem.IsWindows() then
            ignore (Thread.CurrentThread.TrySetApartmentState ApartmentState.STA)
        try
            let svc = build argv
            Services.shared <- Some svc
            let showLaunchFailure key line =
                Localization.launchErrorText key line |> showFatal "DLsite Client"

            let waitForGame workno =
                match svc.Launcher.WaitForGameExitAsync(workno).GetAwaiter().GetResult() with
                | GameLaunchState.Failed ->
                    showLaunchFailure (svc.Launcher.GetLaunchError workno) (svc.Launcher.GetLaunchErrorLine workno)
                    1
                | _ -> 0

            dispatchLaunch svc.Protocol argv
                (fun workno ->
                    svc.Library.GetWork workno |> Option.ofObj
                    |> Option.exists (fun work -> LibraryService.IsExternalMedia work.WorkType))
                svc.MediaOpener.Open
                (fun ex -> showFatal "DLsite Client" (Localization.errorText ex))
                (fun () -> showLaunchFailure "launcher.workNotFound" 0)
                (fun () -> startDesktop svc argv)
                (fun isSteamLaunch workno ->
                    let result = svc.Launcher.TryProtocolLaunch workno
                    match result.Kind with
                    | ProtocolLaunchKind.Launched when isSteamLaunch -> waitForGame workno
                    | ProtocolLaunchKind.NeedsChoice when isSteamLaunch ->
                        let decision = nonNull result.Decision
                        let mutable selection = None
                        steamLaunchPicker <- Some (decision, fun exe remember -> selection <- Some (exe, remember))
                        let exitCode =
                            try startDesktop svc argv
                            finally steamLaunchPicker <- None
                        match selection with
                        | None -> exitCode
                        | Some (exe, remember) ->
                            try
                                svc.Launcher.ConfirmAndLaunch(workno, exe, remember, decision.UseJapanLocale)
                            with ex ->
                                Debug.WriteLine(ex.Message)
                            waitForGame workno
                    | ProtocolLaunchKind.Launched -> startDesktop svc argv
                    | ProtocolLaunchKind.NeedsChoice ->
                        pendingPlayWorkno <- Some workno
                        startDesktop svc argv
                    | _ ->
                        showLaunchFailure (defaultArg (Option.ofObj result.ErrorKey) "launcher.startFailed") result.ErrorLine
                        if isSteamLaunch then 1 else startDesktop svc argv)
        with ex ->
            showFatal "DLsite Client" ("Startup failed: " + ex.ToString())
            1
