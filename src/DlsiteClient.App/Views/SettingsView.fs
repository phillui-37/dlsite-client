module DlsiteClient.App.Views.SettingsView

open System
open System.Globalization
open System.Collections.Generic
open DlsiteClient.Core.Services
open DlsiteClient.App.Fmt
open System.Runtime.InteropServices
open System.Threading
open System.Threading.Tasks
open Avalonia.Platform.Storage
open Avalonia.Controls
open Avalonia.Layout
open Avalonia.Media
open Avalonia.FuncUI
open Avalonia.FuncUI.DSL
open Avalonia.FuncUI.Types
open DlsiteClient.App.Dialogs
open DlsiteClient.App.Localization
#if WINDOWS
open DlsiteClient.App.NestImportPrompt
#endif
open DlsiteClient.App.OAuthLogin
open DlsiteClient.App.Services
open DlsiteClient.App.Palette
open DlsiteClient.App.UiAsync
open DlsiteClient.Platform

let mutable internal PlatformOverride: (bool * bool) option = None
let mutable internal FilePickerOverride: (string -> string -> Task<string option>) option = None
let mutable internal FolderPickerOverride: (string -> string -> Task<string option>) option = None
let mutable internal FlushCompleteQueuedHook: (unit -> unit) option = None

let private pickSettingsFolder source title initial =
    match FolderPickerOverride with
    | Some picker -> picker title initial
    | None -> pickFolderAsync source title initial

let private colorOutline = Outline
let private colorOnSurfaceVariant = InkMuted

let private sectionCard (titleKey: string) (children: IView list) : IView =
    Border.create [
        Border.cornerRadius 8.0
        Border.background Surface
        Border.borderBrush colorOutline
        Border.borderThickness 1.0
        Border.padding 16.0
        Border.child (
            StackPanel.create [
                StackPanel.spacing 10.0
                StackPanel.children [
                    TextBlock.create [
                        TextBlock.text (t titleKey)
                        TextBlock.fontSize 16.0
                        TextBlock.fontWeight FontWeight.SemiBold
                        TextBlock.foreground Ink
                    ]
                    yield! children
                ]
            ])
    ]
    :> IView

/// Two-column settings row: wrapping label on the left, control on the right.
let private settingRow (labelKey: string) (control: IView) : IView =
    DockPanel.create [
        DockPanel.minHeight 36.0
        DockPanel.children [
            TextBlock.create [
                DockPanel.dock Dock.Left
                TextBlock.width 240.0
                TextBlock.text (t labelKey)
                TextBlock.textWrapping TextWrapping.Wrap
                TextBlock.verticalAlignment VerticalAlignment.Center
                TextBlock.foreground colorOnSurfaceVariant
            ]
            control
        ]
    ]
    :> IView

let private withValidation (errorMessage: string) (control: IView) : IView =
    if String.IsNullOrEmpty errorMessage then
        control
    else
        StackPanel.create [
            StackPanel.spacing 4.0
            StackPanel.children [
                control
                TextBlock.create [
                    TextBlock.text errorMessage
                    TextBlock.fontSize 12.0
                    TextBlock.foreground Error
                    TextBlock.textWrapping TextWrapping.Wrap
                ]
            ]
        ]
        :> IView

let private validateFolder (raw: string) : Result<string, string> =
    let trimmed = if isNull raw then "" else raw.Trim()
    if String.IsNullOrWhiteSpace trimmed then
        Result.Error (t "settings.validation.folderRequired")
    else
        Result.Ok trimmed

let private validateIntRange (minVal: int) (maxVal: int) (errKey: string) (raw: string) : Result<int, string> =
    let trimmed = if isNull raw then "" else raw.Trim()
    match Int32.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture) with
    | true, v when v >= minVal && v <= maxVal -> Result.Ok v
    | _ -> Result.Error (t errKey)

let private validateRate (raw: string) : Result<double, string> =
    let trimmed = if isNull raw then "" else raw.Trim()
    let mutable parsed = 0.0
    let ok =
        Double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, &parsed)
        || Double.TryParse(trimmed, NumberStyles.Float, CultureInfo.CurrentCulture, &parsed)
    if ok && Double.IsFinite parsed && parsed >= 0.0 then
        Result.Ok parsed
    else
        Result.Error (t "settings.validation.rateLimit")

let private validateProxyUrl (raw: string) : Result<string, string> =
    let trimmed = if isNull raw then "" else raw.Trim()
    let mutable uri: Uri = null
    let supportedScheme (s: string) =
        String.Equals(s, "http", StringComparison.OrdinalIgnoreCase)
        || String.Equals(s, "https", StringComparison.OrdinalIgnoreCase)
        || String.Equals(s, "socks4", StringComparison.OrdinalIgnoreCase)
        || String.Equals(s, "socks4a", StringComparison.OrdinalIgnoreCase)
        || String.Equals(s, "socks5", StringComparison.OrdinalIgnoreCase)
    if not (String.IsNullOrWhiteSpace trimmed)
       && Uri.TryCreate(trimmed, UriKind.Absolute, &uri)
       && not (isNull uri)
       && supportedScheme uri.Scheme
       && not (String.IsNullOrWhiteSpace uri.Host) then
        Result.Ok trimmed
    else
        Result.Error (t "settings.validation.proxyUrl")

// The settings service is shared across page instances. Keep submissions ordered
// across navigation, including a picker callback that completes after disposal.
let private leRevision = ref 0
let private lePickerGeneration = ref 0
let private leSaveQueue = ref Task.CompletedTask

let flushPendingLocaleEmulator () = leSaveQueue.Value

type private ExternalAppField =
    { Revision: int ref
      PickerGeneration: int ref
      SaveQueue: Task ref }

let private externalAppFields =
    [ "audio", { Revision = ref 0; PickerGeneration = ref 0; SaveQueue = ref Task.CompletedTask }
      "image", { Revision = ref 0; PickerGeneration = ref 0; SaveQueue = ref Task.CompletedTask }
      "video", { Revision = ref 0; PickerGeneration = ref 0; SaveQueue = ref Task.CompletedTask } ]
    |> dict

let flushPendingExternalApps () =
    Task.WhenAll(externalAppFields.Values |> Seq.map (fun field -> field.SaveQueue.Value))

let flushPendingSettings () = Task.WhenAll(flushPendingLocaleEmulator (), flushPendingExternalApps ())

