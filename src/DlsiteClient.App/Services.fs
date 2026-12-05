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
    match s.ToLowerInvariant() with
    | "verbose" | "trace" -> LogEventLevel.Verbose
    | "debug" -> LogEventLevel.Debug
    | "warning" -> LogEventLevel.Warning
    | "error" -> LogEventLevel.Error
    | "fatal" | "critical" -> LogEventLevel.Fatal
    | _ -> LogEventLevel.Information

let private bootstrapLogger (logDir: string) (level: string) =
    Directory.CreateDirectory logDir |> ignore
    Log.Logger <-
        LoggerConfiguration()
            .MinimumLevel.Is(parseLevel level)
            .WriteTo.File(
                Path.Combine(logDir, "dlsite-client-.log"),
                rollingInterval = RollingInterval.Day,
                fileSizeLimitBytes = Nullable(20L * 1024L * 1024L),
                rollOnFileSizeLimit = true,
                retainedFileCountLimit = Nullable 14)
            .CreateLogger()

let build (_args: string[]) : AppServices =
    let paths: IPathConfig =
#if WINDOWS
        WindowsPathConfig() :> IPathConfig
#else
        LinuxPathConfig() :> IPathConfig
#endif

    let steam: ISteamEnvironment =
#if WINDOWS
        WindowsSteamEnvironment() :> ISteamEnvironment
#else
        LinuxSteamEnvironment() :> ISteamEnvironment
#endif

    Directory.CreateDirectory paths.AppDataRoot |> ignore
    bootstrapLogger paths.DefaultLogDirectory "Information"

    let localesDir =
        let candidates =
            [ Path.Combine(AppContext.BaseDirectory, "locales")
              Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "locales"))
              Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "locales")) ]
        candidates |> List.tryFind Directory.Exists |> Option.defaultValue (Path.Combine(AppContext.BaseDirectory, "locales"))

    let sc = ServiceCollection()
    sc.AddLogging(fun b ->
        b.ClearProviders() |> ignore
        b.AddSerilog(dispose = true) |> ignore) |> ignore

#if WINDOWS
    sc.AddSingleton<IGamepadSource, WindowsGamepadSource>() |> ignore
    sc.AddSingleton<ICredentialStore, WindowsCredentialStore>() |> ignore
    sc.AddSingleton<INestSettingsImporter, WindowsNestSettingsImporter>() |> ignore
    sc.AddSingleton<IProtocolHandler, WindowsProtocolHandler>() |> ignore
    sc.AddSingleton<IProcessLocale, WindowsProcessLocale>() |> ignore
    sc.AddSingleton<IStartupRegistration, WindowsStartupRegistration>() |> ignore
    sc.AddSingleton<IShell, WindowsShell>() |> ignore
#else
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

let get () =
    match shared with
    | Some s -> s
    | None -> failwith "Services not initialized"
