namespace DlsiteClient.App

open System
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices
open System.Threading
open Avalonia
open DlsiteClient.Core.Services
open DlsiteClient.App.Services

module Program =

    [<DllImport("user32.dll", CharSet = CharSet.Unicode)>]
    extern int private MessageBoxW(nativeint hWnd, string text, string caption, uint32 typ)

    let private showFatal (title: string) (msg: string) =
        Console.Error.WriteLine(String.Concat(title, ": ", msg))
        if RuntimeInformation.IsOSPlatform OSPlatform.Windows then
            MessageBoxW(0n, msg, title, 0x10u) |> ignore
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

    let private startDesktop (svc: AppServices) argv =
        AppDomain.CurrentDomain.UnhandledException.Add(fun args ->
            let ex = args.ExceptionObject :?> Exception
            showFatal "DLsite Client" ("Unhandled: " + ex.ToString()))

        let builder = AppBuilder.Configure<App>()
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
        try
            Views.SettingsView.flushPendingLocaleEmulator().GetAwaiter().GetResult()
        with ex ->
            Debug.WriteLine("LEProc save failed: " + ex.Message)
        try
            svc.Settings.FlushAsync().GetAwaiter().GetResult()
        with ex ->
            Debug.WriteLine("Settings save failed: " + ex.Message)
        svc.Launcher.WaitForActiveOwnedSessionsAsync().GetAwaiter().GetResult()
        exitCode

    // WebView2 needs STA on Windows. Harmless on Linux.
    [<STAThread>]
    [<EntryPoint>]
    let main argv =
        if OperatingSystem.IsWindows() then
            ignore (Thread.CurrentThread.TrySetApartmentState ApartmentState.STA)
        try
            let svc = build argv
            Services.shared <- Some svc
            let struct (isSteamLaunch, workno) =
                DlsiteClient.Platform.AppProtocol.ParseLaunchArguments(svc.Protocol, argv)

            let showLaunchFailure key line =
                Localization.launchErrorText key line |> showFatal "DLsite Client"

            let waitForGame workno =
                match svc.Launcher.WaitForGameExitAsync(workno).GetAwaiter().GetResult() with
                | GameLaunchState.Failed ->
                    showLaunchFailure (svc.Launcher.GetLaunchError workno) (svc.Launcher.GetLaunchErrorLine workno)
                    1
                | _ -> 0

            match Option.ofObj workno with
            | None when isSteamLaunch ->
                showLaunchFailure "launcher.workNotFound" 0
                1
            | None -> startDesktop svc argv
            | Some workno ->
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
                    if isSteamLaunch then 1 else startDesktop svc argv
        with ex ->
            showFatal "DLsite Client" ("Startup failed: " + ex.ToString())
            1