let internal viewWithNavigation (navigationFlush: NavigationFlush ref) =
    Component(fun ctx ->
        let svc = get ()
        let s0 = svc.Settings.Current
        let lib = ctx.useState s0.LibraryDirectory
        let cache = ctx.useState s0.CacheDirectory
        let logPath = ctx.useState s0.LogDirectory
        let logLevel = ctx.useState s0.LogLevel
        let locale = ctx.useState s0.UiLocale
        let maxDl = ctx.useState (string s0.MaxConcurrentDownloads)
        let maxEx = ctx.useState (string s0.MaxConcurrentExtracts)
        let rate = ctx.useState (s0.RateLimitMBps.ToString(CultureInfo.InvariantCulture))
        let proxyMode = ctx.useState s0.ProxyMode
        let proxyUrl = ctx.useState (if isNull s0.ProxyUrl then "" else s0.ProxyUrl)
        let protonPath = ctx.useState (if isNull s0.ProtonPath then "" else s0.ProtonPath)
        let useDiscreteGpu = ctx.useState s0.UseDiscreteGpu
        let gpuInfo = ctx.useState (None: DiscreteGpuInfo option)
        let directGamepad = ctx.useState s0.EnableDirectGamepad
        let checkAppUpdates = ctx.useState s0.CheckAppUpdates
        let updateCheckBusy = ctx.useState false
        let updateCheckInfo = ctx.useState (Option.ofObj svc.AppUpdates.LatestResult)
        let lePath = ctx.useState (Option.ofObj s0.LocaleEmulatorPath |> Option.defaultValue "")
        let leError = ctx.useState ""
        let audioPath = ctx.useState (Option.ofObj s0.AudioPlayerPath |> Option.defaultValue "")
        let imagePath = ctx.useState (Option.ofObj s0.ImageViewerPath |> Option.defaultValue "")
        let videoPath = ctx.useState (Option.ofObj s0.VideoPlayerPath |> Option.defaultValue "")
        let audioError = ctx.useState ""
        let imageError = ctx.useState ""
        let videoError = ctx.useState ""
        let externalDrafts = dict [ "audio", audioPath; "image", imagePath; "video", videoPath ]
        let externalErrors = dict [ "audio", audioError; "image", imageError; "video", videoError ]
        let pendingExternal = (ctx.useState (ref Map.empty<string, unit -> unit>)).Current
        let editedExternal = (ctx.useState (ref Set.empty<string>)).Current
        let leEdited = (ctx.useState (ref false)).Current
        let observedLe = (ctx.useState (ref lePath.Current)).Current
        let isDisposed = (ctx.useState (ref false)).Current
        let pendingLe = (ctx.useState (ref (None: (unit -> unit) option))).Current
        let submitted = (ctx.useState (ref Map.empty<string, Task<string> * (unit -> unit)>)).Current
        let flushInFlight = (ctx.useState (ref false)).Current

        let startLogin = ctx.useState s0.StartOnLogin
        let status = ctx.useState ""
        let sidInput = ctx.useState ""
        let sidLabel = ctx.useState ""
        let sidOpen = ctx.useState false
        let busy = ctx.useState false
        let authRev = ctx.useState 0
        let importBusy = ctx.useState false
        let importStatus = ctx.useState ""

        let libErr = ctx.useState ""
        let cacheErr = ctx.useState ""
        let logPathErr = ctx.useState ""
        let maxDlErr = ctx.useState ""
        let maxExErr = ctx.useState ""
        let rateErr = ctx.useState ""
        let proxyErr = ctx.useState ""

        let debouncerState = ctx.useState (lazy (new FieldDebouncer(400)))
        let debouncer = debouncerState.Current.Value
        let submitPending () =
            debouncer.Cancel "localeEmulatorPath"
            pendingLe.Value |> Option.iter (fun submit -> submit ())
            for KeyValue(key, submit) in pendingExternal.Value do
                debouncer.Cancel key
                submit ()

        let flushNavigation _ next blocked =
            if flushInFlight.Value then
                blocked ()
                true
            else
                let failed = submitted.Value |> Map.filter (fun _ (write, _) -> write.IsFaulted)
                submitPending ()
                for KeyValue(key, (write, retry)) in failed do
                    if obj.ReferenceEquals(write, fst submitted.Value.[key]) then retry ()
                let canLeave writes =
                    (writes |> Map.forall (fun _ ((write: Task<string>), _) ->
                        write.IsCompletedSuccessfully && write.Result = "")) &&
                    (externalErrors.Values |> Seq.forall (fun error -> error.Current = ""))
                if submitted.Value |> Map.forall (fun _ (write, _) -> write.IsCompleted) then
                    if canLeave submitted.Value then false
                    else
                        blocked ()
                        true
                else
                    flushInFlight.Value <- true
                    let finish action =
                        flushInFlight.Value <- false
                        if not isDisposed.Value then action ()
                    let rec awaitLatest () =
                        submitPending ()
                        let writes = submitted.Value
                        let complete () =
                            if isDisposed.Value then finish blocked
                            elif not (obj.ReferenceEquals(writes, submitted.Value)) ||
                                 pendingLe.Value.IsSome || not pendingExternal.Value.IsEmpty then
                                awaitLatest ()
                            else finish (if canLeave writes then next else blocked)
                        ignore (
                            task {
                                try
                                    let! _ = Task.WhenAll(writes |> Seq.map (fun (KeyValue(_, (write, _))) -> write)).ConfigureAwait(false)
                                    ()
                                with _ -> ()
                                postUi complete
                                FlushCompleteQueuedHook |> Option.iter (fun signal -> signal ())
                            })
                    awaitLatest ()
                    true

        ctx.useEffect (
            (fun () ->
                let registeredFlush: NavigationFlush = flushNavigation
                navigationFlush.Value <- registeredFlush
                let refreshPaths () =
                    postUi (fun () ->
                        if not isDisposed.Value then
                            let path = Option.ofObj svc.Settings.Current.LocaleEmulatorPath |> Option.defaultValue ""
                            if path <> observedLe.Value then
                                observedLe.Value <- path
                                if not leEdited.Value then
                                    lePath.Set path
                                    leError.Set ""
                            let media = svc.Settings.Current
                            for key, value in [ "audio", media.AudioPlayerPath; "image", media.ImageViewerPath; "video", media.VideoPlayerPath ] do
                                if not (Set.contains key editedExternal.Value) then
                                    let path = Option.ofObj value |> Option.defaultValue ""
                                    let draft = externalDrafts.[key]
                                    if path <> draft.Current then draft.Set path)
                svc.Settings.add_Changed refreshPaths
                let authChanged = Action(fun () -> postUi (fun () -> if not isDisposed.Value then authRev.Set(authRev.Current + 1)))
                svc.Auth.add_Changed authChanged
                refreshPaths ()
                { new IDisposable with
                    member _.Dispose() =
                        if obj.ReferenceEquals(navigationFlush.Value, registeredFlush) then
                            navigationFlush.Value <- emptyNavigationFlush
                        isDisposed.Value <- true
                        svc.Settings.remove_Changed refreshPaths
                        svc.Auth.remove_Changed authChanged
                        debouncer.Dispose()
                        pendingLe.Value |> Option.iter (fun submit -> submit ())
                        for KeyValue(_, submit) in pendingExternal.Value do submit () }),
            [ EffectTrigger.AfterInit ])

        let onLinux = RuntimeInformation.IsOSPlatform OSPlatform.Linux
        let onWindows = RuntimeInformation.IsOSPlatform OSPlatform.Windows
        let onMacOS = RuntimeInformation.IsOSPlatform OSPlatform.OSX
        let showWindows, showLinux = defaultArg PlatformOverride (onWindows, onLinux)
        let showMacOS = PlatformOverride.IsNone && onMacOS

        ctx.useEffect (
            (fun () ->
                if showLinux then
                    run
                        (fun () -> svc.Launcher.DetectDiscreteGpu())
                        (fun info -> if not isDisposed.Value then gpuInfo.Set (Some info))
                        (fun _ -> ())),
            [ EffectTrigger.AfterInit ])

        let persist (mutate: DlsiteClient.Core.Models.AppSettings -> unit) =
            runAsyncUnit
                (fun () -> svc.Settings.QueueUpdate mutate)
                (fun () -> if not isDisposed.Value then status.Set (t "settings.applied"))
                (fun ex -> if not isDisposed.Value then status.Set (errorText ex))

        let errMsg (ex: exn) =
            if svc.Auth.NeedsRelogin then t "auth.sessionExpired" else errorText ex

        let editLocaleEmulator (raw: string) immediate =
            let raw = Option.ofObj raw |> Option.defaultValue ""
            if not isDisposed.Value then
                leEdited.Value <- true
                lePath.Set raw
                leError.Set ""
            let version = Interlocked.Increment(&leRevision.contents)
            let isLatest () = Volatile.Read(&leRevision.contents) = version
            let showError key =
                if not isDisposed.Value && isLatest () then leError.Set key
            let rec submit () =
                pendingLe.Value <- None
                let path = raw.Trim()
                let previous = leSaveQueue.Value
                let saved =
                    Task.Run<string>(Func<Task<string>>(fun () ->
                        task {
                            // A failed write must not prevent the next submission.
                            try do! previous with _ -> ()
                            if not (isLatest ()) then return ""
                            elif not (LaunchProfileParser.ValidateLocaleEmulatorPath path) then
                                return "launcher.localeEmulatorInvalid"
                            else
                                if isLatest () then
                                    let value = if path = "" then null else path
                                    do! svc.Settings.QueueUpdate(fun s -> s.LocaleEmulatorPath <- value)
                                return ""
                        }))
                leSaveQueue.Value <- saved
                submitted.Value <- Map.add "localeEmulatorPath" (saved, submit) submitted.Value
                let report message =
                    if obj.ReferenceEquals(leSaveQueue.Value, saved) then showError message
                runAsync (fun () -> saved) report (fun _ -> report "launchProfile.saveFailed")
            debouncer.Cancel "localeEmulatorPath"
            if immediate then submit ()
            else
                pendingLe.Value <- Some submit
                debouncer.Schedule("localeEmulatorPath", submit)

        let applyLib (path: string) =
            persist (fun s -> s.LibraryDirectory <- path)
            runPoolAsyncUnit
                (fun () -> svc.Library.ReconcileLocalInstallsAsync())
                (fun () -> ())
                (fun _ -> ())

        let applyCache (path: string) =
            persist (fun s -> s.CacheDirectory <- path)

        let applyLogDir (path: string) =
            try
                persist (fun s -> s.LogDirectory <- path)
                applyLogSettings path logLevel.Current
            with ex ->
                logPathErr.Set (errorText ex)

        let applyLogLevel (level: string) =
            persist (fun s -> s.LogLevel <- level)
            try
                applyLogSettings svc.Settings.Current.LogDirectory level
            with ex ->
                logPathErr.Set (errorText ex)

        let applyLocale (code: string) =
            locale.Set code
            persist (fun s ->
                s.UiLocale <- code
                s.ApiLocale <- if code = "zh-TW" then "zh_TW" else "ja_JP")
            globalI18n.Load(code, svc.LocalesDir)
            if not (String.IsNullOrEmpty libErr.Current) then
                match validateFolder lib.Current with Result.Error e -> libErr.Set e | Result.Ok _ -> libErr.Set ""
            if not (String.IsNullOrEmpty cacheErr.Current) then
                match validateFolder cache.Current with Result.Error e -> cacheErr.Set e | Result.Ok _ -> cacheErr.Set ""
            if not (String.IsNullOrEmpty logPathErr.Current) then
                match validateFolder logPath.Current with Result.Error e -> logPathErr.Set e | Result.Ok _ -> logPathErr.Set ""
            if not (String.IsNullOrEmpty maxDlErr.Current) then
                match validateIntRange 1 16 "settings.validation.maxDownloads" maxDl.Current with Result.Error e -> maxDlErr.Set e | Result.Ok _ -> maxDlErr.Set ""
            if not (String.IsNullOrEmpty maxExErr.Current) then
                match validateIntRange 1 8 "settings.validation.maxExtracts" maxEx.Current with Result.Error e -> maxExErr.Set e | Result.Ok _ -> maxExErr.Set ""
            if not (String.IsNullOrEmpty rateErr.Current) then
                match validateRate rate.Current with Result.Error e -> rateErr.Set e | Result.Ok _ -> rateErr.Set ""
            if proxyMode.Current = "custom" && not (String.IsNullOrEmpty proxyErr.Current) then
                match validateProxyUrl proxyUrl.Current with Result.Error e -> proxyErr.Set e | Result.Ok _ -> proxyErr.Set ""

        let editExternalApp key (raw: string) immediate =
            let field = externalAppFields.[key]
            let draft = externalDrafts.[key]
            let error = externalErrors.[key]
            let raw = Option.ofObj raw |> Option.defaultValue ""
            editedExternal.Value <- Set.add key editedExternal.Value
            draft.Set raw
            error.Set ""
            let version = Interlocked.Increment(&field.Revision.contents)
            let isLatest () = Volatile.Read(&field.Revision.contents) = version
            let showError message = if not isDisposed.Value && isLatest () then error.Set message
            let rec submit () =
                pendingExternal.Value <- Map.remove key pendingExternal.Value
                showError ""
                let path = raw.Trim()
                let previous = field.SaveQueue.Value
                let saved =
                    Task.Run<string>(Func<Task<string>>(fun () ->
                        task {
                            try do! previous with _ -> ()
                            if not (isLatest ()) then return ""
                            elif not (LaunchProfileParser.ValidateExternalAppPath path) then
                                return "settings.validation.externalAppInvalid"
                            else
                                if isLatest () then
                                    let value = if path = "" then null else path
                                    do! svc.Settings.QueueUpdate(fun settings ->
                                        match key with
                                        | "audio" -> settings.AudioPlayerPath <- value
                                        | "image" -> settings.ImageViewerPath <- value
                                        | _ -> settings.VideoPlayerPath <- value)
                                return ""
                        }))
                field.SaveQueue.Value <- saved
                submitted.Value <- Map.add key (saved, submit) submitted.Value
                let report message =
                    if obj.ReferenceEquals(field.SaveQueue.Value, saved) then showError message
                runAsync (fun () -> saved) report (fun _ -> report "launchProfile.saveFailed")
            debouncer.Cancel key
            if immediate then submit ()
            else
                pendingExternal.Value <- Map.add key submit pendingExternal.Value
                debouncer.Schedule(key, submit)

        let browseExternalApp key source =
            let field = externalAppFields.[key]
            let draft = externalDrafts.[key]
            let version = Volatile.Read(&field.Revision.contents)
            let generation = Interlocked.Increment(&field.PickerGeneration.contents)
            let isCurrentPicker () =
                Volatile.Read(&field.PickerGeneration.contents) = generation &&
                Volatile.Read(&field.Revision.contents) = version
            let labelKey = match key with | "audio" -> "settings.audioPlayerPath" | "image" -> "settings.imageViewerPath" | _ -> "settings.videoPlayerPath"
            runAsync
                (fun () ->
                    match FilePickerOverride with
                    | Some picker -> picker (t labelKey) draft.Current
                    | None -> pickFileAsync source (t labelKey) None)
                (fun picked -> if not isDisposed.Value && isCurrentPicker () then picked |> Option.iter (fun path -> editExternalApp key path true))
                (fun ex -> if not isDisposed.Value && isCurrentPicker () then status.Set (errorText ex))

        let externalRow key labelKey name browseName =
            let errorKey = externalErrors.[key].Current
            settingRow labelKey (
                withValidation (if errorKey = "" then "" else t errorKey) (
                    DockPanel.create [
                        DockPanel.children [
                            Button.create [
                                DockPanel.dock Dock.Right
                                Button.name browseName
                                Button.margin (8.0, 0.0, 0.0, 0.0)
                                Button.content (t "launchProfile.browseFile")
                                Button.onClick (fun e -> browseExternalApp key e.Source)
                            ]
                            TextBox.create [
                                TextBox.name name
                                TextBox.minWidth 200.0
                                TextBox.text externalDrafts.[key].Current
                                TextBox.onTextChanged (fun raw ->
                                    if not isDisposed.Value && raw <> externalDrafts.[key].Current then editExternalApp key raw false)
                            ]
                        ]
                    ] :> IView))
        let syncAfterLogin () =
            if not isDisposed.Value then
                busy.Set true
                status.Set (t "auth.syncing")
                runPoolAsyncUnit
                    (fun () -> svc.Library.SyncPurchasesAsync())
                    (fun () ->
                        if not isDisposed.Value then
                            busy.Set false
                            status.Set (t "auth.synced"))
                    (fun ex ->
                        if not isDisposed.Value then
                            busy.Set false
                            status.Set (errMsg ex))

        let langName code = if code = "zh-TW" then t "settings.language.zh-TW" else t "settings.language.ja"
        let proxyLabel mode =
            match mode with
            | "system" -> t "settings.proxy.system"
            | "custom" -> t "settings.proxy.custom"
            | _ -> t "settings.proxy.off"

        let _ = authRev.Current
        let accountCard =
            sectionCard "settings.account" [
                TextBlock.create [
                    TextBlock.text (
                        if svc.Auth.IsLoggedIn then
                            let id = svc.Auth.LoginId
                            if String.IsNullOrEmpty id then t "auth.loginOk" else id
                        else
                            t "auth.login")
                ]
                WrapPanel.create [
                    WrapPanel.orientation Orientation.Horizontal
                    WrapPanel.children [
                        Button.create [
                            Button.content (t "auth.login")
                            Button.isEnabled (not busy.Current)
                            Button.onClick (fun _ ->
                                status.Set (t "auth.loggingIn")
                                busy.Set true
                                runAsync
                                    (fun () -> loginAsync svc)
                                    (fun r ->
                                        if not isDisposed.Value then
                                            busy.Set false
                                            if r = "ok" then
                                                status.Set (t "auth.loginOk")
                                                syncAfterLogin ()
                                            elif r = "cancelled" then
                                                status.Set (t "auth.cancelled")
                                            else
                                                status.Set r)
                                    (fun ex ->
                                        if not isDisposed.Value then
                                            busy.Set false
                                            status.Set (errMsg ex)))
                        ]
                        Button.create [
                            Button.content (t "auth.logout")
                            Button.isEnabled (not busy.Current)
                            Button.onClick (fun _ ->
                                busy.Set true
                                runPoolAsyncUnit
                                    (fun () -> svc.Auth.LogoutAsync())
                                    (fun () ->
                                        if not isDisposed.Value then
                                            busy.Set false
                                            status.Set (t "auth.logout"))
                                    (fun ex ->
                                        if not isDisposed.Value then
                                            busy.Set false
                                            status.Set (errMsg ex)))
                        ]
                        Button.create [
                            Button.content (t "auth.sync")
                            Button.isEnabled (not busy.Current)
                            Button.onClick (fun _ ->
                                busy.Set true
                                status.Set (t "auth.syncing")
                                runPoolAsyncUnit
                                    (fun () -> svc.Library.SyncPurchasesAsync())
                                    (fun () ->
                                        busy.Set false
                                        status.Set (t "auth.synced"))
                                    (fun ex ->
                                        busy.Set false
                                        status.Set (errMsg ex)))
                        ]
                        Button.create [
                            Button.name "settings-add-account"
                            Button.content (t "auth.addAccount")
                            Button.isEnabled (not busy.Current)
                            Button.onClick (fun _ ->
                                busy.Set true
                                runAsync (fun () -> loginAccountAsync svc None None)
                                    (fun result ->
                                        if not isDisposed.Value then
                                            busy.Set false
                                            if result = "ok" then
                                                status.Set (t "auth.loginOk")
                                                syncAfterLogin ()
                                            elif result = "cancelled" then
                                                status.Set (t "auth.cancelled")
                                            else
                                                status.Set result)
                                    (fun ex ->
                                        if not isDisposed.Value then
                                            busy.Set false
                                            status.Set (errMsg ex)))
                        ]
                        Button.create [
                            Button.name "settings-sync-all"
                            Button.content (t "auth.syncAll")
                            Button.isEnabled (not busy.Current)
                            Button.onClick (fun _ ->
                                busy.Set true
                                runPoolAsync (fun () -> svc.Library.SyncAllAccountsAsync())
                                    (fun result ->
                                        if not isDisposed.Value then
                                            busy.Set false
                                            let failed = result.AccountsFailed
                                            if result.AccountsSynced > 0 && failed = 0 && result.ExpiredAccountIds.Count = 0 then
                                                status.Set (t "auth.synced")
                                            elif result.AccountsSynced > 0 then
                                                status.Set (String.Format(t "accounts.syncPartial", result.AccountsSynced, failed))
                                            else
                                                status.Set (t "accounts.syncAllFailed"))
                                    (fun ex ->
                                        if not isDisposed.Value then
                                            busy.Set false
                                            status.Set (errMsg ex)))
                        ]
                    ]
                ]
                for account in svc.Auth.Accounts do
                    Border.create [
                        Border.padding 8.0
                        Border.margin (0.0, 4.0)
                        Border.borderBrush colorOutline
                        Border.borderThickness 1.0
                        Border.cornerRadius 6.0
                        Border.child (
                            WrapPanel.create [
                                WrapPanel.children [
                                    TextBlock.create [ TextBlock.text (account.DisplayName + (if String.IsNullOrWhiteSpace account.LoginId || account.LoginId = account.DisplayName then "" else " (" + account.LoginId + ")")); TextBlock.verticalAlignment VerticalAlignment.Center ]
                                    TextBlock.create [ TextBlock.text (if account.NeedsRelogin then t "accounts.expiredBadge" elif account.IsActive then t "accounts.activeBadge" else ""); TextBlock.margin (8.0, 0.0) ]
                                    TextBlock.create [ TextBlock.text (fmt1 (t "accounts.workCount") (svc.Library.Works |> Seq.filter (fun work -> work.AccountIds |> Seq.contains account.AccountId) |> Seq.length)); TextBlock.margin (0.0, 0.0, 8.0, 0.0); TextBlock.verticalAlignment VerticalAlignment.Center ]
                                    if account.LastSyncedAtUtc.HasValue then
                                        TextBlock.create [ TextBlock.text (String.Format(t "accounts.lastSynced", account.LastSyncedAtUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture))); TextBlock.margin (0.0, 0.0, 8.0, 0.0); TextBlock.foreground colorOnSurfaceVariant; TextBlock.verticalAlignment VerticalAlignment.Center ]
                                    Button.create [
                                        Button.name ("account-activate-" + account.AccountId)
                                        Button.content (t "accounts.setActive")
                                        Button.isVisible (not account.IsActive)
                                        Button.onClick (fun _ ->
                                            run (fun () -> svc.Auth.SetActiveAccount account.AccountId)
                                                (fun switched -> if switched && not isDisposed.Value then status.Set (t "accounts.activeChanged"))
                                                (fun ex -> if not isDisposed.Value then status.Set (errMsg ex)))
                                    ]
                                    Button.create [
                                        Button.name ("account-sync-" + account.AccountId)
                                        Button.content (t "auth.sync")
                                        Button.isVisible (not account.NeedsRelogin)
                                        Button.onClick (fun _ ->
                                            runPoolAsync (fun () -> svc.Library.SyncAccountPurchasesAsync account.AccountId)
                                                (fun committed -> if not isDisposed.Value then status.Set (t (if committed then "auth.synced" else "accounts.syncAllFailed")))
                                                (fun ex -> if not isDisposed.Value then status.Set (errMsg ex)))
                                    ]
                                    Button.create [
                                        Button.name ("account-relogin-" + account.AccountId)
                                        Button.content (t "auth.relogin")
                                        Button.isVisible account.NeedsRelogin
                                        Button.onClick (fun _ ->
                                            runAsync (fun () -> loginAccountAsync svc None (Some account.AccountId))
                                                (fun result ->
                                                    if not isDisposed.Value then
                                                        if result = "ok" then
                                                            runPoolAsync (fun () -> svc.Library.SyncAccountPurchasesAsync account.AccountId)
                                                                (fun committed -> if not isDisposed.Value then status.Set (t (if committed then "auth.synced" else "accounts.syncAllFailed")))
                                                                (fun ex -> if not isDisposed.Value then status.Set (errMsg ex))
                                                        elif result = "cancelled" then
                                                            status.Set (t "auth.cancelled")
                                                        else
                                                            status.Set result)
                                                (fun ex -> if not isDisposed.Value then status.Set (errMsg ex)))
                                    ]
                                    Button.create [
                                        Button.name ("account-remove-" + account.AccountId)
                                        Button.content (t "accounts.remove")
                                        Button.onClick (fun e ->
                                            runAsync
                                                (fun () -> confirmAsync (Some (box e.Source)) (String.Format(t "accounts.confirmRemove", account.DisplayName)) (t "accounts.confirmRemoveTitle"))
                                                (fun accepted ->
                                                    if accepted && not isDisposed.Value then
                                                        runPoolAsyncUnit
                                                            (fun () ->
                                                                task {
                                                                    do! svc.Auth.RemoveAccountAsync account.AccountId
                                                                    svc.Library.Reload()
                                                                })
                                                            (fun () -> if not isDisposed.Value then status.Set (t "accounts.removed"))
                                                            (fun ex -> if not isDisposed.Value then status.Set (errMsg ex)))
                                                (fun ex -> if not isDisposed.Value then status.Set (errMsg ex)))
                                    ]
                                ]
                            ])
                    ] |> View.withKey account.AccountId
                // Manual SID fallback is a debug path — collapsed out of the primary flow.
                Button.create [
                    Button.horizontalAlignment HorizontalAlignment.Left
                    Button.padding (0.0, 4.0)
                    Button.background "Transparent"
                    Button.content ((if sidOpen.Current then "▾  " else "▸  ") + t "auth.sidFallback")
                    Button.onClick (fun _ -> sidOpen.Set(not sidOpen.Current))
                ]
                if sidOpen.Current then
                    StackPanel.create [
                        StackPanel.orientation Orientation.Horizontal
                        StackPanel.spacing 8.0
                        StackPanel.children [
                            TextBox.create [
                                TextBox.name "settings-sid-label"
                                TextBox.width 180.0
                                TextBox.watermark (t "accounts.labelPlaceholder")
                                TextBox.text sidLabel.Current
                                TextBox.onTextChanged sidLabel.Set
                            ]
                            TextBox.create [
                                TextBox.width 260.0
                                TextBox.watermark (t "auth.sidPlaceholder")
                                TextBox.passwordChar '*'
                                TextBox.text sidInput.Current
                                TextBox.onTextChanged sidInput.Set
                            ]
                            Button.create [
                                Button.content (t "auth.sidLogin")
                                Button.isEnabled (not busy.Current)
                                Button.onClick (fun _ ->
                                    if not (String.IsNullOrWhiteSpace sidInput.Current) then
                                        let sid = sidInput.Current.Trim()
                                        let label = if String.IsNullOrWhiteSpace sidLabel.Current then null else sidLabel.Current.Trim()
                                        busy.Set true
                                        runPoolAsyncUnit
                                            (fun () -> svc.Auth.ApplyAccountLoginAsync(sid, null, label, null) :> Task)
                                            (fun () ->
                                                if not isDisposed.Value then
                                                    sidInput.Set ""
                                                    sidLabel.Set ""
                                                    busy.Set false
                                                    status.Set (t "auth.loginOk")
                                                    syncAfterLogin ())
                                            (fun ex ->
                                                if not isDisposed.Value then
                                                    busy.Set false
                                                    status.Set (errMsg ex)))
                            ]
                        ]
                    ]
            ]

        let localImportCard =
            sectionCard "settings.localImport" [
                TextBlock.create [ TextBlock.text (t "localImport.description"); TextBlock.textWrapping TextWrapping.Wrap ]
                Button.create [
                    Button.name "settings-import-local"
                    Button.content (t "localImport.pickAndImport")
                    Button.isEnabled (not importBusy.Current)
                    Button.onClick (fun e ->
                        runAsync (fun () -> pickSettingsFolder (Some (box e.Source)) (t "localImport.pickTitle") lib.Current)
                            (function
                             | None -> ()
                             | Some folder ->
                                if not isDisposed.Value then
                                    importBusy.Set true
                                    runPoolAsync (fun () -> svc.LocalImport.ImportFolderAsync folder)
                                        (fun result ->
                                            if not isDisposed.Value then
                                                importBusy.Set false
                                                let count = result.ImportedCount + result.LinkedExistingCount + result.MetadataFallbackCount + result.SkippedAlreadyInstalledCount + result.DuplicateSkippedCount + result.ActiveDownloadSkippedCount
                                                importStatus.Set(if count = 0 then t "localImport.noneFound" else String.Format(t "localImport.summary", result.ImportedCount, result.LinkedExistingCount, result.MetadataFallbackCount, result.SkippedAlreadyInstalledCount + result.DuplicateSkippedCount + result.ActiveDownloadSkippedCount)))
                                        (fun ex ->
                                            if not isDisposed.Value then
                                                importBusy.Set false
                                                importStatus.Set(String.Format(t "localImport.failed", errorText ex))))
                            (fun ex -> if not isDisposed.Value then importStatus.Set(String.Format(t "localImport.failed", errorText ex))))
                ]
                TextBlock.create [ TextBlock.text importStatus.Current; TextBlock.textWrapping TextWrapping.Wrap ]
            ]

        let environmentCard =
            sectionCard "settings.environment" [
                settingRow "settings.libraryFolder" (
                    withValidation libErr.Current (
                        DockPanel.create [
                            DockPanel.children [
                                Button.create [
                                    DockPanel.dock Dock.Right
                                    Button.name "browse-library"
                                    Button.margin (8.0, 0.0, 0.0, 0.0)
                                    Button.content (t "settings.change")
                                    Button.onClick (fun e ->
                                        runAsync
                                            (fun () -> pickSettingsFolder (Some (box e.Source)) (t "settings.libraryFolder") lib.Current)
                                            (fun picked ->
                                                match picked with
                                                | Some p ->
                                                    debouncer.Cancel "lib"
                                                    lib.Set p
                                                    libErr.Set ""
                                                    applyLib p
                                                | None -> ())
                                            (fun _ -> ()))
                                ]
                                TextBox.create [
                                    TextBox.name "settings-library-folder"
                                    TextBox.text lib.Current
                                    TextBox.onTextChanged (fun s ->
                                        if s <> lib.Current then
                                            lib.Set s
                                            match validateFolder s with
                                            | Result.Ok valid ->
                                                libErr.Set ""
                                                debouncer.Schedule("lib", fun () -> applyLib valid)
                                            | Result.Error err ->
                                                debouncer.Cancel "lib"
                                                libErr.Set err)
                                ]
                            ]
                        ] :> IView))
                settingRow "settings.cacheFolder" (
                    withValidation cacheErr.Current (
                        DockPanel.create [
                            DockPanel.children [
                                Button.create [
                                    DockPanel.dock Dock.Right
                                    Button.name "browse-cache"
                                    Button.margin (8.0, 0.0, 0.0, 0.0)
                                    Button.content (t "settings.change")
                                    Button.onClick (fun e ->
                                        runAsync
                                            (fun () -> pickSettingsFolder (Some (box e.Source)) (t "settings.cacheFolder") cache.Current)
                                            (fun picked ->
                                                match picked with
                                                | Some p ->
                                                    debouncer.Cancel "cache"
                                                    cache.Set p
                                                    cacheErr.Set ""
                                                    applyCache p
                                                | None -> ())
                                            (fun _ -> ()))
                                ]
                                TextBox.create [
                                    TextBox.name "settings-cache-folder"
                                    TextBox.text cache.Current
                                    TextBox.onTextChanged (fun s ->
                                        if s <> cache.Current then
                                            cache.Set s
                                            match validateFolder s with
                                            | Result.Ok valid ->
                                                cacheErr.Set ""
                                                debouncer.Schedule("cache", fun () -> applyCache valid)
                                            | Result.Error err ->
                                                debouncer.Cancel "cache"
                                                cacheErr.Set err)
                                ]
                            ]
                        ] :> IView))
                CheckBox.create [
                    CheckBox.content (t "settings.startOnLogin")
                    CheckBox.isChecked startLogin.Current
                    CheckBox.onIsCheckedChanged (fun e ->
                        match e.Source with
                        | :? CheckBox as cb ->
                            let v = cb.IsChecked = Nullable true
                            startLogin.Set v
                            persist (fun s -> s.StartOnLogin <- v)
                            svc.Startup.SetEnabled v
                        | _ -> ())
                ]
                settingRow "settings.language" (
                    ComboBox.create [
                        ComboBox.name "settings-language"
                        ComboBox.width 220.0
                        ComboBox.horizontalAlignment HorizontalAlignment.Left
                        ComboBox.dataItems [ langName "ja"; langName "zh-TW" ]
                        ComboBox.selectedItem (langName locale.Current)
                        ComboBox.onSelectedItemChanged (fun o ->
                            match o with
                            | :? string as s when s <> langName locale.Current ->
                                applyLocale (if s = t "settings.language.zh-TW" then "zh-TW" else "ja")
                            | _ -> ())
                    ] :> IView)
#if WINDOWS
                Button.create [
                    Button.horizontalAlignment HorizontalAlignment.Left
                    Button.content (t "settings.nestImportTitle")
                    Button.onClick (fun e ->
                        persist (fun s -> s.NestImportAsked <- false)
                        maybeAskAsync svc (resolveOwner (Some (box e.Source))) (fun () ->
                            let s = svc.Settings.Current
                            debouncer.Cancel "lib"
                            debouncer.Cancel "cache"
                            lib.Set s.LibraryDirectory
                            cache.Set s.CacheDirectory
                            libErr.Set ""
                            cacheErr.Set ""
                            status.Set (t "settings.nestImportTitle")))
                ]
#endif
            ]

        let downloadCard =
            sectionCard "settings.download" [
                settingRow "settings.maxDownloads" (
                    withValidation maxDlErr.Current (
                        TextBox.create [
                            TextBox.name "settings-max-downloads"
                            TextBox.width 120.0
                            TextBox.horizontalAlignment HorizontalAlignment.Left
                            TextBox.text maxDl.Current
                            TextBox.onTextChanged (fun s ->
                                if s <> maxDl.Current then
                                    maxDl.Set s
                                    match validateIntRange 1 16 "settings.validation.maxDownloads" s with
                                    | Result.Ok v ->
                                        maxDlErr.Set ""
                                        debouncer.Schedule("maxDl", fun () -> persist (fun st -> st.MaxConcurrentDownloads <- v))
                                    | Result.Error err ->
                                        debouncer.Cancel "maxDl"
                                        maxDlErr.Set err)
                        ] :> IView))
                settingRow "settings.maxExtracts" (
                    withValidation maxExErr.Current (
                        TextBox.create [
                            TextBox.name "settings-max-extracts"
                            TextBox.width 120.0
                            TextBox.horizontalAlignment HorizontalAlignment.Left
                            TextBox.text maxEx.Current
                            TextBox.onTextChanged (fun s ->
                                if s <> maxEx.Current then
                                    maxEx.Set s
                                    match validateIntRange 1 8 "settings.validation.maxExtracts" s with
                                    | Result.Ok v ->
                                        maxExErr.Set ""
                                        debouncer.Schedule("maxEx", fun () -> persist (fun st -> st.MaxConcurrentExtracts <- v))
                                    | Result.Error err ->
                                        debouncer.Cancel "maxEx"
                                        maxExErr.Set err)
                        ] :> IView))
                settingRow "settings.rateLimit" (
                    withValidation rateErr.Current (
                        TextBox.create [
                            TextBox.name "settings-rate-limit"
                            TextBox.width 120.0
                            TextBox.horizontalAlignment HorizontalAlignment.Left
                            TextBox.text rate.Current
                            TextBox.onTextChanged (fun s ->
                                if s <> rate.Current then
                                    rate.Set s
                                    match validateRate s with
                                    | Result.Ok v ->
                                        rateErr.Set ""
                                        debouncer.Schedule("rate", fun () -> persist (fun st -> st.RateLimitMBps <- v))
                                    | Result.Error err ->
                                        debouncer.Cancel "rate"
                                        rateErr.Set err)
                        ] :> IView))
                settingRow "settings.proxy" (
                    withValidation proxyErr.Current (
                        StackPanel.create [
                            StackPanel.orientation Orientation.Horizontal
                            StackPanel.spacing 8.0
                            StackPanel.children [
                                ComboBox.create [
                                    ComboBox.width 140.0
                                    ComboBox.dataItems [ proxyLabel "off"; proxyLabel "system"; proxyLabel "custom" ]
                                    ComboBox.selectedItem (proxyLabel proxyMode.Current)
                                    ComboBox.onSelectedItemChanged (fun o ->
                                        match o with
                                        | :? string as s ->
                                            let mode =
                                                if s = t "settings.proxy.system" then "system"
                                                elif s = t "settings.proxy.custom" then "custom"
                                                else "off"
                                            if mode <> proxyMode.Current then
                                                proxyMode.Set mode
                                                if mode = "custom" then
                                                    match validateProxyUrl proxyUrl.Current with
                                                    | Result.Ok valid ->
                                                        proxyErr.Set ""
                                                        persist (fun st ->
                                                            st.ProxyMode <- mode
                                                            st.ProxyUrl <- valid)
                                                    | Result.Error err ->
                                                        proxyErr.Set err
                                                        persist (fun st -> st.ProxyMode <- mode)
                                                else
                                                    debouncer.Cancel "proxyUrl"
                                                    proxyErr.Set ""
                                                    persist (fun st -> st.ProxyMode <- mode)
                                        | _ -> ())
                                ]
                                TextBox.create [
                                    TextBox.name "settings-proxy-url"
                                    TextBox.width 260.0
                                    TextBox.watermark "http://host:port"
                                    TextBox.text proxyUrl.Current
                                    TextBox.isEnabled (proxyMode.Current = "custom")
                                    TextBox.onTextChanged (fun s ->
                                        if s <> proxyUrl.Current then
                                            proxyUrl.Set s
                                            if proxyMode.Current = "custom" then
                                                match validateProxyUrl s with
                                                | Result.Ok valid ->
                                                    proxyErr.Set ""
                                                    debouncer.Schedule("proxyUrl", fun () -> persist (fun st -> st.ProxyUrl <- valid))
                                                | Result.Error err ->
                                                    debouncer.Cancel "proxyUrl"
                                                    proxyErr.Set err)
                                ]
                            ]
                        ] :> IView))
            ]

        let logLevels =
            [ "Verbose", "settings.logLevel.verbose"
              "Debug", "settings.logLevel.debug"
              "Information", "settings.logLevel.info"
              "Warning", "settings.logLevel.warning"
              "Error", "settings.logLevel.error"
              "Fatal", "settings.logLevel.fatal" ]

        let loggingCard =
            sectionCard "settings.logging" [
                settingRow "settings.logLevel" (
                    ComboBox.create [
                        ComboBox.name "settings-log-level"
                        ComboBox.width 160.0
                        ComboBox.horizontalAlignment HorizontalAlignment.Left
                        ComboBox.dataItems (logLevels |> List.map (fun (_, key) -> t key))
                        ComboBox.selectedItem (
                            logLevels
                            |> List.tryFind (fun (value, _) -> value = logLevel.Current)
                            |> Option.map (fun (_, key) -> t key)
                            |> Option.defaultValue (t "settings.logLevel.info"))
                        ComboBox.onSelectedItemChanged (fun o ->
                            match o with
                            | :? string as label ->
                                match logLevels |> List.tryFind (fun (_, key) -> t key = label) with
                                | Some (value, _) when value <> logLevel.Current ->
                                    logLevel.Set value
                                    applyLogLevel value
                                | _ -> ()
                            | _ -> ())
                    ] :> IView)
                settingRow "settings.logPath" (
                    withValidation logPathErr.Current (
                        DockPanel.create [
                            DockPanel.children [
                                StackPanel.create [
                                    DockPanel.dock Dock.Right
                                    StackPanel.orientation Orientation.Horizontal
                                    StackPanel.spacing 8.0
                                    StackPanel.margin (8.0, 0.0, 0.0, 0.0)
                                    StackPanel.children [
                                        Button.create [
                                            Button.name "browse-log"
                                            Button.content (t "settings.change")
                                            Button.onClick (fun e ->
                                                runAsync
                                                    (fun () -> pickSettingsFolder (Some (box e.Source)) (t "settings.logPath") logPath.Current)
                                                    (fun picked ->
                                                        match picked with
                                                        | Some p ->
                                                            debouncer.Cancel "logPath"
                                                            logPath.Set p
                                                            logPathErr.Set ""
                                                            applyLogDir p
                                                        | None -> ())
                                                    (fun _ -> ()))
                                        ]
                                        Button.create [
                                            Button.content (t "settings.open")
                                            Button.onClick (fun _ -> svc.Shell.OpenFolder logPath.Current)
                                        ]
                                    ]
                                ]
                                TextBox.create [
                                    TextBox.name "settings-log-folder"
                                    TextBox.minWidth 200.0
                                    TextBox.text logPath.Current
                                    TextBox.onTextChanged (fun s ->
                                        if s <> logPath.Current then
                                            logPath.Set s
                                            match validateFolder s with
                                            | Result.Ok valid ->
                                                logPathErr.Set ""
                                                debouncer.Schedule("logPath", fun () -> applyLogDir valid)
                                            | Result.Error err ->
                                                debouncer.Cancel "logPath"
                                                logPathErr.Set err)
                                ]
                            ]
                        ] :> IView))
            ]

        let externalOpenCard =
            sectionCard "settings.externalOpen" [
                TextBlock.create [
                    TextBlock.text (t "settings.externalOpenHint")
                    TextBlock.textWrapping TextWrapping.Wrap
                    TextBlock.foreground colorOnSurfaceVariant
                ]
                externalRow "audio" "settings.audioPlayerPath" "settings-audio-player-path" "browse-audio-player"
                externalRow "image" "settings.imageViewerPath" "settings-image-viewer-path" "browse-image-viewer"
                externalRow "video" "settings.videoPlayerPath" "settings-video-player-path" "browse-video-player"
            ]

        let windowsCard =
            if showWindows then
                [ sectionCard "settings.windowsCompatibility" [
                      settingRow "settings.localeEmulatorPath" (
                          withValidation (if leError.Current = "" then "" else t leError.Current) (
                              DockPanel.create [
                                  DockPanel.children [
                                      Button.create [
                                          DockPanel.dock Dock.Right
                                          Button.name "browse-le"
                                          Button.content (t "launchProfile.browseFile")
                                          Button.onClick (fun e ->
                                              let version = Volatile.Read(&leRevision.contents)
                                              let generation = Interlocked.Increment(&lePickerGeneration.contents)
                                              let isCurrentPicker () =
                                                  Volatile.Read(&lePickerGeneration.contents) = generation &&
                                                  Volatile.Read(&leRevision.contents) = version
                                              runAsync
                                                  (fun () ->
                                                      let title = t "settings.localeEmulatorPath"
                                                      match FilePickerOverride with
                                                      | Some picker -> picker title lePath.Current
                                                      | None ->
                                                          let filter = FilePickerFileType("LEProc.exe", Patterns = [ "*.exe" ])
                                                          pickFileAsync e.Source title (Some filter))
                                                  (fun picked ->
                                                      if isCurrentPicker () then
                                                          picked |> Option.iter (fun path -> editLocaleEmulator path true))
                                                  (fun _ ->
                                                      if not isDisposed.Value && isCurrentPicker () then
                                                          leError.Set "launcher.localeEmulatorInvalid"))
                                      ]
                                      TextBox.create [
                                          TextBox.name "settings-le-path"
                                          TextBox.text lePath.Current
                                          TextBox.onTextChanged (fun raw ->
                                              if not isDisposed.Value && raw <> lePath.Current then editLocaleEmulator raw false)
                                      ]
                                  ]
                              ] :> IView))
                  ] ]
            else []

        let linuxCard =
            if showLinux then
                let gpuText, gpuWarn =
                    match gpuInfo.Current with
                    | Some info -> gpuStatusMessage info
                    | None -> t "gpu.defaultOnly", false
                [ sectionCard "settings.linux" [
                      settingRow "settings.protonPath" (
                          TextBox.create [
                              TextBox.watermark "/path/to/Proton/proton"
                              TextBox.text protonPath.Current
                              TextBox.onTextChanged (fun s ->
                                  if s <> protonPath.Current then
                                      protonPath.Set s
                                      debouncer.Schedule("protonPath", fun () ->
                                          persist (fun st ->
                                              st.ProtonPath <-
                                                  if String.IsNullOrWhiteSpace s then null
                                                  else s.Trim())))
                          ] :> IView)
                      CheckBox.create [
                          CheckBox.name "settings-use-discrete-gpu"
                          CheckBox.content (t "settings.useDiscreteGpu")
                          CheckBox.isChecked useDiscreteGpu.Current
                          CheckBox.onIsCheckedChanged (fun e ->
                              match e.Source with
                              | :? CheckBox as cb ->
                                  let enabled = cb.IsChecked = Nullable true
                                  if enabled <> useDiscreteGpu.Current then
                                      useDiscreteGpu.Set enabled
                                      persist (fun st -> st.UseDiscreteGpu <- enabled)
                              | _ -> ())
                      ] :> IView
                      settingRow "settings.gpuStatus" (
                          TextBlock.create [
                              TextBlock.name "settings-gpu-status"
                              TextBlock.text gpuText
                              TextBlock.foreground (if gpuWarn then Error else colorOnSurfaceVariant)
                              TextBlock.textWrapping TextWrapping.Wrap
                              TextBlock.verticalAlignment VerticalAlignment.Center
                          ] :> IView)
                  ] ]
            else []

        let macOSCard =
            if showMacOS then
                [ sectionCard "settings.macos" [
                      settingRow "settings.winePath" (
                          TextBox.create [
                              TextBox.name "settings-wine-path"
                              TextBox.watermark "/opt/homebrew/bin/wine64"
                              TextBox.text protonPath.Current
                              TextBox.onTextChanged (fun s ->
                                  if s <> protonPath.Current then
                                      protonPath.Set s
                                      debouncer.Schedule("protonPath", fun () ->
                                          persist (fun st ->
                                              st.ProtonPath <-
                                                  if String.IsNullOrWhiteSpace s then null
                                                  else s.Trim())))
                          ] :> IView)
                  ] ]
            else []

        let storageSummary = ctx.useState (None: BackupStorageSummary option)
        let storageLoading = ctx.useState false
        let storageGeneration = (ctx.useState (ref 0)).Current
        let keepLatest = ctx.useState "1"
        let backupBusy = ctx.useState false
        let backupStatus = ctx.useState ""

        let refreshStorage () =
            storageGeneration.Value <- storageGeneration.Value + 1
            let generation = storageGeneration.Value
            let current () = not isDisposed.Value && storageGeneration.Value = generation
            storageLoading.Set true
            run svc.Backups.GetStorageSummary
                (fun summary ->
                    if current () then
                        storageSummary.Set (Some summary)
                        storageLoading.Set false)
                (fun ex ->
                    if current () then
                        storageLoading.Set false
                        backupStatus.Set (backupError "backup.operationFailed" ex))

        ctx.useEffect (refreshStorage, [ EffectTrigger.AfterInit ])

        let validateKeep = validateIntRange 0 20 "settings.validation.backupKeepLatest"
        let finishPrune message =
            if not isDisposed.Value then
                backupStatus.Set message
                backupBusy.Set false

        let prune (source: obj | null) =
            match validateKeep keepLatest.Current with
            | Result.Ok keepN when not backupBusy.Current ->
                backupBusy.Set true
                backupStatus.Set ""
                let failed ex = finishPrune (backupError "backup.operationFailed" ex)
                run (fun () -> svc.Backups.PreviewPrune keepN)
                    (fun preview ->
                        if not isDisposed.Value then
                            if preview.Targets.Count = 0 then finishPrune (t "backup.pruneNothing")
                            else
                                let message = fmt3 (t "backup.confirmPrune") preview.Targets.Count (backupSize preview.TotalBytes) keepN
                                let details =
                                    preview.Targets
                                    |> Seq.map (fun entry ->
                                        let name =
                                            match svc.Library.GetWork(entry.Workno) with
                                            | null -> entry.Workno
                                            | work when String.IsNullOrWhiteSpace work.WorkName -> entry.Workno
                                            | work -> entry.Workno + " · " + work.WorkName
                                        let localDate = entry.CreatedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)
                                        let date = if entry.IsApproximateDate then fmt1 (t "backup.dateApprox") localDate else localDate
                                        fmt4 (t "backup.confirmPruneItem") name date (entry.BackupId.Substring(0, 8)) (backupSize entry.SizeBytes))
                                    |> Seq.toList
                                let ids = HashSet<string>(preview.Targets |> Seq.map (fun b -> b.BackupId))
                                runAsync (fun () -> confirmWithDetailsAsync (Option.ofObj source) message details (t "backup.confirmPruneTitle"))
                                    (fun confirmed ->
                                        if not isDisposed.Value then
                                            if confirmed then
                                                run
                                                    (fun () ->
                                                        svc.Backups.PruneLibraryBackups(keepN, ids))
                                                    (fun result ->
                                                        if not isDisposed.Value then
                                                            refreshStorage ()
                                                            let size = backupSize result.ReclaimedBytes
                                                            if result.FailedCount > 0 then
                                                                finishPrune (fmt3 (t "backup.prunedPartial") result.DeletedCount size result.FailedCount)
                                                            else finishPrune (fmt2 (t "backup.pruned") result.DeletedCount size))
                                                    failed
                                            else backupBusy.Set false)
                                    failed)
                    failed
            | _ -> ()

        let backupCard =
            let validation =
                match validateKeep keepLatest.Current with
                | Result.Ok _ -> ""
                | Result.Error error -> error
            let summary =
                match storageSummary.Current with
                | _ when storageLoading.Current -> t "backup.loading"
                | Some summary ->
                    let verified = fmt2 (t "backup.storageSummary") summary.VerifiedCount (backupSize summary.VerifiedTotalBytes)
                    if summary.UnverifiedCount > 0 then
                        verified + "\n" + fmt2 (t "backup.storageUnverified") summary.UnverifiedCount (backupSize summary.UnverifiedTotalBytes)
                    else verified
                | None -> ""
            sectionCard "settings.backups" [
                TextBlock.create [
                    TextBlock.name "settings-backup-summary"
                    TextBlock.text summary
                    TextBlock.textWrapping TextWrapping.Wrap
                ]
                settingRow "settings.backupKeepLatest" (
                    TextBox.create [
                        TextBox.name "settings-backup-keep"
                        TextBox.width 100.0
                        TextBox.horizontalAlignment HorizontalAlignment.Right
                        TextBox.text keepLatest.Current
                        TextBox.onTextChanged (fun raw ->
                            if raw <> keepLatest.Current then keepLatest.Set raw)
                    ]
                    :> IView)
                TextBlock.create [
                    TextBlock.name "settings-backup-keep-error"
                    TextBlock.text validation
                    TextBlock.isVisible (validation <> "")
                    TextBlock.foreground Error
                    TextBlock.textWrapping TextWrapping.Wrap
                ]
                WrapPanel.create [
                    WrapPanel.classes [ "actions" ]
                    WrapPanel.children [
                        Button.create [
                            Button.name "settings-prune-backups"
                            Button.content (t "backup.pruneAction")
                            Button.isEnabled (not backupBusy.Current && validation = "")
                            Button.onClick (fun e -> prune (box e.Source))
                        ]
                        Button.create [
                            Button.name "settings-backup-refresh"
                            Button.content (t "backup.refresh")
                            Button.onClick (fun _ -> refreshStorage ())
                        ]
                    ]
                ]
                TextBlock.create [
                    TextBlock.name "settings-backup-status"
                    TextBlock.text backupStatus.Current
                    TextBlock.isVisible (backupStatus.Current <> "")
                    TextBlock.textWrapping TextWrapping.Wrap
                ]
            ]

        let inputCard =
            sectionCard "settings.input" [
                CheckBox.create [
                    CheckBox.name "settings-direct-gamepad"
                    CheckBox.content (t "settings.directGamepad")
                    CheckBox.isChecked directGamepad.Current
                    CheckBox.onIsCheckedChanged (fun e ->
                        match e.Source with
                        | :? CheckBox as cb ->
                            let enabled = cb.IsChecked = Nullable true
                            if enabled <> directGamepad.Current then
                                directGamepad.Set enabled
                                persist (fun st -> st.EnableDirectGamepad <- enabled)
                        | _ -> ())
                ] :> IView
                TextBlock.create [
                    TextBlock.text (t "settings.directGamepadHint")
                    TextBlock.foreground colorOnSurfaceVariant
                    TextBlock.fontSize 12.0
                    TextBlock.textWrapping TextWrapping.Wrap
                ] :> IView
            ]

        let formatUpdateStatus (info: DlsiteClient.Core.Models.AppUpdateInfo) =
            match info.Status with
            | DlsiteClient.Core.Models.AppUpdateStatus.UpdateAvailable ->
                let latest = if String.IsNullOrWhiteSpace info.LatestVersion then "" else info.LatestVersion
                fmt2 (t "appUpdate.available") latest info.CurrentVersion
            | DlsiteClient.Core.Models.AppUpdateStatus.UpToDate ->
                fmt1 (t "appUpdate.upToDate") info.CurrentVersion
            | DlsiteClient.Core.Models.AppUpdateStatus.RateLimited ->
                t "appUpdate.rateLimited"
            | _ ->
                t "appUpdate.unavailable"

        let appUpdateCard =
            let releaseUrl =
                match updateCheckInfo.Current with
                | Some info when info.Status = DlsiteClient.Core.Models.AppUpdateStatus.UpdateAvailable && not (String.IsNullOrWhiteSpace info.ReleaseUrl) ->
                    Some info.ReleaseUrl
                | _ -> None
            let statusText =
                if updateCheckBusy.Current then t "settings.checkingUpdates"
                else
                    match updateCheckInfo.Current with
                    | Some info -> formatUpdateStatus info
                    | None -> ""
            sectionCard "settings.appUpdates" [
                settingRow "settings.currentVersion" (
                    TextBlock.create [
                        TextBlock.name "settings-app-version"
                        TextBlock.text ("v" + svc.AppUpdates.CurrentVersion)
                        TextBlock.verticalAlignment VerticalAlignment.Center
                    ] :> IView)
                CheckBox.create [
                    CheckBox.name "settings-check-app-updates"
                    CheckBox.content (t "settings.checkAppUpdates")
                    CheckBox.isChecked checkAppUpdates.Current
                    CheckBox.onIsCheckedChanged (fun e ->
                        match e.Source with
                        | :? CheckBox as cb ->
                            let enabled = cb.IsChecked = Nullable true
                            if enabled <> checkAppUpdates.Current then
                                checkAppUpdates.Set enabled
                                persist (fun st -> st.CheckAppUpdates <- enabled)
                        | _ -> ())
                ] :> IView
                WrapPanel.create [
                    WrapPanel.classes [ "actions" ]
                    WrapPanel.children [
                        Button.create [
                            Button.name "settings-check-updates-now"
                            Button.content (if updateCheckBusy.Current then t "settings.checkingUpdates" else t "settings.checkUpdatesNow")
                            Button.isEnabled (not updateCheckBusy.Current)
                            Button.onClick (fun _ ->
                                if not updateCheckBusy.Current then
                                    updateCheckBusy.Set true
                                    runPoolAsync
                                        (fun () -> svc.AppUpdates.CheckForUpdatesAsync(true))
                                        (fun info ->
                                            if not isDisposed.Value then
                                                updateCheckInfo.Set (Some info)
                                                updateCheckBusy.Set false)
                                        (fun _ ->
                                            if not isDisposed.Value then
                                                updateCheckInfo.Set (Some (DlsiteClient.Core.Models.AppUpdateInfo(DlsiteClient.Core.Models.AppUpdateStatus.Unavailable, svc.AppUpdates.CurrentVersion, null, null, null, null)))
                                                updateCheckBusy.Set false))
                        ] :> IView
                        match releaseUrl with
                        | Some _ ->
                            Button.create [
                                Button.name "settings-open-release"
                                Button.content (t "appUpdate.openRelease")
                                Button.onClick (fun _ ->
                                    let targetUrl =
                                        match updateCheckInfo.Current with
                                        | Some info when not (String.IsNullOrWhiteSpace info.ReleaseUrl) -> info.ReleaseUrl
                                        | _ -> DlsiteClient.Core.Services.AppUpdateService.CanonicalReleasesUrl
                                    svc.Shell.OpenUrl targetUrl)
                            ] |> View.withKey "settings-open-release" :> IView
                        | None -> ()
                    ]
                ] :> IView
                TextBlock.create [
                    TextBlock.name "settings-app-update-status"
                    TextBlock.text statusText
                    TextBlock.isVisible (statusText <> "")
                    TextBlock.textWrapping TextWrapping.Wrap
                ] :> IView
            ]

        let pageCards : IView list =
            [ accountCard; environmentCard; localImportCard; downloadCard; backupCard; loggingCard; externalOpenCard; inputCard; appUpdateCard ] @ linuxCard @ macOSCard @ windowsCard

        ScrollViewer.create [
            ScrollViewer.background Paper
            ScrollViewer.content (
                StackPanel.create [
                    StackPanel.margin 20.0
                    StackPanel.spacing 12.0
                    StackPanel.maxWidth 780.0
                    StackPanel.horizontalAlignment HorizontalAlignment.Left
                    StackPanel.children (
                        pageCards
                        @ [ TextBlock.create [
                              TextBlock.text (
                                if busy.Current then t "settings.working" else status.Current)
                              TextBlock.opacity 0.8
                              TextBlock.fontSize 13.0
                              TextBlock.textWrapping TextWrapping.Wrap
                           ] :> IView ])
                ])
        ])

let view () = viewWithNavigation (ref emptyNavigationFlush)
