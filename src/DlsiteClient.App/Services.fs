module DlsiteClient.App.Services

open System
open System.IO
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging
open Serilog
open Serilog.Events
open DlsiteClient.Core
open DlsiteClient.Core.Services
open DlsiteClient.Platform
#if WINDOWS
open DlsiteClient.Platform.Windows
#else
open DlsiteClient.Platform.Linux
open DlsiteClient.Platform.MacOS
#endif
open DlsiteClient.App.Localization

type AppServices =
    { Provider: ServiceProvider
      Auth: AuthSession
      Library: LibraryService
      LocalImport: LocalImportService
      Backups: BackupManagerService
      SaveExport: SaveExportService
      Downloads: DownloadQueueService
      Revisions: RevisionHistoryService
      AppUpdates: AppUpdateService
      Gamepad: IGamepadSource
      Settings: SettingsService
      Launcher: LauncherService
      MediaOpener: MediaOpenerService
      SteamShortcuts: SteamShortcutService
      Paths: IPathConfig
#if WINDOWS
      NestImport: INestSettingsImporter
#endif
      Protocol: IProtocolHandler
      Startup: IStartupRegistration
      Shell: IShell
      LocalesDir: string }

let internal backupSize bytes =
    if bytes >= 1024L && bytes < 1048576L then Fmt.sizeBytes bytes
    else Fmt.sizePlain bytes

let internal backupError fallback (ex: exn) =
    match ex with
    | :? BackupOperationException as error ->
        let message = t error.ErrorKey
        if message = error.ErrorKey then t fallback else message
    | _ -> t fallback

let private parseLevel (s: string) =
    if String.IsNullOrWhiteSpace s then LogEventLevel.Information
    else
        match s.Trim().ToLowerInvariant() with
        | "verbose" | "trace" -> LogEventLevel.Verbose
        | "debug" -> LogEventLevel.Debug
        | "warning" | "warn" -> LogEventLevel.Warning
        | "error" -> LogEventLevel.Error
        | "fatal" | "critical" -> LogEventLevel.Fatal
        | _ -> LogEventLevel.Information

type internal SwitchableFileLogSink() =
    let gate = obj ()
    let levelSwitch = Serilog.Core.LoggingLevelSwitch(LogEventLevel.Information)
    let mutable currentDir = ""
    let mutable inner: Serilog.Core.Logger option = None
    let mutable disposed = false

    member _.LevelSwitch = levelSwitch

    member _.Configure(logDir: string, level: string) =
        if String.IsNullOrWhiteSpace logDir then
            invalidArg "logDir" "Log directory must not be empty."
        let normalizedDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(logDir.Trim()))
        Directory.CreateDirectory normalizedDir |> ignore
        let parsedLevel = parseLevel level
        let comparison =
            if OperatingSystem.IsWindows() then StringComparison.OrdinalIgnoreCase
            else StringComparison.Ordinal
        let mutable toDispose: Serilog.Core.Logger option = None
        lock gate (fun () ->
            if not disposed then
                levelSwitch.MinimumLevel <- parsedLevel
                let dirChanged =
                    inner.IsNone
                    || not (String.Equals(currentDir, normalizedDir, comparison))
                if dirChanged then
                    let next =
                        LoggerConfiguration()
                            .MinimumLevel.Verbose()
                            .WriteTo.File(
                                Path.Combine(normalizedDir, "dlsite-client-.log"),
                                rollingInterval = RollingInterval.Day,
                                fileSizeLimitBytes = Nullable(20L * 1024L * 1024L),
                                rollOnFileSizeLimit = true,
                                retainedFileCountLimit = Nullable 14)
                            .CreateLogger()
                    toDispose <- inner
                    inner <- Some next
                    currentDir <- normalizedDir)
        toDispose |> Option.iter (fun old -> old.Dispose())

    interface Serilog.Core.ILogEventSink with
        member _.Emit(logEvent) =
            lock gate (fun () ->
                if not disposed then
                    match inner with
                    | Some logger -> logger.Write(logEvent)
                    | None -> ())

    member _.Close() =
        let mutable toDispose: Serilog.Core.Logger option = None
        lock gate (fun () ->
            toDispose <- inner
            inner <- None
            currentDir <- "")
        toDispose |> Option.iter (fun old -> old.Dispose())

    interface IDisposable with
        member _.Dispose() =
            let mutable toDispose: Serilog.Core.Logger option = None
            lock gate (fun () ->
                if not disposed then
                    disposed <- true
                    toDispose <- inner
                    inner <- None
                    currentDir <- "")
            toDispose |> Option.iter (fun old -> old.Dispose())

let private rootLogGate = obj ()
let private rootLogSink = new SwitchableFileLogSink()
let mutable private rootLoggerInitialized = false

let private ensureRootLogger () =
    lock rootLogGate (fun () ->
        if not rootLoggerInitialized then
            Log.Logger <-
                LoggerConfiguration()
                    .MinimumLevel.ControlledBy(rootLogSink.LevelSwitch)
                    .WriteTo.Sink(rootLogSink)
                    .CreateLogger()
            AppDomain.CurrentDomain.ProcessExit.Add(fun _ -> (rootLogSink :> IDisposable).Dispose())
            rootLoggerInitialized <- true)

let private bootstrapLogger (logDir: string) (level: string) =
    ensureRootLogger ()
    rootLogSink.Configure(logDir, level)

let build (_args: string[]) : AppServices =
    let paths: IPathConfig =
#if WINDOWS
        WindowsPathConfig() :> IPathConfig
#else
        if OperatingSystem.IsMacOS() then MacPathConfig() :> IPathConfig
        else LinuxPathConfig() :> IPathConfig
#endif

    let steam: ISteamEnvironment =
#if WINDOWS
        WindowsSteamEnvironment() :> ISteamEnvironment
#else
        if OperatingSystem.IsMacOS() then MacSteamEnvironment() :> ISteamEnvironment
        else LinuxSteamEnvironment() :> ISteamEnvironment
#endif

    Directory.CreateDirectory paths.AppDataRoot |> ignore
    bootstrapLogger paths.DefaultLogDirectory "Information"

    let localesDir =
        let candidates =
            [ Path.Combine(AppContext.BaseDirectory, "locales")
              Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Resources", "locales"))
              Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "locales"))
              Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "locales")) ]
        candidates |> List.tryFind Directory.Exists |> Option.defaultValue (Path.Combine(AppContext.BaseDirectory, "locales"))

    let sc = ServiceCollection()
    sc.AddLogging(fun b ->
        b.ClearProviders() |> ignore
        b.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.Trace) |> ignore
        b.AddSerilog(Log.Logger, dispose = false) |> ignore) |> ignore

#if WINDOWS
    sc.AddSingleton<IGamepadSource, WindowsGamepadSource>() |> ignore
    sc.AddSingleton<ICredentialStore, WindowsCredentialStore>() |> ignore
    sc.AddSingleton<INestSettingsImporter, WindowsNestSettingsImporter>() |> ignore
    sc.AddSingleton<IProtocolHandler, WindowsProtocolHandler>() |> ignore
    sc.AddSingleton<IProcessLocale, WindowsProcessLocale>() |> ignore
    sc.AddSingleton<IStartupRegistration, WindowsStartupRegistration>() |> ignore
    sc.AddSingleton<IShell, WindowsShell>() |> ignore
#else
    if OperatingSystem.IsMacOS() then
        sc.AddSingleton<IGamepadSource>(fun _ -> new MacGamepadSource() :> IGamepadSource) |> ignore
        sc.AddSingleton<ICredentialStore>(fun _ -> MacCredentialStore() :> ICredentialStore) |> ignore
        sc.AddSingleton<IProtocolHandler>(fun _ -> MacProtocolHandler() :> IProtocolHandler) |> ignore
        sc.AddSingleton<IStartupRegistration>(fun _ -> MacStartupRegistration() :> IStartupRegistration) |> ignore
        sc.AddSingleton<IShell>(fun _ -> MacShell() :> IShell) |> ignore
        sc.AddSingleton<IProcessLocale>(fun _ -> MacProcessLocale(paths.AppDataRoot) :> IProcessLocale) |> ignore
    else
        sc.AddSingleton<IGamepadSource, LinuxGamepadSource>() |> ignore
        sc.AddSingleton<ICredentialStore, LinuxCredentialStore>() |> ignore
        sc.AddSingleton<IProtocolHandler, LinuxProtocolHandler>() |> ignore
        sc.AddSingleton<IStartupRegistration, LinuxStartupRegistration>() |> ignore
        sc.AddSingleton<IShell, LinuxShell>() |> ignore
        sc.AddSingleton<IProcessLocale, LinuxProcessLocale>() |> ignore
#endif

    sc.AddDlsiteCore(paths) |> ignore

    let sp = sc.BuildServiceProvider()
    let settings = sp.GetRequiredService<SettingsService>()

    bootstrapLogger settings.Current.LogDirectory settings.Current.LogLevel
    globalI18n.Load(settings.Current.UiLocale, localesDir)

    let auth = sp.GetRequiredService<AuthSession>()
    auth.RestoreAsync().GetAwaiter().GetResult()

    let protocol = sp.GetRequiredService<IProtocolHandler>()
    match Environment.ProcessPath with
    | null -> ()
    | exe -> protocol.Register(AppProtocol.Scheme, exe)

    let library = sp.GetRequiredService<LibraryService>()
    let launcher = sp.GetRequiredService<LauncherService>()
    // The launch monitor invokes this on the thread pool before publishing Idle.
    launcher.add_PlaytimeUpdated(Action(library.RefreshPlaytimeSnapshot))

    { Provider = sp
      Auth = auth
      Library = library
      LocalImport = sp.GetRequiredService<LocalImportService>()
      Backups = sp.GetRequiredService<BackupManagerService>()
      SaveExport = sp.GetRequiredService<SaveExportService>()
      Downloads = sp.GetRequiredService<DownloadQueueService>()
      Revisions = sp.GetRequiredService<RevisionHistoryService>()
      AppUpdates = sp.GetRequiredService<AppUpdateService>()
      Gamepad = sp.GetRequiredService<IGamepadSource>()
      Settings = settings
      Launcher = launcher
      MediaOpener = sp.GetRequiredService<MediaOpenerService>()
      SteamShortcuts = SteamShortcutService(steam)
      Paths = paths
#if WINDOWS
      NestImport = sp.GetRequiredService<INestSettingsImporter>()
#endif
      Protocol = protocol
      Startup = sp.GetRequiredService<IStartupRegistration>()
      Shell = sp.GetRequiredService<IShell>()
      LocalesDir = localesDir }

let mutable shared: AppServices option = None

/// When protocol play needs an exe picker, MainView opens this work's detail.
// Set only while the Steam executable picker owns the desktop lifetime.
let mutable internal steamLaunchPicker: (LaunchDecision * (string -> bool -> unit)) option = None

let mutable pendingPlayWorkno: string option = None

let applyLogSettings (logDir: string) (level: string) =
    bootstrapLogger logDir level
    Log.Information("Log settings applied: {LogDirectory} ({LogLevel})", logDir, level)

let closeLogging () =
    rootLogSink.Close()

let get () =
    match shared with
    | Some s -> s
    | None -> failwith "Services not initialized"
