open System
open System.IO
open System.Net
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open Avalonia
open Avalonia.Controls
open Avalonia.Controls.Primitives
open Avalonia.Headless
open Avalonia.Interactivity
open Avalonia.Input
open Avalonia.Automation
open Avalonia.LogicalTree
open Avalonia.Threading
open Microsoft.Extensions.DependencyInjection
open DlsiteClient.Core
open DlsiteClient.Core.Models
open DlsiteClient.Core.Services
open DlsiteClient.Core.Storage
open DlsiteClient.Platform
open DlsiteClient.Platform.Linux
open DlsiteClient.App

// No network, account, downloads or real library are used.
let mutable offlineHttpOverride: (HttpRequestMessage -> HttpResponseMessage option) = fun _ -> None
type OfflineHandler() =
    inherit HttpMessageHandler()
    override _.SendAsync(req, _) =
        match offlineHttpOverride req with
        | Some res -> Task.FromResult(res)
        | None -> Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK, Content = new StringContent("{}")))
type OfflineClients() =
    interface IHttpClientFactory with
        member _.CreateClient _ = new HttpClient(new OfflineHandler())

type UiGames() =
    let mutable running = false
    member _.Running with get() = running and set value = running <- value
    interface IGameProcesses with member _.IsRunning _ = running

type UiStarter() =
    let mutable calls = 0
    let mutable lastExe = ""
    let mutable lastOptions = GameLaunchOptions()
    member val Tools: CompatibilityTool array = [||] with get, set
    member _.LastOptions = lastOptions
    member _.Calls = calls
    member _.LastExe = lastExe
    interface IProcessLocale with
        member _.StartWithLocale(exe, _, options) =
            lastExe <- exe
            lastOptions <- options
            Interlocked.Increment(&calls) |> ignore
            null
        member this.DiscoverCompatibilityTools() = this.Tools

type UiCredentials() =
    let store = System.Collections.Concurrent.ConcurrentDictionary<string, string>()
    interface ICredentialStore with
        member _.SaveAsync(k, v, _) = store[k] <- v; Task.CompletedTask
        member _.GetAsync(k, _) =
            match store.TryGetValue k with
            | true, v -> Task.FromResult<string>(v)
            | _ -> Task.FromResult<string>(null)
        member _.DeleteAsync(k, _) = store.TryRemove k |> ignore; Task.CompletedTask

type RecordingShell() =
    let mutable opened = ""
    let mediaCalls = System.Collections.Concurrent.ConcurrentQueue<string option * string * bool>()
    member _.Opened = opened
    member _.MediaCalls = mediaCalls.ToArray()
    member val OpenResult = ShellOpenResult.Confirmed with get, set
    interface IShell with
        member _.OpenFolder path = opened <- path
        member _.OpenUrl _ = ()
        member this.OpenPath path =
            mediaCalls.Enqueue((None, path, Dispatcher.UIThread.CheckAccess()))
            this.OpenResult
        member _.OpenWithApp(appPath, targetPath) = mediaCalls.Enqueue((Some appPath, targetPath, Dispatcher.UIThread.CheckAccess()))
let args = Environment.GetCommandLineArgs()
if args.Length = 3 && args.[1] = "--delayed-open-exit" then
    Thread.Sleep 200
    Environment.Exit(int args.[2])

let screenshotDirectory = Environment.GetEnvironmentVariable("DLSITE_UI_SCREENSHOTS")
AppBuilder.Configure<App>().UseSkia().WithInterFont() |> Program.configurePlatformFonts "ja" |> fun b -> b.UseHeadless(AvaloniaHeadlessPlatformOptions(UseHeadlessDrawing = false)).SetupWithoutStarting() |> ignore
let root = Path.Combine(Path.GetTempPath(), "dlsite-library-ui-" + Guid.NewGuid().ToString("N"))
Directory.CreateDirectory root |> ignore
let paths =
    { new IPathConfig with
        member _.AppDataRoot = root
        member _.DefaultLibraryDirectory = Path.Combine(root, "absent-library")
        member _.DefaultCacheDirectory = Path.Combine(root, "cache")
        member _.DefaultLogDirectory = Path.Combine(root, "logs") }
let services = ServiceCollection()
services.AddLogging() |> ignore
services.AddSingleton<ICredentialStore, UiCredentials>() |> ignore
services.AddSingleton<IGameProcesses, UiGames>() |> ignore
services.AddSingleton<IProcessLocale, UiStarter>() |> ignore
services.AddSingleton<IShell, RecordingShell>() |> ignore
services.AddDlsiteCore paths |> ignore
services.AddSingleton<IHttpClientFactory, OfflineClients>() |> ignore
services.AddSingleton<LauncherService>(fun sp ->
    LauncherService(sp.GetRequiredService<LibraryDatabase>(), sp.GetRequiredService<IProcessLocale>(),
        sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<LauncherService>>(), sp.GetRequiredService<IGameProcesses>(), sp.GetRequiredService<SettingsService>(),
        paths = sp.GetRequiredService<IPathConfig>(), LaunchLockDirectory = Path.Combine(root, "launch-locks"))) |> ignore
let provider = services.BuildServiceProvider()
let settings = provider.GetRequiredService<SettingsService>()
settings.Update(fun s -> s.LibraryDirectory <- Path.Combine(root, "not-created"); s.UiLocale <- "ja"; s.VisibleColumns <- "purchaseDate,maker,workType,rating,salesDate,downloaded,extractSize,update")
Localization.globalI18n.Load("ja", Path.GetFullPath "locales")
let db = provider.GetRequiredService<LibraryDatabase>()
let works =
    [ for i in 1..25 ->
        WorkItem(Workno = "RJ" + i.ToString("D3"), WorkName = "WORK-" + i.ToString("D3"),
                 RegistDate = DateTime(2026,1,1).AddDays(float i).ToString("yyyy-MM-dd"),
                 TagsJson = (if i % 2 = 0 then "[\"school\"]" else "[\"school uniform\"]"),
                 IsDownloaded = true, LocalUpdateDate = "2025-01-01", UpdateDate = if i % 2 = 0 then "2026-01-01" else "2024-01-01") ]
db.UpsertWorks works
let library = provider.GetRequiredService<LibraryService>()
let launcher = provider.GetRequiredService<LauncherService>()
launcher.add_PlaytimeUpdated(Action(library.RefreshPlaytimeSnapshot))
type TestGamepad() =
    let mutable nextSnapshot = GamepadSnapshot(false, GamepadButtons.None, 0.0f, 0.0f)
    member _.Snapshot with get() = nextSnapshot and set value = nextSnapshot <- value
    interface IGamepadSource with
        member _.TryPoll(snapshot) =
            snapshot <- nextSnapshot
            nextSnapshot.Connected
        member _.Dispose() = ()

let testGamepad = new TestGamepad()
Services.shared <- Some {
    Provider = provider; Auth = provider.GetRequiredService<AuthSession>(); Library = library
    LocalImport = provider.GetRequiredService<LocalImportService>()
    Backups = provider.GetRequiredService<BackupManagerService>()
    SaveExport = provider.GetRequiredService<SaveExportService>()
    Downloads = provider.GetRequiredService<DownloadQueueService>(); Settings = settings
    Launcher = launcher; MediaOpener = provider.GetRequiredService<MediaOpenerService>(); Paths = paths
    Revisions = provider.GetRequiredService<RevisionHistoryService>()
    AppUpdates = provider.GetRequiredService<AppUpdateService>()
    Gamepad = testGamepad :> IGamepadSource
    SteamShortcuts = SteamShortcutService(LinuxSteamEnvironment(), steamUserdataRootsOverride = [||])
    Protocol = LinuxProtocolHandler(); Startup = LinuxStartupRegistration(); Shell = provider.GetRequiredService<IShell>(); LocalesDir = Path.GetFullPath "locales" }
let window = Window(Width = 1600., Height = 1000.)
Dialogs.setDefaultOwner (Some window)
window.Content <- Views.LibraryView.view ignore ignore
window.Show()
let pump () =
    for _ in 1..20 do
        Dispatcher.UIThread.RunJobs()
        Thread.Sleep 5
let descendants () = window.GetLogicalDescendants() |> Seq.toList
let buttons () = descendants () |> List.choose (function :? Button as b -> Some b | _ -> None)
let click (b: Button) = b.RaiseEvent(RoutedEventArgs(Button.ClickEvent)); pump ()
let textOf (c: Control) =
    c.GetLogicalDescendants() |> Seq.choose (function :? TextBlock as t -> Some t.Text | _ -> None) |> String.concat " "
let rows () =
    descendants () |> List.choose (function
        | :? CheckBox as cb when cb.Content = null ->
            let mutable parent = cb.GetLogicalParent()
            let mutable title = ""
            while parent <> null && title = "" do
                match parent with
                | :? Border as border ->
                    let text = textOf border
                    if text.Contains "WORK-" then title <- works |> List.find (fun w -> text.Contains w.WorkName) |> fun w -> w.Workno
                | _ -> ()
                parent <- parent.GetLogicalParent()
            if title = "" then None else Some(title, cb)
        | _ -> None)
let checkedIds () = rows () |> List.choose (fun (id, cb) -> if cb.IsChecked = Nullable true then Some id else None) |> Set.ofList
let check expected label =
    let actual = checkedIds ()
    if actual <> Set.ofList expected then failwith (String.Concat(label, ": expected ", String.Join(",",expected), "; actual ",String.Join(",",actual)))
    Console.WriteLine("PASS " + label)
let userToggle (cb: CheckBox) =
    // ToggleButton changes its value before it raises Click for mouse/keyboard input.
    cb.IsChecked <- Nullable(not (cb.IsChecked = Nullable true))
    cb.RaiseEvent(RoutedEventArgs(Button.ClickEvent))
    pump ()
pump ()
check [] "initial selection is empty"
let updateHeader = buttons () |> List.find (fun b -> string b.Content = Localization.t "library.col.update")
let initialFirst = rows () |> List.head |> fst

click updateHeader
click (buttons () |> List.find (fun b -> string b.Content = Localization.t "library.col.update" + " ▲"))


let firstId, firstBox = rows () |> List.head
if firstId = initialFirst then failwith "Update sort did not reorder the fixture"
userToggle firstBox
check [firstId] "update sort selects only the clicked work"
// A redraw must not change the selection.
library.Reload(); pump ()
check [firstId] "library redraw keeps selection identity"
let secondId, secondBox = rows () |> List.find (fun (id, _) -> id <> firstId)
userToggle secondBox
check [firstId;secondId] "second click adds exactly one work"
userToggle (rows () |> List.find (fun (id, _) -> id = firstId) |> snd)
check [secondId] "uncheck removes only the clicked work"
let byLabel key =
    buttons ()
    |> List.find (fun b ->
        let label = string b.Content
        if key <> "library.filters" then label = Localization.t key
        else
            let format = Localization.t "library.filters.count"
            label.StartsWith(format.Substring(0, format.IndexOf("{0}", StringComparison.Ordinal)), StringComparison.Ordinal))
click (buttons () |> List.find (fun b -> string b.Content = Localization.t "library.col.update" + " ▼"))
check [secondId] "sorting with selection does not select other works"
click (byLabel "library.mode.grid")
check [secondId] "grid keeps the selected work"
let gridId, gridBox = rows () |> List.find (fun (id,_) -> id <> secondId)
userToggle gridBox
check [secondId;gridId] "grid click adds only its work"
library.Reload(); pump ()
check [secondId;gridId] "grid redraw keeps selection identity"
click (byLabel "library.mode.hybrid")
check [secondId;gridId] "hybrid keeps selection"
let searchBox = descendants () |> List.pick (function :? TextBox as tb when string tb.PlaceholderText = Localization.t "library.search" -> Some tb | _ -> None)
let searchWork = works |> List.find (fun w -> w.Workno = secondId)
searchBox.Text <- searchWork.WorkName; pump ()
check [secondId] "filter hides unrelated selected works without transferring selection"
searchBox.Text <- ""; pump ()
check [secondId;gridId] "clearing filter restores the same selected works"
click (byLabel "library.next")
let pageId, pageBox = rows () |> List.head
if pageId = secondId || pageId = gridId then failwith "Paging fixture did not move to another work"
check [] "next page has no inherited checkmarks"
userToggle pageBox
check [pageId] "hybrid click on next page selects only its work"
click (byLabel "library.prev")
check [secondId;gridId] "previous page retains its own selection"
click (byLabel "library.next")
check [pageId] "return to next page retains its own selection"
let assertUi ok label = if not ok then failwith label else Console.WriteLine("PASS " + label)
let filtersOpen () = descendants () |> List.exists (function :? CheckBox as cb when string cb.Content = Localization.t "library.filter.updates" -> true | _ -> false)
assertUi (not (filtersOpen ())) "filters stay collapsed by default"
let ensureFiltersOpen () = if not (filtersOpen ()) then click (byLabel "library.filters")
ensureFiltersOpen ()
let favoritesBox = descendants () |> List.pick (function :? CheckBox as cb when string cb.Content = Localization.t "library.filter.favorites" -> Some cb | _ -> None)
userToggle favoritesBox
assertUi ((rows ()).IsEmpty) "favorite filter may narrow to an empty catalog"
assertUi ((string (byLabel "library.filters").Content) = (Localization.t "library.filters.count").Replace("{0}", "1")) "filter badge counts active filters"
let resetButton = buttons () |> List.find (fun b -> string b.Content = Localization.t "library.filters.reset")
click resetButton
assertUi ((rows ()).Length = 20) "filter disclosure reset restores first page"
let updatesBox () = descendants () |> List.pick (function :? CheckBox as cb when string cb.Content = Localization.t "library.filter.updates" -> Some cb | _ -> None)
userToggle (updatesBox ())
assertUi ((rows ()).Length = 12 && rows () |> List.forall (fun (id,_) -> (works |> List.find (fun w -> w.Workno = id)).HasUpdate)) "update filter resets paging and shows only outdated installs"
ensureFiltersOpen ()
click (buttons () |> List.find (fun b -> (string b.Content).EndsWith(Localization.t "library.tagFilter")))
let tagBox tag = descendants () |> List.pick (function :? CheckBox as cb when string cb.Content = tag -> Some cb | _ -> None)
userToggle (tagBox "school uniform")
assertUi ((rows ()).IsEmpty) "tag and update filters combine in the UI"
userToggle (updatesBox ())
assertUi ((rows ()).Length = 13) "tag filter uses the complete tag name"
userToggle (tagBox "school")
assertUi ((rows ()).IsEmpty) "match-all requires both selected tags"
assertUi ((tagBox "school").IsChecked = Nullable true && (tagBox "school uniform").IsChecked = Nullable true) "multiple tags stay checked"
click (byLabel "library.tags.matchAny")
assertUi ((rows ()).Length = 20) "match-any combines selected tags"
let tagSearchBox = descendants () |> List.pick (function :? TextBox as tb when string tb.PlaceholderText = Localization.t "library.tags.search" -> Some tb | _ -> None)
tagSearchBox.Text <- "uniform"; pump ()
assertUi ((rows ()).Length = 20) "tag search does not change selected filters"
assertUi (descendants () |> List.exists (function :? CheckBox as cb -> string cb.Content = "school" | _ -> false) |> not) "tag search narrows choices"
click (buttons () |> List.find (fun b -> (string b.Content).EndsWith(Localization.t "library.tagFilter")))
click (byLabel "library.tags.clear")
assertUi ((rows ()).Length = 20) "clear tags is available with tag section collapsed"
// A large catalog creates only one batch of controls, while search covers every tag.
works.Head.TagsJson <- System.Text.Json.JsonSerializer.Serialize(Array.append [| "school uniform" |] [| for i in 1..130 -> "zz-tag-" + i.ToString("D3") |])
db.UpsertWorks [works.Head]
library.Reload()
pump ()
click (buttons () |> List.find (fun b -> (string b.Content).EndsWith(Localization.t "library.tagFilter")))
let searchTags () = descendants () |> List.pick (function :? TextBox as tb when string tb.PlaceholderText = Localization.t "library.tags.search" -> Some tb | _ -> None)
(searchTags ()).Text <- ""
pump ()
let catalogBoxes () = descendants () |> List.choose (function :? CheckBox as cb when (string cb.Content).StartsWith("zz-tag-") || string cb.Content = "school" || string cb.Content = "school uniform" -> Some cb | _ -> None)
assertUi ((catalogBoxes ()).Length = 60) "large tag catalog initially renders only sixty choices"
click (byLabel "library.tags.showMore")
assertUi ((catalogBoxes ()).Length = 120) "show more expands the tag batch"
(searchTags ()).Text <- "zz-tag-130"
pump ()
assertUi ((catalogBoxes ()).Length = 1) "search reaches tags beyond rendered batches"
userToggle (tagBox "zz-tag-130")
assertUi ((rows ()).Length = 1) "selecting a searched tag filters the library"
(searchTags ()).Text <- "no-such-tag"
pump ()
assertUi (descendants () |> List.exists (function :? TextBlock as tb -> tb.Text = Localization.t "library.tags.noResults" | _ -> false)) "empty tag search explains no results"
assertUi ((rows ()).Length = 1) "empty search results retain selected filters"
click (byLabel "library.tags.clear")
let detailWork = works.Head
let gameDir = Path.Combine(root, "installed-game")
Directory.CreateDirectory gameDir |> ignore
let gameExe = Path.Combine(gameDir,"Game.exe")
File.WriteAllText(gameExe,"not executed")
detailWork.InstallPath <- gameDir
detailWork.SelectedExe <- gameExe
db.SetDownloaded(detailWork.Workno, true, detailWork.InstallPath, detailWork.LocalUpdateDate)
db.SetSelectedExe(detailWork.Workno, gameExe, false)
library.Reload(); pump ()
window.Content <- Views.DetailView.view detailWork.Workno ignore
pump ()
assertUi (descendants () |> List.exists (function :? TextBlock as tb -> tb.Text = "school uniform" | _ -> false)) "detail displays cached genre tags"
let tagScroller = descendants () |> List.pick (function :? ScrollViewer as v when v.Name = "detail-tags" -> Some v | _ -> None)
assertUi (tagScroller.Bounds.Height <= 120. && tagScroller.Extent.Height > tagScroller.Viewport.Height) "large detail tag list stays in a bounded scroll area"
let folder = byLabel "detail.openFolder"
assertUi folder.IsEnabled "installed work enables Open game folder"
click folder
assertUi ((provider.GetRequiredService<IShell>() :?> RecordingShell).Opened = gameDir) "Open game folder uses the recorded install path"
click (byLabel "detail.play")
let waitFor state =
    let mutable attempts = 0
    while launcher.GetLaunchState(detailWork.Workno) <> state && attempts < 25 do
        pump (); attempts <- attempts + 1
    assertUi (launcher.GetLaunchState(detailWork.Workno) = state) ("launch state reaches " + string state)
waitFor GameLaunchState.Starting
assertUi (descendants () |> List.exists (function :? ProgressBar as p -> p.IsIndeterminate | _ -> false)) "Start shows an indeterminate loading indicator"
assertUi (not (byLabel "detail.play").IsEnabled) "Start is disabled while the process is pending"
launcher.ConfirmAndLaunch(detailWork.Workno, gameExe, false, false)
assertUi ((provider.GetRequiredService<IProcessLocale>() :?> UiStarter).Calls = 1) "repeated Start does not open another game"
(provider.GetRequiredService<IGameProcesses>() :?> UiGames).Running <- true
waitFor GameLaunchState.Running
pump ()
assertUi (not (descendants () |> List.exists (function :? ProgressBar as p -> p.IsIndeterminate | _ -> false))) "spinner stops when the process appears"
assertUi (not (byLabel "launcher.running").IsEnabled) "running game keeps Start disabled"
(provider.GetRequiredService<IGameProcesses>() :?> UiGames).Running <- false
waitFor GameLaunchState.Idle
pump ()
assertUi ((byLabel "detail.play").IsEnabled) "process exit enables Start again"
detailWork.InstallPath <- Path.Combine(root,"missing-game")
db.SetDownloaded(detailWork.Workno, true, detailWork.InstallPath, detailWork.LocalUpdateDate)
db.SetSelectedExe(detailWork.Workno, gameExe, false); library.Reload(); pump ()
assertUi (not (byLabel "detail.openFolder").IsEnabled) "missing directory disables Open game folder"
// Exercise keyboard activation through the real headless input boundary.
let mutable keyboardOpened = ""
window.Content <- Views.LibraryView.view (fun id -> keyboardOpened <- id) ignore
pump ()
for modeKey in [ "library.mode.grid"; "library.mode.hybrid" ] do
    click (byLabel modeKey)
    let card = descendants () |> List.pick (function :? Border as b when b.Classes.Contains("work") -> Some b | _ -> None)
    assertUi (not (String.IsNullOrWhiteSpace(AutomationProperties.GetName card))) (modeKey + " has an accessible work name")
    keyboardOpened <- ""
    assertUi (card.Focus(NavigationMethod.Tab)) (modeKey + " accepts keyboard focus")
    window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r")
    window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r")
    pump ()
    assertUi (works |> List.exists (fun w -> w.Workno = keyboardOpened)) (modeKey + " opens detail with Enter")

if not (String.IsNullOrEmpty screenshotDirectory) then
    Directory.CreateDirectory screenshotDirectory |> ignore
let capture name =
    if not (String.IsNullOrEmpty screenshotDirectory) then
        window.UpdateLayout()
        pump ()
        use frame = window.CaptureRenderedFrame()
        if isNull frame then failwith ("No rendered frame: " + name)
        frame.Save(Path.Combine(screenshotDirectory, name + ".png"))

for locale in [ "ja"; "zh-TW" ] do
    Localization.globalI18n.Load(locale, Path.GetFullPath "locales")
    for width in [ 960.; 1280.; 1440. ] do
        settings.Update(fun s -> s.ViewMode <- LibraryViewMode.List)
        window.Width <- width
        window.Height <- 800.
        window.Content <- Views.MainView.view ()
        pump ()
        for key in [ "library.mode.list"; "library.mode.grid"; "library.mode.hybrid"; "library.filters"; "library.action.updateAll" ] do
            let button =
                if key <> "library.action.updateAll" then byLabel key
                else
                    let format = Localization.t key
                    let prefix = format.Substring(0, format.IndexOf("{0}", StringComparison.Ordinal))
                    buttons () |> List.find (fun b -> (string b.Content).StartsWith(prefix, StringComparison.Ordinal))
            let point = button.TranslatePoint(Point(0., 0.), window).Value
            assertUi (point.X >= 176. && point.X + button.Bounds.Width <= width && point.Y >= 0. && point.Y + button.Bounds.Height <= 800.)
                (locale + " " + string width + " " + key + " stays inside window")
        if width = 960. then
            let resultsY =
                descendants ()
                |> List.choose (function
                    | :? TextBlock as tb when tb.Text = Localization.t "library.col.title" ->
                        let point = tb.TranslatePoint(Point(0., 0.), window)
                        if point.HasValue then Some point.Value.Y else None
                    | _ -> None)
                |> List.tryHead
            assertUi (resultsY |> Option.exists (fun y -> y < 230.))
                (locale + " compact controls reveal the catalog near the top of 960px view")
        capture (locale + "-library-list-" + string width)
        if width = 960. then
            (byLabel "nav.library").Focus(NavigationMethod.Tab) |> ignore
            capture (locale + "-navigation-focus-960")
        if width <> 1280. then
            click (byLabel "library.mode.grid")
            capture (locale + "-library-grid-" + string width)
            click (byLabel "library.mode.hybrid")
            capture (locale + "-library-hybrid-" + string width)
            click (byLabel "nav.downloads")
            capture (locale + "-downloads-" + string width)
            click (byLabel "nav.settings")
            capture (locale + "-settings-" + string width)
            click (byLabel "nav.library")
            click (byLabel "library.mode.hybrid")
            let firstWork = descendants () |> List.pick (function :? Border as b when b.Classes.Contains("work") -> Some b | _ -> None)
            firstWork.Focus(NavigationMethod.Tab) |> ignore
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r")
            window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r")
            pump ()
            capture (locale + "-detail-" + string width)


// Restore the Downloads fixture's original locale after the render coverage.
Localization.globalI18n.Load("ja", Path.GetFullPath "locales")

// Downloads queue UI. Seed persisted jobs, rebuild the queue service from the isolated database,
// and hold the auth pause so the pump never starts a real download.
let seedJob workno name state order =
    DownloadJob(Workno = workno, WorkName = name, State = state, QueueOrder = order,
                BytesDownloaded = 123L, BytesTotal = 456L, ProgressPercent = 42.0)
db.SaveDownloadJobs([|
    seedJob "RJ900" "DL-PAUSED-A" DownloadJobState.Paused 0
    seedJob "RJ901" "DL-PAUSED-B" DownloadJobState.Paused 1
    seedJob "RJ902" "DL-DONE" DownloadJobState.Completed 2
    seedJob "RJ903" "DL-FAILED" DownloadJobState.Failed 3
    seedJob "RJ904" "DL-CORRUPT" DownloadJobState.CorruptArchive 4 |])
let dlQueue = Microsoft.Extensions.DependencyInjection.ActivatorUtilities.CreateInstance<DownloadQueueService>(provider)
dlQueue.PauseForAuth()
Services.shared <- Some { Services.shared.Value with Downloads = dlQueue }
window.Content <- Views.DownloadsView.view ()
pump ()
let textExists pred = descendants () |> List.exists (function :? TextBlock as tb -> pred tb.Text | _ -> false)
let headingText key count = String.Format("{0} ({1})", Localization.t key, count)
let headingExists key count = textExists (fun s -> s = headingText key count)
let buttonCount key = buttons () |> List.filter (fun b -> string b.Content = Localization.t key) |> List.length
let dbJobs () = [ for j in db.LoadDownloadJobs() -> j ]
assertUi (headingExists "downloads.active" 0) "downloads renders the Active section card"
assertUi (headingExists "downloads.upNext" 2) "downloads groups paused jobs under Up Next"
assertUi (headingExists "downloads.completed" 3) "downloads groups finished, failed and corrupt jobs under Completed"
assertUi (textExists (fun s -> s = Localization.t "downloads.empty")) "empty Active section shows the localized empty state"
assertUi (buttonCount "downloads.moveUp" = 2 && buttonCount "downloads.moveDown" = 2) "Up Next rows expose reorder actions"
assertUi (buttonCount "downloads.resume" = 3 && buttonCount "downloads.redownload" = 1 && buttonCount "downloads.openLibrary" = 1) "row actions match each job state"
assertUi (descendants () |> List.filter (function :? TextBlock as tb -> (isNull >> not) tb.Text && tb.Text.Contains(Localization.t "downloads.state.paused") | _ -> false) |> List.length = 2) "paused rows show the localized paused state"
assertUi (textExists (fun s -> s.Contains(Localization.t "downloads.corruptArchive"))) "corrupt row shows the localized corrupt state"
assertUi (textExists (fun s -> s = Localization.t "auth.queuePaused")) "auth pause banner is visible in the downloads heading"
click (buttons () |> List.find (fun b -> string b.Content = Localization.t "downloads.resume"))
pump ()
assertUi ((dbJobs () |> List.find (fun j -> j.Workno = "RJ900")).State = DownloadJobState.Queued) "per-row resume requeues that paused job"
assertUi (headingExists "downloads.upNext" 2) "requeued job stays visible under Up Next while the pump is gated"
click (buttons () |> List.filter (fun b -> string b.Content = Localization.t "downloads.moveUp") |> List.item 1)
pump ()
let movedOrder = dbJobs () |> List.map (fun j -> j.Workno) |> List.filter (fun w -> w.StartsWith "RJ90")
assertUi (movedOrder = [ "RJ901"; "RJ900"; "RJ902"; "RJ903"; "RJ904" ]) "move up persists the new queue order"
let resumeAllBtn () = buttons () |> List.find (fun b -> string b.Content = Localization.t "downloads.resumeAll")
assertUi (resumeAllBtn().IsEnabled) "Resume all is enabled while a paused job exists"
click (resumeAllBtn ())
pump ()
assertUi ((dbJobs () |> List.find (fun j -> j.Workno = "RJ903")).State = DownloadJobState.Queued) "resume all requeues the failed job"
assertUi (headingExists "downloads.upNext" 3 && headingExists "downloads.completed" 2) "resume all moves failed jobs out of Completed"
assertUi (not (resumeAllBtn().IsEnabled)) "Resume all disables with nothing paused or failed"
click (byLabel "downloads.openLibrary")
assertUi ((provider.GetRequiredService<IShell>() :?> RecordingShell).Opened = settings.Current.LibraryDirectory) "completed row opens the configured library directory"
let waitConfirmDialog () =
    let mutable tries = 0
    while Dialogs.activeConfirmDialog.IsNone && tries < 30 do
        pump (); tries <- tries + 1
    match Dialogs.activeConfirmDialog with
    | Some dlg -> dlg
    | None -> failwith "Expected in-app confirmation dialog to open"
let clickConfirmDialogButton (dlg: Window) (btnName: string) =
    let btn =
        dlg.GetLogicalDescendants()
        |> Seq.choose (function :? Button as b when b.Name = btnName -> Some b | _ -> None)
        |> Seq.head
    btn.RaiseEvent(RoutedEventArgs(Button.ClickEvent))
    let mutable tries = 0
    while Dialogs.activeConfirmDialog.IsSome && tries < 30 do
        pump (); tries <- tries + 1

click (byLabel "downloads.redownload")
let redownloadDlgCancel = waitConfirmDialog ()
assertUi (redownloadDlgCancel.Title = Localization.t "downloads.redownload") "corrupt redownload opens in-app confirmation dialog"
clickConfirmDialogButton redownloadDlgCancel "confirm-cancel"
assertUi ((dbJobs () |> List.find (fun j -> j.Workno = "RJ904")).State = DownloadJobState.CorruptArchive) "cancelling corrupt redownload confirm keeps job CorruptArchive"
click (byLabel "downloads.redownload")
let redownloadDlgAccept = waitConfirmDialog ()
clickConfirmDialogButton redownloadDlgAccept "confirm-yes"
assertUi ((dbJobs () |> List.find (fun j -> j.Workno = "RJ904")).State = DownloadJobState.Queued) "accepting corrupt redownload confirm requeues corrupt job"
click (byLabel "downloads.clearAll")
pump ()
assertUi (headingExists "downloads.completed" 0) "clear completed empties the Completed card"
assertUi (descendants () |> List.filter (function :? TextBlock as tb -> tb.Text = Localization.t "downloads.empty" | _ -> false) |> List.length = 2) "cleared sections show the localized empty state"
assertUi (List.length (dbJobs ()) = 4) "clear completed persists the removal"

// Regression: paging past page 2 (including when catalog grows after initial mount) and
// preserving Library filters, search, sort, page, and disclosure across page transitions
// and Download/Update routing in MainView.
let extraWorks =
    [ for i in 26..65 ->
        WorkItem(Workno = "RJ" + i.ToString("D3"), WorkName = "WORK-" + i.ToString("D3"),
                 RegistDate = DateTime(2026,1,1).AddDays(float i).ToString("yyyy-MM-dd"),
                 TagsJson = (if i % 2 = 0 then "[\"school\"]" else "[\"school uniform\"]"),
                 IsDownloaded = true, LocalUpdateDate = "2025-01-01", UpdateDate = if i % 2 = 0 then "2026-01-01" else "2024-01-01") ]
let fullCatalog = works @ extraWorks
let rowsIn (catalog: WorkItem list) =
    descendants () |> List.choose (function
        | :? CheckBox as cb when cb.Content = null ->
            let mutable parent = cb.GetLogicalParent()
            let mutable title = ""
            while parent <> null && title = "" do
                match parent with
                | :? Border as border ->
                    let text = textOf border
                    if text.Contains "WORK-" then title <- catalog |> List.find (fun w -> text.Contains w.WorkName) |> fun w -> w.Workno
                | _ -> ()
                parent <- parent.GetLogicalParent()
            if title = "" then None else Some(title, cb)
        | _ -> None)
let hasPageLabel p totalPages =
    let expected = Fmt.fmt2 (Localization.t "library.pageOf") p totalPages
    descendants () |> List.exists (function :? TextBlock as tb -> tb.Text = expected | _ -> false)

settings.Update(fun s -> s.ViewMode <- LibraryViewMode.List; s.LibraryPageSize <- 20)
window.Width <- 1600.
window.Height <- 1000.
window.Content <- Views.MainView.view ()
pump ()
// Grow catalog AFTER initial mount and trigger an in-place re-render (same pager Button instances)
// to prove pager does not freeze initial pageCount or pageIdx.
db.UpsertWorks extraWorks
library.Reload()
click (byLabel "library.mode.list")
assertUi (hasPageLabel 1 4) "multi-page catalog starts on page 1/4"
let p1Ids = rowsIn fullCatalog |> List.map fst |> Set.ofList
click (byLabel "library.next")
assertUi (hasPageLabel 2 4) "next advances from page 1 to page 2/4"
let p2Ids = rowsIn fullCatalog |> List.map fst |> Set.ofList
click (byLabel "library.next")
assertUi (hasPageLabel 3 4) "next advances from page 2 to page 3/4"
let p3Ids = rowsIn fullCatalog |> List.map fst |> Set.ofList
click (byLabel "library.next")
assertUi (hasPageLabel 4 4) "next advances from page 3 to page 4/4"
let p4Ids = rowsIn fullCatalog |> List.map fst |> Set.ofList
assertUi (p1Ids.Count = 20 && p2Ids.Count = 20 && p3Ids.Count = 20 && p4Ids.Count = 5) "all four pages show expected work counts"
assertUi ((Set.unionMany [ p1Ids; p2Ids; p3Ids; p4Ids ]).Count = 65) "pages 1 through 4 show pairwise disjoint works"
click (byLabel "library.prev")
assertUi (hasPageLabel 3 4 && (rowsIn fullCatalog |> List.map fst |> Set.ofList) = p3Ids) "prev returns from page 4 to page 3/4"
click (byLabel "library.prev")
assertUi (hasPageLabel 2 4 && (rowsIn fullCatalog |> List.map fst |> Set.ofList) = p2Ids) "prev returns from page 3 to page 2/4"
click (byLabel "library.prev")
assertUi (hasPageLabel 1 4 && (rowsIn fullCatalog |> List.map fst |> Set.ofList) = p1Ids) "prev returns from page 2 to page 1/4"

// Apply filters, sort, and page 2 inside MainView, then verify persistence across navigation and Download/Update routing.
ensureFiltersOpen ()
userToggle (updatesBox ())
click (buttons () |> List.find (fun b -> string b.Content = Localization.t "library.col.title"))
click (byLabel "library.next")
assertUi (hasPageLabel 2 2) "filtered updates catalog reaches page 2/2"
let filteredPage2Ids = rowsIn fullCatalog |> List.map fst
assertUi (filteredPage2Ids.Length = 12 && filteredPage2Ids |> List.forall (fun id -> (fullCatalog |> List.find (fun w -> w.Workno = id)).HasUpdate)) "filtered page 2 shows remaining 12 outdated works"
let expectedBadge = (Localization.t "library.filters.count").Replace("{0}", "1")
assertUi (string (byLabel "library.filters").Content = expectedBadge) "filter badge reflects updates filter before navigation"

let assertFilteredStatePreserved context =
    assertUi (string (byLabel "library.filters").Content = expectedBadge) (context + " preserves active filter count")
    assertUi (filtersOpen ()) (context + " preserves open filter disclosure")
    assertUi ((updatesBox ()).IsChecked = Nullable true) (context + " preserves updates filter checkbox")
    assertUi (hasPageLabel 2 2) (context + " preserves current page 2/2")
    assertUi ((rowsIn fullCatalog |> List.map fst) = filteredPage2Ids) (context + " preserves filtered and sorted page rows")

click (byLabel "nav.settings")
click (byLabel "nav.library")
assertFilteredStatePreserved "Settings -> Library"

click (byLabel "nav.downloads")
click (byLabel "nav.library")
assertFilteredStatePreserved "Downloads -> Library"

let firstFilteredCard = descendants () |> List.pick (function :? Border as b when b.Classes.Contains("work") -> Some b | _ -> None)
assertUi (firstFilteredCard.Focus(NavigationMethod.Tab)) "filtered row focuses to open detail"
window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r")
window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r")
pump ()
click (byLabel "common.back")
assertFilteredStatePreserved "Detail -> Library"

// Trigger per-row Update action (routes to Downloads) and return to Library.
click (buttons () |> List.find (fun b -> string b.Content = Localization.t "library.action.update" && not (b.Classes.Contains "table-heading")))
assertUi (headingExists "downloads.active" 0) "row update routes to Downloads page"
click (byLabel "nav.library")
assertFilteredStatePreserved "Row Update -> Downloads -> Library"

// Apply search + tag filter + batch Download (routes to Downloads) and return to Library.
let navSearchBox () = descendants () |> List.pick (function :? TextBox as tb when string tb.PlaceholderText = Localization.t "library.search" -> Some tb | _ -> None)
(navSearchBox ()).Text <- "WORK-04"; pump ()
click (buttons () |> List.find (fun b -> (string b.Content).EndsWith(Localization.t "library.tagFilter")))
userToggle (tagBox "school")
let searchTagIds = rowsIn fullCatalog |> List.map fst
assertUi (searchTagIds.Length = 11 && List.contains "RJ042" searchTagIds && not (List.contains "RJ002" searchTagIds)) "search + updates + school tag narrows to 11 matching works"
let firstSearchRowId, firstSearchRowBox = rowsIn fullCatalog |> List.head
userToggle firstSearchRowBox
click (buttons () |> List.find (fun b ->
    string b.Content = Localization.t "library.action.download"
    && not (b.Classes.Contains "nav")
    && not (b.Classes.Contains "table-heading")))
assertUi (headingExists "downloads.active" 0 && dbJobs () |> List.exists (fun j -> j.Workno = firstSearchRowId)) "batch download enqueues work and routes to Downloads page"
click (byLabel "nav.library")
assertUi ((navSearchBox ()).Text = "WORK-04") "batch Download -> Library preserves search text"
assertUi (string (byLabel "library.filters").Content = (Localization.t "library.filters.count").Replace("{0}", "2")) "batch Download -> Library preserves updates + tag filter count"
assertUi ((rowsIn fullCatalog |> List.map fst) = searchTagIds) "batch Download -> Library preserves filtered rows"
assertUi ((rowsIn fullCatalog |> List.find (fun (id, _) -> id = firstSearchRowId) |> snd).IsChecked = Nullable true) "batch Download -> Library preserves selection"

// Regression: Update all button queues all updatable works matching current filters across pages,
// updates its live count, disables at 0, and preserves Library state when returning from Downloads.
let updateAllBtn () =
    let format = Localization.t "library.action.updateAll"
    let prefix = format.Substring(0, format.IndexOf("{0}", StringComparison.Ordinal))
    buttons () |> List.find (fun b -> (string b.Content).StartsWith(prefix, StringComparison.Ordinal))
assertUi (string (updateAllBtn ()).Content = Fmt.fmt1 (Localization.t "library.action.updateAll") 11 && (updateAllBtn ()).IsEnabled) "Update all reflects live filtered updatable count (11)"
click (updateAllBtn ())
assertUi (headingExists "downloads.active" 0) "Update all routes to Downloads page"
let queuedFiltered = dbJobs () |> List.filter (fun j -> List.contains j.Workno searchTagIds)
let queuedFilteredUpdates = queuedFiltered |> List.filter (fun j -> j.IsUpdate)
assertUi (queuedFiltered.Length = 11 && queuedFilteredUpdates.Length = 10) "Update all enqueues remaining 10 filtered updatable works with IsUpdate without duplicating queued work"
click (byLabel "nav.library")
assertUi ((navSearchBox ()).Text = "WORK-04" && (rowsIn fullCatalog |> List.map fst) = searchTagIds) "Update all -> Library preserves search and filtered rows"

// Clear search/filters so all 32 updatable works across 2+ pages are available; verify Update all queues all 32.
(navSearchBox ()).Text <- ""; pump ()
click (buttons () |> List.find (fun b -> string b.Content = Localization.t "library.filters.reset"))
assertUi (string (updateAllBtn ()).Content = Fmt.fmt1 (Localization.t "library.action.updateAll") 32 && (updateAllBtn ()).IsEnabled) "Update all shows all 32 updatable works across all pages"
click (updateAllBtn ())
let allQueuedOutdated = dbJobs () |> List.filter (fun j -> fullCatalog |> List.exists (fun w -> w.Workno = j.Workno && w.HasUpdate))
assertUi (allQueuedOutdated.Length = 32 && (allQueuedOutdated |> List.filter (fun j -> j.IsUpdate) |> List.length) = 31) "Update all enqueues all 32 outdated works across pages without duplicates"
click (byLabel "nav.library")
// When filtered to 0 updatable works, Update all disables with count 0.
(navSearchBox ()).Text <- "WORK-001"; pump ()
assertUi (string (updateAllBtn ()).Content = Fmt.fmt1 (Localization.t "library.action.updateAll") 0 && not (updateAllBtn ()).IsEnabled) "Update all disables when 0 updatable works match"

// Retire the queue fixture before signing in. Its seeded jobs would otherwise
// resume during the auth check and write to the catalog fixture's SQLite connection.
window.Content <- null
pump ()
dlQueue.DisposeAsync().AsTask().GetAwaiter().GetResult()
db.SaveDownloadJobs [||]
Services.shared <- Some { Services.get () with Downloads = provider.GetRequiredService<DownloadQueueService>() }
window.Content <- Views.MainView.view ()
pump ()

// E2E UI: M6 session-expiry banner appears on invalidation and clears on re-login.
let auth = provider.GetRequiredService<AuthSession>()
auth.ApplyLoginAsync("ui-sid-1", "ui-user").GetAwaiter().GetResult()
pump ()
assertUi (not (textExists (fun s -> s = Localization.t "auth.sessionExpired"))) "signed-in MainView hides session-expired banner"
auth.InvalidateLocalSessionAsync().GetAwaiter().GetResult()
pump ()
assertUi (textExists (fun s -> s = Localization.t "auth.sessionExpired")
          && textExists (fun s -> s = Localization.t "auth.queuePaused")
          && (buttons () |> List.exists (fun b -> string b.Content = Localization.t "auth.relogin")))
    "M6 session expiry reveals localized banner and re-login action in MainView"
auth.ApplyLoginAsync("ui-sid-2", "ui-user").GetAwaiter().GetResult()
pump ()
assertUi (not (textExists (fun s -> s = Localization.t "auth.sessionExpired"))) "re-login clears MainView session-expired banner"

// E2E UI: SettingsView — collapsed masked SID disclosure, proxy mode gating, live locale & log level persistence.
click (byLabel "nav.settings")
let sidBoxes () = descendants () |> List.choose (function :? TextBox as tb when tb.PasswordChar = '*' -> Some tb | _ -> None)
assertUi ((sidBoxes ()).IsEmpty) "SettingsView keeps manual SID fallback collapsed by default"
click (buttons () |> List.find (fun b -> (string b.Content).EndsWith(Localization.t "auth.sidFallback")))
assertUi ((sidBoxes ()).Length = 1 && (buttons () |> List.exists (fun b -> string b.Content = Localization.t "auth.sidLogin")))
    "SettingsView expands masked manual SID input on disclosure click"
let proxyUrlBox () = descendants () |> List.pick (function :? TextBox as tb when string tb.PlaceholderText = "http://host:port" -> Some tb | _ -> None)
assertUi (not (proxyUrlBox ()).IsEnabled) "SettingsView disables custom proxy URL when proxy mode is off"
let comboContaining itemText =
    descendants () |> List.pick (function
        | :? ComboBox as cb when cb.ItemsSource <> null && (cb.ItemsSource |> Seq.cast<obj> |> Seq.exists (fun x -> string x = itemText)) -> Some cb
        | _ -> None)
let proxyCombo = comboContaining (Localization.t "settings.proxy.custom")
proxyCombo.SelectedItem <- Localization.t "settings.proxy.custom"; pump ()
assertUi ((proxyUrlBox ()).IsEnabled && settings.Current.ProxyMode = "custom")
    "SettingsView custom proxy mode enables URL input and persists immediately"
let logCombo = comboContaining (Localization.t "settings.logLevel.debug")
logCombo.SelectedItem <- Localization.t "settings.logLevel.debug"; pump ()
assertUi (settings.Current.LogLevel = "Debug") "SettingsView log level change persists immediately"
let langCombo = comboContaining (Localization.t "settings.language.zh-TW")
langCombo.SelectedItem <- Localization.t "settings.language.zh-TW"; pump ()
assertUi (settings.Current.UiLocale = "zh-TW" && settings.Current.ApiLocale = "zh_TW" && Localization.t "nav.settings" = "設定")
    "SettingsView language switch updates UiLocale, ApiLocale, and live i18n bundle"
let langComboBack = comboContaining (Localization.t "settings.language.ja")
langComboBack.SelectedItem <- Localization.t "settings.language.ja"; pump ()
assertUi (settings.Current.UiLocale = "ja" && settings.Current.ApiLocale = "ja_JP")
    "SettingsView switches back to ja locale cleanly"

// E2E UI (R1): SettingsView folder picker wiring, invalid input retention, inline validation, and independent per-field debounce.
let pickedLibDir = Path.Combine(root, "picked-library")
let pickedLogDir = Path.Combine(root, "picked-logs")
Directory.CreateDirectory pickedLibDir |> ignore
Directory.CreateDirectory pickedLogDir |> ignore
let byName name =
    descendants () |> List.pick (function :? Control as c when c.Name = name -> Some c | _ -> None)
let textBoxByName name = byName name :?> TextBox
let buttonByName name = byName name :?> Button

Dialogs.pickFolderOverride <- Some (fun _ _ -> Task.FromResult(Some pickedLibDir))
click (buttonByName "browse-library")
pump ()
assertUi ((textBoxByName "settings-library-folder").Text = pickedLibDir && settings.Current.LibraryDirectory = pickedLibDir)
    "SettingsView library folder picker updates input and persists immediately"

let cacheBeforeCancel = settings.Current.CacheDirectory
Dialogs.pickFolderOverride <- Some (fun _ _ -> Task.FromResult(None))
click (buttonByName "browse-cache")
pump ()
assertUi (settings.Current.CacheDirectory = cacheBeforeCancel)
    "SettingsView folder picker cancellation preserves existing cache directory"

Dialogs.pickFolderOverride <- Some (fun _ _ -> Task.FromResult(Some pickedLogDir))
click (buttonByName "browse-log")
pump ()
assertUi ((textBoxByName "settings-log-folder").Text = pickedLogDir && settings.Current.LogDirectory = pickedLogDir)
    "SettingsView log folder picker updates input and persists immediately"
Dialogs.pickFolderOverride <- None

let prevMaxDl = settings.Current.MaxConcurrentDownloads
let prevMaxEx = settings.Current.MaxConcurrentExtracts
let prevRate = settings.Current.RateLimitMBps
let prevProxyUrl = settings.Current.ProxyUrl

(textBoxByName "settings-max-downloads").Text <- "0"; pump ()
(textBoxByName "settings-max-extracts").Text <- "99"; pump ()
(textBoxByName "settings-rate-limit").Text <- "-5"; pump ()
(textBoxByName "settings-proxy-url").Text <- "not-a-url"; pump ()
assertUi ((textBoxByName "settings-max-downloads").Text = "0" && textExists (fun s -> s = Localization.t "settings.validation.maxDownloads"))
    "SettingsView retains invalid max downloads input and displays localized error"
assertUi ((textBoxByName "settings-max-extracts").Text = "99" && textExists (fun s -> s = Localization.t "settings.validation.maxExtracts"))
    "SettingsView retains invalid max extracts input and displays localized error"
assertUi ((textBoxByName "settings-rate-limit").Text = "-5" && textExists (fun s -> s = Localization.t "settings.validation.rateLimit"))
    "SettingsView retains invalid rate limit input and displays localized error"
assertUi ((textBoxByName "settings-proxy-url").Text = "not-a-url" && textExists (fun s -> s = Localization.t "settings.validation.proxyUrl"))
    "SettingsView retains invalid custom proxy URL and displays localized error"
Thread.Sleep 480
pump ()
assertUi (settings.Current.MaxConcurrentDownloads = prevMaxDl
          && settings.Current.MaxConcurrentExtracts = prevMaxEx
          && Math.Abs(settings.Current.RateLimitMBps - prevRate) < 0.0001
          && settings.Current.ProxyUrl = prevProxyUrl)
    "SettingsView does not silently clamp or persist invalid settings"

// Per-field debounce: editing all four fields within the debounce window persists every field without cancelling earlier ones.
(textBoxByName "settings-max-downloads").Text <- "4"; pump ()
(textBoxByName "settings-max-extracts").Text <- "2"; pump ()
(textBoxByName "settings-rate-limit").Text <- "12.5"; pump ()
(textBoxByName "settings-proxy-url").Text <- "http://127.0.0.1:8080"; pump ()
assertUi (not (textExists (fun s -> s = Localization.t "settings.validation.maxDownloads"))
          && not (textExists (fun s -> s = Localization.t "settings.validation.maxExtracts"))
          && not (textExists (fun s -> s = Localization.t "settings.validation.rateLimit"))
          && not (textExists (fun s -> s = Localization.t "settings.validation.proxyUrl")))
    "SettingsView clears inline validation errors once valid values are entered"
Thread.Sleep 520
pump ()
assertUi (settings.Current.MaxConcurrentDownloads = 4
          && settings.Current.MaxConcurrentExtracts = 2
          && Math.Abs(settings.Current.RateLimitMBps - 12.5) < 0.0001
          && settings.Current.ProxyUrl = "http://127.0.0.1:8080")
    "SettingsView per-field debounce persists concurrent edits across independent fields"

// Reset proxy mode to off so subsequent tests stay clean.
let proxyOffCombo = comboContaining (Localization.t "settings.proxy.off")
proxyOffCombo.SelectedItem <- Localization.t "settings.proxy.off"; pump ()

// E2E UI (R1): In-app confirmation dialog for uninstall — Cancel preserves install, Yes deletes it.
let uninstDir = Path.Combine(root, "confirm-uninstall-game")
Directory.CreateDirectory uninstDir |> ignore
File.WriteAllText(Path.Combine(uninstDir, "Game.exe"), "ok")
let uninstWork = WorkItem(Workno = "RJ_UNINST", WorkName = "UNINST-WORK", MakerName = "MakerU", IsDownloaded = true, InstallPath = uninstDir)
db.UpsertWorks [ uninstWork ]
library.Reload()
window.Content <- Views.LibraryView.view ignore ignore
pump ()
let uninstSearch = descendants () |> List.pick (function :? TextBox as tb when string tb.PlaceholderText = Localization.t "library.search" -> Some tb | _ -> None)
uninstSearch.Text <- "UNINST-WORK"; pump ()
let uninstCheck = descendants () |> List.pick (function :? CheckBox as cb when cb.Content = null -> Some cb | _ -> None)
userToggle uninstCheck
click (byLabel "library.action.uninstall")
let uninstDlgCancel = waitConfirmDialog ()
assertUi (uninstDlgCancel.Title = Localization.t "library.action.uninstall") "batch uninstall opens in-app confirmation dialog"
clickConfirmDialogButton uninstDlgCancel "confirm-cancel"
assertUi (db.GetWork("RJ_UNINST").IsDownloaded && Directory.Exists uninstDir) "cancelling uninstall confirm preserves installed work and folder"
click (byLabel "library.action.uninstall")
let uninstDlgAccept = waitConfirmDialog ()
clickConfirmDialogButton uninstDlgAccept "confirm-yes"
let mutable uninstTries = 0
while db.GetWork("RJ_UNINST").IsDownloaded && uninstTries < 30 do
    pump (); uninstTries <- uninstTries + 1
assertUi (not (db.GetWork("RJ_UNINST").IsDownloaded) && not (Directory.Exists uninstDir))
    "accepting uninstall confirm removes installed folder and clears installed state"

// E2E UI: Protocol deep-link (pendingPlayWorkno) routes MainView -> DetailView multi-exe picker -> launches chosen exe.
let multiDir = Path.Combine(root, "multi-exe-game")
Directory.CreateDirectory multiDir |> ignore
let exeAlpha = Path.Combine(multiDir, "Alpha.exe")
let exeBeta = Path.Combine(multiDir, "Beta.exe")
File.WriteAllText(exeAlpha, "alpha")
File.WriteAllText(exeBeta, "beta")
let multiWork = WorkItem(Workno = "RJ_MULTI", WorkName = "MULTI-EXE-WORK", MakerName = "MakerM", IsDownloaded = true, InstallPath = multiDir)
db.UpsertWorks [ multiWork ]
library.Reload()
Services.pendingPlayWorkno <- Some "RJ_MULTI"
window.Content <- Views.MainView.view ()
pump ()
assertUi (Services.pendingPlayWorkno.IsNone) "MainView protocol deep-link consumes pendingPlayWorkno"
let waitMultiPicker () =
    let mutable tries = 0
    while not (textExists (fun s -> s = Localization.t "launcher.multiExe")) && tries < 30 do
        pump (); tries <- tries + 1
waitMultiPicker ()
assertUi (textExists (fun s -> s = Localization.t "launcher.multiExe")) "protocol deep-link with multiple EXEs opens DetailView picker"
let exeCombo = comboContaining exeBeta
exeCombo.SelectedItem <- exeBeta; pump ()
let starter = provider.GetRequiredService<IProcessLocale>() :?> UiStarter
let beforeLaunchCalls = starter.Calls
click (buttons () |> List.find (fun b -> string b.Content = Localization.t "launcher.launch" && not (b.Classes.Contains "primary")))
let mutable launchTries = 0
while starter.Calls = beforeLaunchCalls && launchTries < 30 do
    pump (); launchTries <- launchTries + 1
assertUi (starter.Calls = beforeLaunchCalls + 1 && starter.LastExe = exeBeta && db.GetWork("RJ_MULTI").SelectedExe = exeBeta)
    "multi-exe picker launches chosen executable and persists SelectedExe"
// Clear launch state for clean exit.
(provider.GetRequiredService<IGameProcesses>() :?> UiGames).Running <- true
pump ()
(provider.GetRequiredService<IGameProcesses>() :?> UiGames).Running <- false
pump ()

// E2E UI: Uninstall failure retains installed state and displays localized library.uninstallFailed error (Windows file lock).
if OperatingSystem.IsWindows() then
    let lockedDir = Path.Combine(root, "locked-uninstall-game")
    Directory.CreateDirectory lockedDir |> ignore
    let lockedExe = Path.Combine(lockedDir, "Locked.exe")
    File.WriteAllText(lockedExe, "busy")
    let lockedWork = WorkItem(Workno = "RJ_LOCKED", WorkName = "LOCKED-WORK", MakerName = "MakerL", IsDownloaded = true, InstallPath = lockedDir)
    db.UpsertWorks [ lockedWork ]
    library.Reload()
    window.Content <- Views.LibraryView.view ignore ignore
    pump ()
    let lockSearch = descendants () |> List.pick (function :? TextBox as tb when string tb.PlaceholderText = Localization.t "library.search" -> Some tb | _ -> None)
    lockSearch.Text <- "LOCKED-WORK"; pump ()
    let lockedCheck = descendants () |> List.pick (function :? CheckBox as cb when cb.Content = null -> Some cb | _ -> None)
    userToggle lockedCheck
    use _lock = new FileStream(lockedExe, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
    click (byLabel "library.action.uninstall")
    let lockedDlg = waitConfirmDialog ()
    clickConfirmDialogButton lockedDlg "confirm-yes"
    let mutable errTries = 0
    while not (textExists (fun s -> s = Localization.t "library.uninstallFailed")) && errTries < 30 do
        pump (); errTries <- errTries + 1
    assertUi (textExists (fun s -> s = Localization.t "library.uninstallFailed") && db.GetWork("RJ_LOCKED").IsDownloaded)
        "batch uninstall failure shows localized error and preserves installed state"

// R2: verify Japanese kana collation (hiragana/katakana order differs from ordinal) through the library UI.
let japaneseWorks =
    [ WorkItem(Workno = "RJ_KANA1", WorkName = "アヒル", MakerName = "カラス")
      WorkItem(Workno = "RJ_KANA2", WorkName = "いう", MakerName = "あひる") ]
db.UpsertWorks japaneseWorks
library.Reload()
window.Content <- Views.LibraryView.view ignore ignore
pump ()
let kanaSearch = descendants () |> List.pick (function :? TextBox as tb when string tb.PlaceholderText = Localization.t "library.search" -> Some tb | _ -> None)
kanaSearch.Text <- "rj_kana"; pump ()
let kanaTitles () =
    descendants () |> List.choose (function :? TextBlock as tb when tb.Text = "アヒル" || tb.Text = "いう" -> Some tb.Text | _ -> None)
let kanaMakers () =
    descendants () |> List.choose (function :? TextBlock as tb when tb.Text = "あひる" || tb.Text = "カラス" -> Some tb.Text | _ -> None)
let titleHeader () = buttons () |> List.find (fun b -> (string b.Content).StartsWith(Localization.t "library.col.title", StringComparison.Ordinal))
let makerHeader () = buttons () |> List.find (fun b -> (string b.Content).StartsWith(Localization.t "library.col.maker", StringComparison.Ordinal))
click (titleHeader ())
assertUi (kanaTitles () = [ "アヒル"; "いう" ]) "Japanese title collation orders katakana ア before hiragana い ascending"
click (titleHeader ())
assertUi (kanaTitles () = [ "いう"; "アヒル" ]) "Japanese title collation reverses order descending"
click (makerHeader ())
assertUi (kanaMakers () = [ "あひる"; "カラス" ]) "Japanese maker collation orders あひる before カラス ascending"
click (makerHeader ())
assertUi (kanaMakers () = [ "カラス"; "あひる" ]) "Japanese maker collation reverses order descending"

// R3 launch profiles exercise both platform views in a single-target headless run.
let profileWork = WorkItem(Workno = "RJ_PROFILE_UI", WorkName = "R3 profile", InstallPath = gameDir,
                           SelectedExe = gameExe, IsDownloaded = true, UseJapanLocale = true)
let switchedWork = WorkItem(Workno = "RJ_PROFILE_OTHER", WorkName = "R3 other", LaunchArgs = "--other")
let discoveredRunner = Path.Combine(root, "GE-Proton-test", "proton")
let customRunner = Path.Combine(root, "custom-proton")
let lePath = Path.Combine(root, "LEProc.exe")
File.WriteAllText(lePath, "")
// The work upsert intentionally uses profile defaults.
db.UpsertWorks [ profileWork; switchedWork ]
db.SetLaunchArgs(switchedWork.Workno, "--other")
library.Reload()
let showDetail workno onBack =
    window.Content <- Views.DetailView.view workno onBack
    pump ()
let showSettings () =
    window.Content <- Views.SettingsView.view ()
    pump ()
let loadedProfile () = db.GetWork profileWork.Workno
let editBox name value = (textBoxByName name).Text <- value
let settleProfile condition label =
    let mutable attempts = 0
    while not (condition ()) && attempts < 20 do
        attempts <- attempts + 1
        pump ()
    assertUi (condition ()) label

try
    Views.DetailView.PlatformOverride <- Some (false, false)
    showDetail profileWork.Workno ignore
    let args = "--flag \"two words\" \"\""
    let env = "A=first\nB= second;# "
    let before = starter.Calls
    editBox "detail-launch-args" args
    editBox "detail-launch-env" env
    Dispatcher.UIThread.RunJobs()
    click (byLabel "detail.play")
    settleProfile (fun () -> starter.Calls = before + 1) "R3 immediate Play flushes both launch profile drafts"
    assertUi (starter.LastOptions.Args |> Seq.toList = [ "--flag"; "two words"; "" ]) "R3 launch receives freshly saved argument tokens"
    assertUi (starter.LastOptions.EnvOverrides |> Seq.exists (fun pair -> pair.Key = "B" && pair.Value = " second;# "))
        "R3 launch receives freshly saved environment values"
    let games = provider.GetRequiredService<IGameProcesses>() :?> UiGames
    games.Running <- true
    settleProfile (fun () -> launcher.GetLaunchState profileWork.Workno = GameLaunchState.Running) "R3 profile launch observes game start"
    games.Running <- false
    settleProfile (fun () -> launcher.GetLaunchState profileWork.Workno = GameLaunchState.Idle) "R3 profile launch observes game exit"

    let mutable backed = false
    showDetail profileWork.Workno (fun () -> backed <- true; window.Content <- null)
    assertUi ((textBoxByName "detail-launch-args").Text = args && (textBoxByName "detail-launch-env").Text = env)
        "R3 both Play-flushed fields reload"
    editBox "detail-launch-args" "--back"
    editBox "detail-launch-env" "BACK=1"
    Dispatcher.UIThread.RunJobs()
    click (byLabel "common.back")
    settleProfile (fun () -> backed && (loadedProfile ()).LaunchArgs = "--back" && (loadedProfile ()).LaunchEnv = "BACK=1")
        "R3 Back flushes both fields before navigating"

    showDetail profileWork.Workno ignore
    editBox "detail-launch-args" "\"unclosed"
    editBox "detail-launch-env" "A=x\nINVALID"
    Dispatcher.UIThread.RunJobs()
    click (byLabel "detail.play")
    assertUi (starter.Calls = before + 1 && launcher.GetLaunchState profileWork.Workno = GameLaunchState.Idle &&
              (textBoxByName "detail-launch-args").Text = "\"unclosed" &&
              (textBoxByName "detail-launch-env").Text = "A=x\nINVALID")
        "R3 invalid arguments and environment block Play and retain both drafts"
    assertUi (textExists ((=) (Localization.t "launcher.argsUnmatchedQuote")) &&
              textExists ((=) (Localization.tf "launcher.envInvalidLine" [| box 2 |])))
        "R3 Details show localized argument and line-number errors"
    editBox "detail-launch-args" "--stale"
    Dispatcher.UIThread.RunJobs()
    showDetail switchedWork.Workno ignore
    for _ in 1..5 do pump ()
    assertUi ((textBoxByName "detail-launch-args").Text = "--other" &&
              db.GetWork(switchedWork.Workno).LaunchArgs = "--other" && (loadedProfile ()).LaunchArgs = "--back")
        "R3 switching work cancels old debounce and resets draft"

    Views.DetailView.PlatformOverride <- Some (false, true)
    starter.Tools <- [| CompatibilityTool("GE-Proton-test", discoveredRunner, CompatibilityToolKind.Proton) |]
    showDetail profileWork.Workno ignore
    let selectRunner () = byName "detail-proton-select" :?> ComboBox
    settleProfile (fun () -> (selectRunner ()).ItemCount = 3) "R3 Linux runner discovery populates the picker"
    assertUi ((selectRunner ()).SelectedIndex = 0 && isNull (loadedProfile ()).ProtonPath) "R3 Linux defaults to global or auto"
    (selectRunner ()).SelectedIndex <- 1
    settleProfile (fun () -> (loadedProfile ()).ProtonPath = discoveredRunner) "R3 selecting discovered runner persists its executable"
    (selectRunner ()).SelectedIndex <- 2
    pump ()
    editBox "detail-proton-custom" customRunner
    settleProfile (fun () -> (loadedProfile ()).ProtonPath = customRunner) "R3 custom runner persists after debounce"
    Views.DetailView.FilePickerOverride <- Some (fun _ _ -> Task.FromResult(None))
    click (buttonByName "detail-proton-browse-file")
    assertUi ((textBoxByName "detail-proton-custom").Text = customRunner && (loadedProfile ()).ProtonPath = customRunner)
        "R3 custom runner file picker cancel preserves the draft"
    let pickedRunner = customRunner + "-picked"
    Views.DetailView.FolderPickerOverride <- Some (fun _ _ -> Task.FromResult(Some pickedRunner))
    click (buttonByName "detail-proton-browse-folder")
    settleProfile (fun () -> (loadedProfile ()).ProtonPath = pickedRunner) "R3 custom runner folder picker persists accepted path"
    showDetail switchedWork.Workno ignore
    showDetail profileWork.Workno ignore
    settleProfile (fun () -> (selectRunner ()).SelectedIndex = 2) "R3 unknown saved runner reopens in Custom"
    assertUi ((textBoxByName "detail-proton-custom").Text = pickedRunner) "R3 custom picker path survives reopening the work"
    (selectRunner ()).SelectedIndex <- 0
    settleProfile (fun () -> isNull (loadedProfile ()).ProtonPath) "R3 selecting global clears only the runner override"

    settings.Update(fun s -> s.LocaleEmulatorPath <- null)
    Views.DetailView.PlatformOverride <- Some (true, false)
    showDetail switchedWork.Workno ignore
    showDetail profileWork.Workno ignore
    assertUi ((byName "detail-le-hint" :?> TextBlock).Text = Localization.t "detail.localeEmulatorHint")
        "R3 Windows work with no LEProc setting shows the localized hint"
    userToggle (byName "detail-use-le" :?> CheckBox)
    settleProfile (fun () -> (loadedProfile ()).UseLocaleEmulator && (loadedProfile ()).UseJapanLocale)
        "R3 per-game Locale Emulator persists independently of Japan locale"
    showDetail switchedWork.Workno ignore
    showDetail profileWork.Workno ignore
    assertUi ((byName "detail-use-le" :?> CheckBox).IsChecked = Nullable true) "R3 per-game Locale Emulator survives reopening the work"

    Views.SettingsView.PlatformOverride <- Some (true, false)

    for destination in [ "nav.library"; "nav.downloads"; "nav.settings" ] do
        // Use a non-installed work to open Details without invoking Play.
        Services.pendingPlayWorkno <- Some switchedWork.Workno
        window.Content <- Views.MainView.view ()
        pump ()
        let args = "--sidebar " + destination
        let env = "SIDEBAR=" + destination
        editBox "detail-launch-args" args
        editBox "detail-launch-env" env
        Dispatcher.UIThread.RunJobs()
        click (byLabel destination)
        settleProfile (fun () ->
            let saved = db.GetWork switchedWork.Workno
            saved.LaunchArgs = args && saved.LaunchEnv = env &&
            not (buttons () |> List.exists (fun b -> string b.Content = Localization.t "common.back")))
            ("R3 sidebar flushes both drafts and leaves Detail via " + destination)

    Services.pendingPlayWorkno <- Some switchedWork.Workno
    window.Content <- Views.MainView.view ()
    pump ()
    editBox "detail-launch-args" "\"unclosed"
    editBox "detail-launch-env" "VALID=1"
    Dispatcher.UIThread.RunJobs()
    click (byLabel "nav.settings")
    settleProfile (fun () ->
        let saved = db.GetWork switchedWork.Workno
        saved.LaunchArgs = "--sidebar nav.settings" && saved.LaunchEnv = "VALID=1" &&
        (buttons () |> List.exists (fun b -> b.Name = "browse-le")))
        "R3 sidebar saves the valid field and leaves the invalid draft unpersisted"

    let sidebarClick key = (byLabel key).RaiseEvent(RoutedEventArgs(Button.ClickEvent))
    let persistedLe () = SettingsService(db, paths).Current.LocaleEmulatorPath

    settings.FlushAsync().GetAwaiter().GetResult()
    use failureConnection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + Path.Combine(root, "library.db"))
    failureConnection.Open()
    use failureCommand = failureConnection.CreateCommand()
    let previousLogDir = SettingsService(db, paths).Current.LogDirectory
    let failedLogDir = Directory.CreateDirectory(Path.Combine(root, "failed-logs")).FullName
    failureCommand.CommandText <-
        "CREATE TRIGGER reject_app_settings BEFORE UPDATE ON settings WHEN NEW.key = 'app' BEGIN SELECT RAISE(ABORT, 'forced settings write failure'); END;"
    failureCommand.ExecuteNonQuery() |> ignore
    try
        Views.SettingsView.FolderPickerOverride <- Some (fun _ _ -> Task.FromResult(Some failedLogDir))
        click (buttonByName "browse-log")
        settleProfile (fun () ->
            settings.FlushAsync().IsFaulted &&
            textExists (fun message -> message.Contains("forced settings write failure")) &&
            SettingsService(db, paths).Current.LogDirectory = previousLogDir)
            "R3 Settings reports a SQLite log-folder save failure and leaves the stored path intact"
    finally
        failureCommand.CommandText <- "DROP TRIGGER reject_app_settings"
        failureCommand.ExecuteNonQuery() |> ignore
        Views.SettingsView.FolderPickerOverride <- None
    let recoveredLogDir = Directory.CreateDirectory(Path.Combine(root, "recovered-logs")).FullName
    try
        Views.SettingsView.FolderPickerOverride <- Some (fun _ _ -> Task.FromResult(Some recoveredLogDir))
        click (buttonByName "browse-log")
        settleProfile (fun () ->
            settings.FlushAsync().IsCompletedSuccessfully &&
            textExists ((=) (Localization.t "settings.applied")) &&
            SettingsService(db, paths).Current.LogDirectory = recoveredLogDir)
            "R3 Settings reports success and persists a later save after the SQLite failure"
    finally
        Views.SettingsView.FolderPickerOverride <- None

    let lockReady = TaskCompletionSource()
    use releaseWriter = new ManualResetEventSlim(false)
    let writer = Task.Run(fun () ->
        use connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + Path.Combine(root, "library.db"))
        connection.Open()
        use command = connection.CreateCommand()
        command.CommandText <- "BEGIN IMMEDIATE"
        command.ExecuteNonQuery() |> ignore
        lockReady.SetResult()
        // Release even if the dispatcher regresses and waits for this lock.
        let released = releaseWriter.Wait(TimeSpan.FromSeconds 8.)
        command.CommandText <- "ROLLBACK"
        command.ExecuteNonQuery() |> ignore
        released)
    try
        lockReady.Task.WaitAsync(TimeSpan.FromSeconds 3.).GetAwaiter().GetResult()
        Views.SettingsView.FilePickerOverride <- Some (fun _ _ -> Task.FromResult(Some lePath))
        click (buttonByName "browse-le")
        settleProfile (fun () -> settings.Current.LocaleEmulatorPath = lePath)
            "R3 accepts LEProc while SQLite holds a write lock"
        let leWrite = settings.FlushAsync()
        assertUi (not leWrite.IsCompleted && isNull (persistedLe ()))
            "R3 LEProc persistence is pending behind the SQLite write lock"
        let logCombo = byName "settings-log-level" :?> ComboBox
        let uiChange = TaskCompletionSource()
        let timer = System.Diagnostics.Stopwatch.StartNew()
        Dispatcher.UIThread.Post(fun () -> logCombo.SelectedIndex <- 3)
        Dispatcher.UIThread.Post(fun () -> uiChange.SetResult())
        Dispatcher.UIThread.RunJobs()
        assertUi (uiChange.Task.IsCompletedSuccessfully && timer.Elapsed < TimeSpan.FromSeconds 2. &&
                  settings.Current.LogLevel = "Warning" && not leWrite.IsCompleted)
            "R3 dispatcher applies a log-level change while SQLite still blocks the LEProc write"
    finally
        releaseWriter.Set()
        writer.GetAwaiter().GetResult() |> ignore
    settings.FlushAsync().GetAwaiter().GetResult()
    let storedSettings = SettingsService(db, paths).Current
    assertUi (storedSettings.LocaleEmulatorPath = lePath && storedSettings.LogLevel = "Warning")
        "R3 both settings persist after SQLite releases its write lock"
    settings.Update(fun s -> s.LocaleEmulatorPath <- null)
    click (byLabel "nav.library")
    click (byLabel "nav.settings")

    let workerThread = TaskCompletionSource<int>()
    let onSettingsChange () =
        if settings.Current.LocaleEmulatorPath = lePath then
            workerThread.TrySetResult(Environment.CurrentManagedThreadId) |> ignore
    settings.add_Changed onSettingsChange
    try
        editBox "settings-le-path" lePath
        Dispatcher.UIThread.RunJobs()
        sidebarClick "nav.library"
        settleProfile (fun () ->
            persistedLe () = lePath && workerThread.Task.IsCompleted &&
            (descendants () |> List.exists (function
                | :? TextBox as box -> box.Name = "settings-le-path"
                | _ -> false) |> not))
            "R3 leaving Settings flushes the typed LEProc path to storage"
        assertUi (workerThread.Task.Result <> Environment.CurrentManagedThreadId)
            "R3 LEProc persistence runs off the UI thread"
    finally
        settings.remove_Changed onSettingsChange

    let anotherLe = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "alternate-le")).FullName, "LEProc.exe")
    File.WriteAllText(anotherLe, "")
    let picker = TaskCompletionSource<string option>(TaskCreationOptions.RunContinuationsAsynchronously)
    Views.SettingsView.FilePickerOverride <- Some (fun _ _ -> picker.Task)
    click (byLabel "nav.settings")
    // Complete the picker only after the view has been disposed.
    (buttonByName "browse-le").RaiseEvent(RoutedEventArgs(Button.ClickEvent))
    click (byLabel "nav.library")
    click (byLabel "nav.settings")
    assertUi ((textBoxByName "settings-le-path").Text = lePath)
        "R3 reopened Settings displays the previously saved path before picker completion"
    picker.SetResult(Some anotherLe)
    settleProfile (fun () -> persistedLe () = anotherLe && (textBoxByName "settings-le-path").Text = anotherLe)
        "R3 a late picker updates both reopened Settings and the persisted path"

    let pickerA = TaskCompletionSource<string option>(TaskCreationOptions.RunContinuationsAsynchronously)
    let pickerB = TaskCompletionSource<string option>(TaskCreationOptions.RunContinuationsAsynchronously)
    Views.SettingsView.FilePickerOverride <- Some (fun _ _ -> pickerA.Task)
    click (buttonByName "browse-le")
    click (byLabel "nav.library")
    click (byLabel "nav.settings")
    Views.SettingsView.FilePickerOverride <- Some (fun _ _ -> pickerB.Task)
    click (buttonByName "browse-le")
    pickerA.SetResult(Some lePath)
    pump ()
    assertUi (persistedLe () = anotherLe && (textBoxByName "settings-le-path").Text = anotherLe)
        "R3 opening a second picker immediately supersedes the first picker"
    let latestLe = Directory.CreateDirectory(Path.Combine(root, "latest-le")).FullName |> fun dir -> Path.Combine(dir, "LEProc.exe")
    File.WriteAllText(latestLe, "")
    pickerB.SetResult(Some latestLe)
    settleProfile (fun () -> persistedLe () = latestLe && (textBoxByName "settings-le-path").Text = latestLe)
        "R3 the second picker shows and persists its path when the first picker completes earlier"

    let stalePicker = TaskCompletionSource<string option>(TaskCreationOptions.RunContinuationsAsynchronously)
    Views.SettingsView.FilePickerOverride <- Some (fun _ _ -> stalePicker.Task)
    click (buttonByName "browse-le")
    click (byLabel "nav.library")
    click (byLabel "nav.settings")
    editBox "settings-le-path" lePath
    settleProfile (fun () -> persistedLe () = lePath) "R3 Settings persists valid LEProc path"
    stalePicker.SetResult(Some anotherLe)
    for _ in 1..5 do pump ()
    assertUi (persistedLe () = lePath && (textBoxByName "settings-le-path").Text = lePath)
        "R3 a delayed picker cannot overwrite a newer visible or persisted Settings edit"
    editBox "settings-le-path" "relative/LEProc.exe"
    settleProfile (fun () -> textExists ((=) (Localization.t "launcher.localeEmulatorInvalid")))
        "R3 Settings displays localized invalid LEProc path error"
    assertUi ((textBoxByName "settings-le-path").Text = "relative/LEProc.exe" && settings.Current.LocaleEmulatorPath = lePath)
        "R3 Settings retains invalid draft and last valid LEProc path"
    Views.SettingsView.FilePickerOverride <- Some (fun _ _ -> Task.FromResult(None))
    click (buttonByName "browse-le")
    assertUi ((textBoxByName "settings-le-path").Text = "relative/LEProc.exe") "R3 Settings file picker cancel leaves draft untouched"
    Views.SettingsView.FilePickerOverride <- Some (fun _ _ -> Task.FromResult(Some lePath))
    click (buttonByName "browse-le")
    settleProfile (fun () -> (textBoxByName "settings-le-path").Text = lePath &&
                             not (textExists ((=) (Localization.t "launcher.localeEmulatorInvalid"))))
        "R3 Settings file picker accepts and validates LEProc"
    showDetail profileWork.Workno ignore
    showSettings ()
    assertUi ((textBoxByName "settings-le-path").Text = lePath &&
              SettingsService(db, paths).Current.LocaleEmulatorPath = lePath) "R3 Settings reloads persisted LEProc path"
    editBox "settings-le-path" ""
    settleProfile (fun () -> isNull settings.Current.LocaleEmulatorPath && isNull (SettingsService(db, paths).Current.LocaleEmulatorPath))
        "R3 empty Settings field clears persisted LEProc path"
finally
    Views.DetailView.PlatformOverride <- None
    Views.DetailView.FilePickerOverride <- None
    Views.DetailView.FolderPickerOverride <- None
    Views.SettingsView.PlatformOverride <- None
    Views.SettingsView.FilePickerOverride <- None
    Views.SettingsView.FolderPickerOverride <- None
    starter.Tools <- [||]

let checkSteamShortcutUi () =
    let savedServices = Services.get ()
    let savedWidth = window.Width
    let localeDir = Path.GetFullPath "locales"
    let png = Convert.FromBase64String "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGP4z8AAAAMBAQDJ/pLvAAAAAElFTkSuQmCC"
    let cover = "r4-fixture-cover"
    let installed = WorkItem(Workno = "RJ_R4_INSTALLED", WorkName = "Steam fixture", IsDownloaded = true,
                             MainImageUrl = cover, LocalUpdateDate = "2025-01-01", UpdateDate = "2026-01-01")
    let uninstalled = WorkItem(Workno = "RJ_R4_UNINSTALLED", WorkName = "Uninstalled fixture")
    db.UpsertWorks [ installed; uninstalled ]
    library.Reload()
    ThumbCache.setCachedBytesForTest cover png
    let exe = Path.Combine(root, "client.exe")
    File.WriteAllBytes(exe, [||])
    let environment =
        { new ISteamEnvironment with
            member _.IsSteamRunning() = failwith "Host Steam process detection is forbidden"
            member _.DiscoverUserdataRoots() = failwith "Host Steam discovery is forbidden"
            member _.ResolveClientExecutablePath() = failwith "Host executable discovery is forbidden" }
    let openWork (work: WorkItem) =
        window.Content <- Views.DetailView.view work.Workno ignore
        pump ()
    let steamButton () = buttons () |> List.find (fun b -> b.Name = "detail-add-to-steam")
    let status () =
        descendants () |> List.tryPick (function :? TextBlock as tb when tb.Name = "detail-steam-status" && tb.IsVisible -> Some tb | _ -> None)
    let awaitStatus () =
        let until = Diagnostics.Stopwatch.StartNew()
        while (status ()).IsNone && until.Elapsed < TimeSpan.FromSeconds 5.0 do pump ()
        status () |> Option.defaultWith (fun () -> failwith "Steam result did not appear")
    window.Width <- 960.
    openWork uninstalled
    assertUi (buttons () |> List.forall (fun b -> b.Name <> "detail-add-to-steam"))
        "R4 uninstalled work hides Add to Steam"
    for locale in [ "ja"; "zh-TW" ] do
        Localization.globalI18n.Load(locale, localeDir)
        let userdata = Path.Combine(root, "steam-" + locale, "userdata")
        let config = Path.Combine(userdata, "314", "config")
        Directory.CreateDirectory config |> ignore
        use entered = new ManualResetEventSlim()
        use release = new ManualResetEventSlim()
        let onWorker = ref false
        let service =
            SteamShortcutService(environment, [| userdata |], Func<string>(fun () -> exe),
                Action(fun () ->
                    onWorker.Value <- not (Dispatcher.UIThread.CheckAccess())
                    entered.Set()
                    if not (release.Wait(TimeSpan.FromSeconds 5.0)) then raise (IOException("Steam test gate timed out"))))
        Services.shared <- Some { savedServices with SteamShortcuts = service }
        openWork installed
        let button = steamButton ()
        assertUi (button.IsEnabled && string button.Content = Localization.t "steamShortcut.add")
            ("R4 installed work shows localized Add to Steam " + locale)
        try
            click button
            let until = Diagnostics.Stopwatch.StartNew()
            while not entered.IsSet && (status ()).IsNone && until.Elapsed < TimeSpan.FromSeconds 3.0 do pump ()
            assertUi (entered.IsSet && onWorker.Value && not (steamButton ()).IsEnabled &&
                      string (steamButton ()).Content = Localization.t "steamShortcut.adding")
                ("R4 click runs off UI thread and disables while pending " + locale)
        finally
            release.Set()
        let feedback = awaitStatus ()
        assertUi (feedback.Text = String.Format(Localization.t "steamShortcut.saved", "314") && (steamButton ()).IsEnabled)
            ("R4 success identifies account and prompts Steam restart " + locale)
        let panel = (steamButton ()).GetLogicalParent() :?> WrapPanel
        assertUi (window.Bounds.Width = 960. && panel.Bounds.Right <= 960. &&
                  (panel.Children |> Seq.forall (fun child -> child.Bounds.Width > 0. && child.Bounds.Right <= panel.Bounds.Width + 0.5)) &&
                  feedback.TextWrapping = Avalonia.Media.TextWrapping.Wrap && feedback.Bounds.Right <= 960.)
            ("R4 actions and wrapping status fit at 960px " + locale)
        let vdf = Path.Combine(config, "shortcuts.vdf")
        let bytes = File.ReadAllBytes vdf
        let appId = SteamShortcutsVdf.ComputeShortcutAppId("\"" + exe + "\"", installed.WorkName).ToString(Globalization.CultureInfo.InvariantCulture)
        let grid = Path.Combine(config, "grid")
        assertUi (SteamShortcutsVdf.Parse(bytes).Count = 1 &&
                  ([ appId + "p.png"; appId + ".png"; appId + "_hero.png" ] |> List.forall (fun name ->
                      File.ReadAllBytes(Path.Combine(grid, name)) = png)))
            ("R4 button writes valid VDF and all three cached PNG slots " + locale)
        click (steamButton ())
        let repeatStatus = awaitStatus ()
        assertUi (repeatStatus.Text = String.Format(Localization.t "steamShortcut.savedNoArtwork", "314") &&
                  File.ReadAllBytes(vdf) = bytes && Directory.GetFiles(config, "shortcuts.vdf.bak-*").Length = 0)
            ("R4 repeat click preserves a single entry without backup " + locale)
        let runningService =
            SteamShortcutService(environment, [| userdata |], Func<string>(fun () -> exe),
                                 isSteamRunningOverride = Func<bool>(fun () -> true))
        Services.shared <- Some { savedServices with SteamShortcuts = runningService }
        openWork installed
        click (steamButton ())
        let message = Localization.t "steamShortcut.steamRunning"
        assertUi (message <> "steamShortcut.steamRunning" && (awaitStatus ()).Text = message && (steamButton ()).IsEnabled)
            ("R4 running Steam displays localized error and re-enables Add to Steam " + locale)

    for index in 0 .. 64 do
        let url = if index = 0 then cover else "r4-fixture-cover-" + string index
        ThumbCache.setCachedImageForTest url png
    assertUi ((ThumbCache.tryGetBytes cover).IsNone && (ThumbCache.tryPeek cover).IsSome)
        "R4 first decoded cover stays cached after loading 65 distinct cover URLs"
    let evictionUserdata = Path.Combine(root, "steam-eviction", "userdata")
    let evictionConfig = Path.Combine(evictionUserdata, "314", "config")
    Directory.CreateDirectory evictionConfig |> ignore
    let evictionService = SteamShortcutService(environment, [| evictionUserdata |], Func<string>(fun () -> exe))
    Services.shared <- Some { savedServices with SteamShortcuts = evictionService }
    openWork installed
    click (steamButton ())
    let feedback = awaitStatus ()
    let appId = SteamShortcutsVdf.ComputeShortcutAppId("\"" + exe + "\"", installed.WorkName).ToString(Globalization.CultureInfo.InvariantCulture)
    let evictionGrid = Path.Combine(evictionConfig, "grid")
    assertUi (feedback.Text = String.Format(Localization.t "steamShortcut.saved", "314") &&
              SteamShortcutsVdf.Parse(File.ReadAllBytes(Path.Combine(evictionConfig, "shortcuts.vdf"))).Count = 1 &&
              Directory.GetFiles(evictionGrid).Length = 3 &&
              ([ appId + "p.png"; appId + ".png"; appId + "_hero.png" ] |> List.forall (fun name ->
                  use image = new Avalonia.Media.Imaging.Bitmap(Path.Combine(evictionGrid, name))
                  image.PixelSize = PixelSize(1, 1))))
        "R4 Add to Steam exports all three decodable grid files after raw cover eviction"

    Services.shared <- Some { savedServices with SteamShortcuts = SteamShortcutService(environment, [||]) }
    openWork installed
    click (steamButton ())
    assertUi ((awaitStatus ()).Text = Localization.t "steamShortcut.noAccount")
        "R4 empty isolated override displays localized no-account error"
    Services.shared <- Some savedServices
    window.Width <- savedWidth

checkSteamShortcutUi ()

let steamDecision = LaunchDecision.NeedsChoice([| exeAlpha; exeBeta |], multiDir, false)
for remember in [ false; true ] do
    let mutable picked = None
    window.Content <- Views.MainView.steamPicker steamDecision (fun exe always -> picked <- Some(exe, always)) ignore
    pump ()
    let alwaysUse =
        descendants () |> List.pick (function
            | :? CheckBox as cb when string cb.Content = Localization.t "launcher.alwaysUse" -> Some cb
            | _ -> None)
    let initiallyUnchecked = alwaysUse.IsChecked = Nullable false
    if remember then userToggle alwaysUse
    (comboContaining exeBeta).SelectedItem <- exeBeta
    pump ()
    click (byLabel "launcher.launch")
    assertUi (initiallyUnchecked && picked = Some(exeBeta, remember))
        (if remember then "R4 Steam picker forwards a checked choice" else "R4 Steam picker defaults to an unchecked choice")

let checkPersonalMetadataUi () =
    let stamp = DateTimeOffset(2026, 12, 3, 5, 10, 0, TimeSpan.Zero)
    let fixture =
        [ for suffix in [ "A"; "B"; "C"; "D"; "E"; "F" ] ->
            WorkItem(Workno = "RJ-R5-" + suffix, WorkName = "WORK-R5-" + suffix) ]
    let id suffix = "RJ-R5-" + suffix
    let saved suffix = db.GetWork(id suffix)
    let combo name = byName name :?> ComboBox
    let note () = textBoxByName "detail-notes"
    let press key = (byLabel key).RaiseEvent(RoutedEventArgs(Button.ClickEvent))
    let statusFilter () = combo "library-play-status-filter"
    let shelfFilter () = combo "library-collection-filter"
    let notesExist () = descendants () |> List.exists (function :? TextBox as tb -> tb.Name = "detail-notes" | _ -> false)
    let show suffix onBack = showDetail (id suffix) onBack
    db.UpsertWorks fixture
    db.RecordPlayStart(id "B", stamp)
    db.RecordPlayStart(id "C", stamp.AddHours 1.0)
    db.AddPlayDuration(id "C", 2700L)
    db.RecordPlayStart(id "D", stamp.AddHours 1.0)
    db.AddPlayDuration(id "D", 2700L)
    db.RecordPlayStart(id "E", stamp.AddHours -1.0)
    db.AddPlayDuration(id "E", 5100L)
    library.Reload()

    let detailValue key =
        descendants () |> List.pick (function
            | :? TextBlock as label when label.Text = Localization.t key ->
                label.GetLogicalParent().GetLogicalChildren() |> Seq.pick (function
                    | :? TextBlock as value when not (obj.ReferenceEquals(label, value)) -> Some value.Text
                    | _ -> None) |> Some
            | _ -> None)
    let detailFormats =
        [ "A", "-", "-"
          "B", Localization.t "playtime.lessThanMinute", stamp.ToLocalTime().ToString("g", Localization.uiCulture ())
          "C", Localization.tf "playtime.minutes" [| box 45 |], stamp.AddHours(1.0).ToLocalTime().ToString("g", Localization.uiCulture ())
          "E", Localization.tf "playtime.hoursMinutes" [| box 1; box 25 |], stamp.AddHours(-1.0).ToLocalTime().ToString("g", Localization.uiCulture ()) ]
    for suffix, playtime, lastPlayed in detailFormats do
        show suffix ignore
        let actualPlaytime = detailValue "detail.playtime"
        let actualLastPlayed = detailValue "detail.lastPlayed"
        if actualPlaytime <> playtime || actualLastPlayed <> lastPlayed then
            failwith (String.Format("Expected [{0}; {1}], displayed [{2}; {3}]", playtime, lastPlayed, actualPlaytime, actualLastPlayed))
        assertUi true ("R5 Detail formats playtime and local last-played for " + suffix)

    show "B" ignore
    (combo "detail-play-status").SelectedIndex <- 1
    settleProfile (fun () -> (saved "B").PlayStatus = PlayStatus.Playing) "R5 Detail saves play status immediately"
    show "A" ignore
    show "B" ignore
    assertUi ((combo "detail-play-status").SelectedIndex = 1) "R5 play status survives opening Detail again"
    editBox "detail-new-collection" "Backlog"
    click (buttonByName "detail-create-collection")
    settleProfile (fun () -> (saved "B").CollectionIds.Count = 1) "R5 Detail creates and assigns a shelf"
    let shelfId = (saved "B").CollectionIds.[0]
    let backlog () =
        (byName "detail-collections").GetLogicalDescendants() |> Seq.pick (function
            | :? CheckBox as cb when string cb.Content = "Backlog" -> Some cb
            | _ -> None)
    show "A" ignore
    show "B" ignore
    assertUi ((backlog ()).IsChecked = Nullable true) "R5 new membership survives Detail reload"
    userToggle (backlog ())
    settleProfile (fun () -> (saved "B").CollectionIds.Count = 0) "R5 Detail unassigns the shelf"
    show "A" ignore
    show "B" ignore
    assertUi ((backlog ()).IsChecked = Nullable false) "R5 unassignment survives Detail reload"

    let mutable backed = false
    show "B" (fun () -> backed <- true; window.Content <- null)
    let backDraft = " line one\nline two "
    (note ()).Text <- backDraft
    Dispatcher.UIThread.RunJobs()
    library.Reload()
    Dispatcher.UIThread.RunJobs()
    let count = Fmt.fmt2 (Localization.t "detail.notesCount") backDraft.Length 10000
    assertUi ((note ()).Text = backDraft && textExists ((=) count))
        "R5 dirty notes and the live count survive a library refresh"
    press "common.back"
    settleProfile (fun () -> backed && (saved "B").Notes = backDraft)
        "R5 Back flushes notes before the debounce expires"

    Services.pendingPlayWorkno <- Some(id "B")
    window.Content <- Views.MainView.view ()
    pump ()
    use writer = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + Path.Combine(root, "library.db"))
    writer.Open()
    use held = writer.BeginTransaction()
    (note ()).Text <- "older still saving"
    for _ in 1..5 do pump ()
    (note ()).Text <- "latest sidebar draft"
    editBox "detail-launch-args" "--with-notes"
    Dispatcher.UIThread.RunJobs()
    press "nav.downloads"
    Dispatcher.UIThread.RunJobs()
    assertUi (notesExist ()) "R5 sidebar waits while the older note save is in flight"
    held.Commit()
    settleProfile (fun () ->
        (saved "B").Notes = "latest sidebar draft" && (saved "B").LaunchArgs = "--with-notes" && not (notesExist ()))
        "R5 sidebar flushes the latest notes and independent launch arguments before leaving"

    show "B" ignore
    (note ()).Text <- "cancel this draft"
    Dispatcher.UIThread.RunJobs()
    show "A" ignore
    for _ in 1..5 do pump ()
    assertUi ((note ()).Text = "" && isNull (saved "A").Notes && (saved "B").Notes = "latest sidebar draft")
        "R5 switching work cancels the unscheduled write and resets the notes editor"

    use command = writer.CreateCommand()
    command.CommandText <- "CREATE TRIGGER r5_reject_note BEFORE UPDATE OF notes ON works BEGIN SELECT RAISE(ABORT, 'fixture'); END"
    command.ExecuteNonQuery() |> ignore
    backed <- false
    show "B" (fun () -> backed <- true; window.Content <- null)
    (note ()).Text <- "retry this draft"
    Dispatcher.UIThread.RunJobs()
    press "common.back"
    settleProfile (fun () -> textExists ((=) (Localization.t "detail.notesSaveFailed")) && not backed && (note ()).Text = "retry this draft")
        "R5 failed notes write keeps Detail open with the draft and localized error"
    command.CommandText <- "DROP TRIGGER r5_reject_note"
    command.ExecuteNonQuery() |> ignore
    press "common.back"
    settleProfile (fun () -> backed && (saved "B").Notes = "retry this draft") "R5 Back retries a failed note save"

    let openDetailWindow () =
        Services.pendingPlayWorkno <- Some(id "B")
        let detailWindow = MainWindow()
        detailWindow.Show()
        pump ()
        detailWindow
    let windowBox (detailWindow: MainWindow) name =
        detailWindow.GetLogicalDescendants() |> Seq.pick (function
            | :? TextBox as tb when tb.Name = name -> Some tb
            | _ -> None)

    let closing = openDetailWindow ()
    let games = provider.GetRequiredService<IGameProcesses>() :?> UiGames
    db.UpsertWorks [ WorkItem(Workno = "RJ-R5-WINDOW", InstallPath = Path.GetDirectoryName(gameExe)) ]
    launcher.ConfirmAndLaunch("RJ-R5-WINDOW", gameExe, false, false)
    games.Running <- true
    settleProfile (fun () -> launcher.GetLaunchState("RJ-R5-WINDOW") = GameLaunchState.Running)
        "R5 the lease owner observes the game while the window is open"
    (windowBox closing "detail-notes").Text <- "save on close"
    (windowBox closing "detail-launch-args").Text <- "--close"
    Dispatcher.UIThread.RunJobs()
    closing.Close()
    assertUi closing.IsVisible "R5 window waits for freshly edited fields on the initial close"
    settleProfile (fun () ->
        not closing.IsVisible && (saved "B").Notes = "save on close" && (saved "B").LaunchArgs = "--close")
        "R5 window flushes notes and launch arguments, then closes"
    let shutdown = launcher.WaitForActiveOwnedSessionsAsync()
    assertUi (not shutdown.IsCompleted) "R5 the owned observer survives disposal of the main window"
    games.Running <- false
    settleProfile (fun () -> shutdown.IsCompletedSuccessfully && launcher.GetLaunchState("RJ-R5-WINDOW") = GameLaunchState.Idle)
        "R5 the post-window wait completes after the owned game exits"

    command.CommandText <- "CREATE TRIGGER r5_reject_note BEFORE UPDATE OF notes ON works BEGIN SELECT RAISE(ABORT, 'fixture'); END"
    command.ExecuteNonQuery() |> ignore
    let retry = openDetailWindow ()
    (windowBox retry "detail-notes").Text <- "retry window close"
    Dispatcher.UIThread.RunJobs()
    retry.Close()
    let closeError () =
        retry.GetLogicalDescendants() |> Seq.exists (function
            | :? TextBlock as label -> label.Text = Localization.t "detail.notesSaveFailed"
            | _ -> false)
    settleProfile (fun () ->
        retry.IsVisible && closeError () && (windowBox retry "detail-notes").Text = "retry window close" &&
        (saved "B").Notes = "save on close")
        "R5 a rejected close save keeps the window open with the draft and localized error"
    command.CommandText <- "DROP TRIGGER r5_reject_note"
    command.ExecuteNonQuery() |> ignore
    retry.Close()
    settleProfile (fun () -> not retry.IsVisible && (saved "B").Notes = "retry window close")
        "R5 closing again retries and saves the draft"

    let deletedShelf = library.CreateCollection("Concurrently deleted")
    let deletedShelfBox () =
        (byName "detail-collections").GetLogicalDescendants() |> Seq.pick (function
            | :? CheckBox as cb when string cb.Content = "Concurrently deleted" -> Some cb
            | _ -> None)
    Services.pendingPlayWorkno <- Some(id "B")
    window.Content <- Views.MainView.view ()
    pump ()
    command.CommandText <- "CREATE TRIGGER r5_reject_shelf BEFORE INSERT ON work_collections BEGIN SELECT RAISE(ABORT, 'fixture'); END"
    command.ExecuteNonQuery() |> ignore
    userToggle (deletedShelfBox ())
    press "nav.downloads"
    settleProfile (fun () ->
        notesExist () && (deletedShelfBox ()).IsChecked = Nullable true &&
        textExists ((=) (Localization.t "collections.saveFailed")) && not ((saved "B").CollectionIds |> Seq.contains deletedShelf))
        "R5 a SQLite shelf write failure keeps Detail open with the pending assignment"
    command.CommandText <- "DROP TRIGGER r5_reject_shelf"
    command.ExecuteNonQuery() |> ignore

    use deleting = writer.BeginTransaction()
    use delete = writer.CreateCommand()
    delete.Transaction <- deleting
    delete.CommandText <- "DELETE FROM collections WHERE id=$id"
    delete.Parameters.AddWithValue("$id", deletedShelf) |> ignore
    delete.ExecuteNonQuery() |> ignore
    (note ()).Text <- "saved alongside a deleted shelf"
    Dispatcher.UIThread.RunJobs()
    press "nav.downloads"
    Dispatcher.UIThread.RunJobs()
    assertUi (notesExist ()) "R5 sidebar waits for the queued edits while another client deletes the shelf"
    deleting.Commit()
    settleProfile (fun () ->
        not (notesExist ()) && (saved "B").Notes = "saved alongside a deleted shelf" &&
        (library.Collections |> Seq.forall (fun shelf -> shelf.Id <> deletedShelf)))
        "R5 sidebar discards the obsolete assignment, refreshes shelves and saves the note"

    settings.Update(fun s -> s.LibraryPageSize <- 20; s.ViewMode <- LibraryViewMode.List)
    window.Content <- Views.MainView.view ()
    pump ()
    (navSearchBox ()).Text <- "WORK-R5-"
    pump ()
    let ordered () = rowsIn fixture |> List.map fst
    let expected = List.map id
    for mode in [ "library.mode.list"; "library.mode.grid"; "library.mode.hybrid" ] do
        click (byLabel mode)
        for sort, ascending, descending in
            [ "library.col.lastPlayed", [ "E"; "B"; "C"; "D"; "A"; "F" ], [ "C"; "D"; "B"; "E"; "A"; "F" ]
              "library.col.playtime", [ "B"; "C"; "D"; "E"; "A"; "F" ], [ "E"; "C"; "D"; "B"; "A"; "F" ] ] do
            let label = Localization.t sort
            (comboContaining label).SelectedItem <- label
            pump ()
            click (byLabel "library.sort.asc")
            assertUi (ordered () = expected ascending) ("R5 ascending " + sort + " in " + mode)
            click (byLabel "library.sort.desc")
            assertUi (ordered () = expected descending) ("R5 descending " + sort + " in " + mode)

    click (byLabel "library.mode.list")
    library.SetWorkCollection(id "B", shelfId, true)
    library.SetWorkCollection(id "C", shelfId, true)
    library.CreateCollection "Middle" |> ignore
    ensureFiltersOpen ()
    (statusFilter ()).SelectedIndex <- 1
    pump ()
    assertUi (ordered () |> List.contains (id "B") |> not) "R5 explicit unset status differs from All"
    (statusFilter ()).SelectedIndex <- 2
    (shelfFilter ()).SelectedIndex <- 1
    pump ()
    assertUi (ordered () = [ id "B" ] && string (byLabel "library.filters").Content = Fmt.fmt1 (Localization.t "library.filters.count") 2)
        "R5 status and shelf filters intersect and count once each"
    let filteredRow = descendants () |> List.pick (function :? Border as b when b.Classes.Contains("work") -> Some b | _ -> None)
    filteredRow.Focus(NavigationMethod.Tab) |> ignore
    window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r")
    window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r")
    pump ()
    click (byLabel "common.back")
    assertUi (ordered () = [ id "B" ] && (statusFilter ()).SelectedIndex = 2 && string (shelfFilter ()).SelectedItem = "Backlog")
        "R5 both filters survive Details navigation"
    editBox "library-collection-name" "Middle"
    click (buttonByName "library-rename-collection")
    settleProfile (fun () -> textExists ((=) (Localization.t "collections.duplicateName"))) "R5 shelf editor shows duplicate-name validation"
    editBox "library-collection-name" "Z backlog"
    click (buttonByName "library-rename-collection")
    settleProfile (fun () ->
        string (shelfFilter ()).SelectedItem = "Z backlog" && ordered () = [ id "B" ] &&
        (library.Collections |> Seq.exists (fun shelf -> shelf.Id = shelfId && shelf.Name = "Z backlog")))
        "R5 rename reorders the choices and retains the selected shelf ID"
    click (buttonByName "library-delete-collection")
    settleProfile (fun () -> (shelfFilter ()).SelectedIndex = 0 && string (byLabel "library.filters").Content = Fmt.fmt1 (Localization.t "library.filters.count") 1)
        "R5 deleting the selected shelf clears its filter"
    click (byLabel "library.filters.reset")
    assertUi ((statusFilter ()).SelectedIndex = 0 && (shelfFilter ()).SelectedIndex = 0) "R5 Reset clears both filters"
    (navSearchBox ()).Text <- ""
    pump ()
    let pageCount matches =
        let count = library.Works |> Seq.filter (fun work -> not work.IsHidden && matches work) |> Seq.length
        (count + 19) / 20
    let allPages = pageCount (fun _ -> true)
    let unsetPages = pageCount (fun work -> work.PlayStatus = PlayStatus.None)
    click (byLabel "library.next")
    assertUi (hasPageLabel 2 allPages) "R5 pagination fixture starts on page two"
    (statusFilter ()).SelectedIndex <- 1
    pump ()
    assertUi (unsetPages >= 2 && hasPageLabel 1 unsetPages) "R5 changing status resets the page even when page two still exists"
    (statusFilter ()).SelectedIndex <- 0
    pump ()
    editBox "library-collection-name" " "
    click (buttonByName "library-create-collection")
    settleProfile (fun () -> textExists ((=) (Localization.t "collections.emptyName"))) "R5 shelf editor shows empty-name validation"
    editBox "library-collection-name" "New shelf"
    click (buttonByName "library-create-collection")
    settleProfile (fun () -> library.Collections |> Seq.exists (fun shelf -> shelf.Name = "New shelf")) "R5 Library creates a shelf"
    window.Width <- 960.0
    for locale in [ "ja"; "zh-TW" ] do
        Localization.globalI18n.Load(locale, Path.GetFullPath "locales")
        window.Content <- Views.MainView.view ()
        pump ()
        ensureFiltersOpen ()
        let controls =
            [ "library-play-status-filter"; "library-collection-filter"; "library-collection-name"
              "library-create-collection"; "library-rename-collection"; "library-delete-collection" ]
        assertUi (controls |> List.forall (fun name ->
            let control = byName name
            let position = control.TranslatePoint(Point(0.0, 0.0), window)
            position.HasValue && position.Value.X >= 176.0 && position.Value.X + control.Bounds.Width <= 960.0 &&
            position.Value.Y >= 0.0 && position.Value.Y + control.Bounds.Height <= window.Bounds.Height &&
            control.Bounds.Width > 0.0 && control.Bounds.Height > 0.0))
            ("R5 advanced controls fit at 960px in " + locale)
    Localization.globalI18n.Load("ja", Path.GetFullPath "locales")

    let sql statement =
        command.CommandText <- statement
        command.ExecuteNonQuery() |> ignore
    let withShelfLock check =
        sql "BEGIN IMMEDIATE"
        try check ()
        finally sql "ROLLBACK"
    let submit (button: Button) = button.RaiseEvent(RoutedEventArgs(Button.ClickEvent))
    let addShelf (target: MainWindow) name =
        (windowBox target "detail-new-collection").Text <- name
        Dispatcher.UIThread.RunJobs()
        target.GetLogicalDescendants() |> Seq.pick (function
            | :? Button as b when b.Name = "detail-create-collection" -> Some b
            | _ -> None) |> submit
    let assigned name =
        db.GetAllCollections() |> Seq.exists (fun shelf ->
            shelf.Name = name && ((saved "B").CollectionIds |> Seq.contains shelf.Id))
    let shelfClose = openDetailWindow ()
    withShelfLock (fun () ->
        addShelf shelfClose "Close shelf"
        shelfClose.Close()
        pump ()
        assertUi (shelfClose.IsVisible && not (assigned "Close shelf"))
            "R5 Detail close waits for a submitted shelf behind a SQLite write lock")
    settleProfile (fun () -> not shelfClose.IsVisible && assigned "Close shelf")
        "R5 Detail close resumes after the shelf and membership commit"

    sql "CREATE TRIGGER r5_reject_create BEFORE INSERT ON work_collections BEGIN SELECT RAISE(ABORT, 'fixture'); END"
    let shelfRetry = openDetailWindow ()
    withShelfLock (fun () ->
        addShelf shelfRetry "Retry shelf"
        shelfRetry.Close()
        pump ()
        assertUi shelfRetry.IsVisible "R5 Detail stays open while the pending shelf write is blocked")
    settleProfile (fun () ->
        shelfRetry.IsVisible && (windowBox shelfRetry "detail-new-collection").Text = "Retry shelf" &&
        (shelfRetry.GetLogicalDescendants() |> Seq.exists (function
            | :? TextBlock as label -> label.Text = Localization.t "collections.saveFailed"
            | _ -> false)) &&
        (db.GetAllCollections() |> Seq.forall (fun shelf -> shelf.Name <> "Retry shelf")))
        "R5 rejected Detail Add cancels close and shows a localized error without creating the shelf"
    sql "DROP TRIGGER r5_reject_create"
    addShelf shelfRetry "Retry shelf"
    shelfRetry.Close()
    settleProfile (fun () -> not shelfRetry.IsVisible && assigned "Retry shelf")
        "R5 retrying Detail Add commits the shelf and membership before close"

    window.Content <- Views.MainView.view ()
    pump ()
    ensureFiltersOpen ()
    let retryShelf = library.Collections |> Seq.find (fun shelf -> shelf.Name = "Retry shelf")
    let shelfHasName name =
        db.GetAllCollections() |> Seq.exists (fun shelf -> shelf.Id = retryShelf.Id && shelf.Name = name)
    let filter = shelfFilter ()
    filter.SelectedItem <- filter.Items |> Seq.find (fun item -> string item = retryShelf.Name)
    pump ()
    sql "CREATE TRIGGER r5_reject_rename BEFORE UPDATE OF name ON collections BEGIN SELECT RAISE(ABORT, 'fixture'); END"
    editBox "library-collection-name" "Renamed shelf"
    withShelfLock (fun () ->
        submit (buttonByName "library-rename-collection")
        press "library.filters"
        press "nav.downloads"
        pump ()
        assertUi (not (filtersOpen ()) && (byLabel "library.filters").IsVisible && shelfHasName "Retry shelf")
            "R5 sidebar navigation waits for a submitted Library rename behind a SQLite write lock")
    settleProfile (fun () ->
        filtersOpen () &&
        (descendants () |> List.exists (function
            | :? TextBlock as error -> error.IsEffectivelyVisible && error.Text = Localization.t "collections.saveFailed"
            | _ -> false)) &&
        (let draft = textBoxByName "library-collection-name"
         draft.IsEffectivelyVisible && draft.Text = "Renamed shelf") &&
        shelfHasName "Retry shelf")
        "R5 rejected Library rename cancels navigation and reopens advanced filters with the localized error and draft"
    sql "DROP TRIGGER r5_reject_rename"
    submit (buttonByName "library-rename-collection")
    press "nav.downloads"
    settleProfile (fun () -> not (filtersOpen ()) && shelfHasName "Renamed shelf")
        "R5 retrying Library rename commits before sidebar navigation"

checkPersonalMetadataUi ()

let checkExternalMediaUi () =
    let recording = provider.GetRequiredService<IShell>() :?> RecordingShell
    let fixtureFile directory name =
        let path = Path.Combine(Directory.CreateDirectory(Path.Combine(root, directory)).FullName, name)
        File.WriteAllText(path, "")
        path
    let player = fixtureFile "r6-apps" "external player.exe"
    let otherPlayer = fixtureFile "r6-apps" "second player.exe"
    if OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() then
        for path in [player; otherPlayer] do File.SetUnixFileMode(path, UnixFileMode.UserRead ||| UnixFileMode.UserExecute)
    let media =
        [ "SOU", "album.m3u", "detail.openAudio"
          "MNG", "book.cbz", "detail.openImages"
          "ICG", "image.png", "detail.openImages"
          "MOV", "video.mp4", "detail.openVideo" ]
        |> List.map (fun (kind, file, label) ->
            let target = fixtureFile ("r6-" + kind) file
            WorkItem(Workno = "RJ-R6-" + kind, WorkName = "R6 " + kind, WorkType = kind,
                     IsDownloaded = true, InstallPath = Path.GetDirectoryName target), target, label)
    let games =
        [ "RPG", "GAME"; "", "UNKNOWN" ]
        |> List.map (fun (kind, id) ->
            WorkItem(Workno = "RJ-R6-" + id, WorkName = "R6 " + id, WorkType = kind,
                     IsDownloaded = true, InstallPath = gameDir))
    db.UpsertWorks (List.map (fun (work, _, _) -> work) media @ games)
    let audioWork, audioTarget, _ = List.head media
    db.SetLaunchArgs(audioWork.Workno, "\"unclosed")
    db.SetLaunchEnv(audioWork.Workno, "invalid environment")
    library.Reload()

    let present name = descendants () |> List.exists (function :? Control as c -> c.Name = name | _ -> false)
    let visible text =
        descendants () |> List.exists (function :? TextBlock as block -> block.IsEffectivelyVisible && block.Text = text | _ -> false)
    let fits (control: Control) =
        match control.TranslatePoint(Point(0., 0.), window) |> Option.ofNullable with
        | Some p -> p.X >= 0. && control.Bounds.Width > 0. && p.X + control.Bounds.Width <= window.ClientSize.Width + 1.
        | None -> false
    let openMedia app target trigger label =
        let before = recording.MediaCalls.Length
        trigger ()
        settleProfile (fun () ->
            let calls = recording.MediaCalls
            calls.Length = before + 1 && calls.[before] = (app, target, false)) label
    let persisted () = SettingsService(db, paths).Current
    let fields =
        [ "settings-audio-player-path", "browse-audio-player", "settings.audioPlayerPath"
          "settings-image-viewer-path", "browse-image-viewer", "settings.imageViewerPath"
          "settings-video-player-path", "browse-video-player", "settings.videoPlayerPath" ]
    let invalidMessage () = Localization.t "settings.validation.externalAppInvalid"
    let localeDir = Path.GetFullPath "locales"
    let originalLocale = settings.Current.UiLocale
    let originalWidth = window.Width
    try
        window.Width <- 960.
        for locale, platform in [ "ja", (true, false); "zh-TW", (false, true) ] do
            let tag = "R6 " + locale + " "
            settings.Update(fun s ->
                s.UiLocale <- locale
                s.AudioPlayerPath <- null
                s.ImageViewerPath <- null
                s.VideoPlayerPath <- null)
            Localization.globalI18n.Load(locale, localeDir)
            Views.SettingsView.PlatformOverride <- Some platform
            Views.DetailView.PlatformOverride <- Some platform
            for work, target, label in media do
                showDetail work.Workno ignore
                let button = buttonByName "detail-open-media"
                assertUi (button.IsEffectivelyVisible && string button.Content = Localization.t label &&
                          (buttons () |> List.forall (fun b ->
                              string b.Content <> Localization.t "detail.play" &&
                              string b.Content <> Localization.t "launcher.changeExe")) &&
                          not (present "detail-add-to-steam") && not (present "detail-launch-args") &&
                          not (visible (Localization.t "launcher.noExe")) &&
                          not (visible (Localization.t "launcher.noExecutable")))
                    (tag + work.WorkType + " uses the localized media action and omits game controls")
                let summary = byName "detail-external-app" :?> TextBlock
                assertUi (fits button && fits summary && fits (byName "detail-notes") &&
                          summary.Text.Contains(Localization.t "detail.externalAppDefault"))
                    (tag + work.WorkType + " Detail fits 960px and shows the OS default")
                if work.Workno = audioWork.Workno then editBox "detail-notes" (tag + "notes")
                openMedia None target (fun () -> click button) (tag + work.WorkType + " opens the OS handler on a worker")
                if work.Workno = audioWork.Workno then
                    assertUi ((db.GetWork(work.Workno)).Notes = tag + "notes")
                        (tag + "media open flushes notes with malformed legacy args and env")
                assertUi (not ((byName "detail-media-status").IsVisible))
                    (tag + work.WorkType + " opens without launcher errors")

            window.Content <- Views.LibraryView.view ignore ignore
            pump ()
            let search = descendants () |> List.pick (function
                | :? TextBox as box when string box.PlaceholderText = Localization.t "library.search" -> Some box
                | _ -> None)
            search.Text <- audioWork.WorkName
            pump ()
            let row = descendants () |> List.pick (function :? Border as b when b.Classes.Contains("work") -> Some b | _ -> None)
            let action =
                row.ContextMenu.Items |> Seq.cast<MenuItem>
                |> Seq.find (fun item -> string item.Header = Localization.t "detail.openAudio")
            openMedia None audioTarget (fun () -> action.RaiseEvent(RoutedEventArgs(MenuItem.ClickEvent)))
                (tag + "Library context menu opens media on a worker")
            openMedia None audioTarget (fun () ->
                Services.pendingPlayWorkno <- Some audioWork.Workno
                window.Content <- Views.MainView.view ()
                pump ())
                (tag + "protocol Detail action opens media without game preparation")

            for work in games do
                showDetail work.Workno ignore
                assertUi ((byLabel "detail.play").IsEffectivelyVisible && present "detail-launch-args" && not (present "detail-open-media"))
                    (tag + work.Workno + " keeps the game launcher")

            showSettings ()
            assertUi (visible (Localization.t "settings.externalOpen") &&
                      (fields |> List.forall (fun (name, browse, label) ->
                          fits (byName name) && fits (byName browse) && visible (Localization.t label))))
                (tag + "External Open card and all path controls fit 960px")
            editBox "settings-audio-player-path" (" " + player + " ")
            editBox "settings-image-viewer-path" otherPlayer
            settleProfile (fun () ->
                let saved = persisted ()
                saved.AudioPlayerPath = player && saved.ImageViewerPath = otherPlayer)
                (tag + "typing saves independently and trims paths")
            Views.SettingsView.FilePickerOverride <- Some (fun _ _ -> Task.FromResult(Some player))
            click (buttonByName "browse-video-player")
            settleProfile (fun () -> (persisted ()).VideoPlayerPath = player && (textBoxByName "settings-video-player-path").Text = player)
                (tag + "picker saves and displays the selected app")
            let invalid = " " + player + ".missing"
            editBox "settings-audio-player-path" invalid
            settleProfile (fun () ->
                visible (invalidMessage ()) && (textBoxByName "settings-audio-player-path").Text = invalid &&
                (persisted ()).AudioPlayerPath = player)
                (tag + "invalid input stays visible with a localized error and keeps the saved app")
            let nextLocale = if locale = "ja" then "zh-TW" else "ja"
            let language () = byName "settings-language" :?> ComboBox
            let selectLanguage code =
                let picker = language ()
                picker.SelectedItem <-
                    picker.Items |> Seq.find (fun item -> string item = Localization.t ("settings.language." + code))
            let previousError = invalidMessage ()
            selectLanguage nextLocale
            settleProfile (fun () ->
                invalidMessage () <> previousError && visible (invalidMessage ()) &&
                (textBoxByName "settings-audio-player-path").Text = invalid)
                (tag + "language switch re-localizes an existing validation error")
            selectLanguage locale
            pump ()
            editBox "settings-video-player-path" "  "
            settleProfile (fun () -> isNull (persisted ()).VideoPlayerPath)
                (tag + "whitespace clears the saved path to null")

            let stalePicker = TaskCompletionSource<string option>(TaskCreationOptions.RunContinuationsAsynchronously)
            Views.SettingsView.FilePickerOverride <- Some (fun _ _ -> stalePicker.Task)
            click (buttonByName "browse-audio-player")
            editBox "settings-audio-player-path" otherPlayer
            showDetail audioWork.Workno ignore
            stalePicker.SetResult(Some player)
            settleProfile (fun () -> (persisted ()).AudioPlayerPath = otherPlayer)
                (tag + "navigation flushes typed input and ignores the stale picker")
            showDetail audioWork.Workno ignore
            let summary = byName "detail-external-app" :?> TextBlock
            assertUi (summary.Text.Contains(Path.GetFileName otherPlayer)) (tag + "Detail identifies the configured application")
            openMedia (Some otherPlayer) audioTarget (fun () -> click (buttonByName "detail-open-media"))
                (tag + "Detail opens with the configured app on a worker")
            settings.Update(fun s -> s.AudioPlayerPath <- player + ".missing")
            let before = recording.MediaCalls.Length
            click (buttonByName "detail-open-media")
            settleProfile (fun () ->
                let status = byName "detail-media-status" :?> TextBlock
                status.IsEffectivelyVisible && status.Text = Localization.t "mediaOpen.appInvalid" &&
                fits status && recording.MediaCalls.Length = before)
                (tag + "broken configured app shows an error without shell fallback")

        fixtureFile "r6-SOU" "game.exe" |> ignore
        settings.Update(fun s -> s.AudioPlayerPath <- null)
        let svc = Services.get ()
        let playUri = "dlsite-client://play/" + audioWork.Workno
        let dispatchWith openMedia args =
            let errors = ResizeArray<string>()
            let mutable desktopCalls = 0
            let mutable launcherCalls = 0
            let code =
                DlsiteClient.App.Program.dispatchLaunch svc.Protocol args
                    (fun id -> LibraryService.IsExternalMedia(svc.Library.GetWork(id).WorkType))
                    openMedia
                    (Localization.errorText >> errors.Add)
                    (fun () -> failwith "unexpected missing protocol target")
                    (fun () -> desktopCalls <- desktopCalls + 1; 42)
                    (fun _ id ->
                        launcherCalls <- launcherCalls + 1
                        svc.Launcher.TryProtocolLaunch id |> ignore
                        99)
            code, desktopCalls, launcherCalls, List.ofSeq errors
        let dispatch = dispatchWith svc.MediaOpener.Open
        for args, expectedExit, desktopCalls in
            [ [|playUri|], 42, 1; [| "--steam-launch"; playUri |], 0, 0 ] do
            let before = recording.MediaCalls.Length
            assertUi (dispatch args = (expectedExit, desktopCalls, 0, []) &&
                      recording.MediaCalls.Length = before + 1)
                "R6 Round 1 protocol dispatch opens media and bypasses the installed game executable"
        settings.Update(fun s -> s.AudioPlayerPath <- player + ".missing")
        let mediaError = Localization.t "mediaOpen.appInvalid"
        let before = recording.MediaCalls.Length
        assertUi (dispatch [| "--steam-launch"; playUri |] = (1, 0, 0, [mediaError]) &&
                  dispatch [|playUri|] = (42, 1, 0, [mediaError]) &&
                  recording.MediaCalls.Length = before)
            "R6 Round 1 failed media dispatch reports a localized error and exits Steam with code 1"

        settings.Update(fun s -> s.AudioPlayerPath <- null)
        let helperExit = TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously)
        recording.OpenResult <- ShellOpenResult(false, helperExit.Task)
        showDetail audioWork.Workno ignore
        openMedia None audioTarget (fun () -> click (buttonByName "detail-open-media"))
            "R6 Round 2 Detail starts media with a pending helper"
        settleProfile (fun () -> (buttonByName "detail-open-media").IsEnabled && not helperExit.Task.IsCompleted)
            "R6 Round 2 Detail re-enables the button while the helper is running"
        Task.Run(fun () -> helperExit.SetResult 4) |> ignore
        settleProfile (fun () -> visible (Localization.t "mediaOpen.openFailed"))
            "R6 Round 2 Detail displays the delayed failure on the UI"
        recording.OpenResult <- ShellOpenResult.Confirmed

        for exitCode, expectedExit, errors in
            [ 4, 1, [Localization.t "mediaOpen.openFailed"]; 0, 0, [] ] do
            let shell =
                LinuxShell((fun _ ->
                    let start = Diagnostics.ProcessStartInfo(Environment.ProcessPath, UseShellExecute = false, CreateNoWindow = true)
                    if String.Equals(Path.GetFileNameWithoutExtension(start.FileName), "dotnet", StringComparison.OrdinalIgnoreCase) then
                        start.ArgumentList.Add(Reflection.Assembly.GetExecutingAssembly().Location)
                    start.ArgumentList.Add("--delayed-open-exit")
                    start.ArgumentList.Add(string exitCode)
                    start), openExitWaitMs = 50)
            let opener = MediaOpenerService(db, settings, shell, Microsoft.Extensions.Logging.Abstractions.NullLogger<MediaOpenerService>.Instance)
            let openDelayed id =
                let result = opener.Open id
                if not result.HelperStillRunning then failwith "Expected a pending media helper"
                result
            assertUi (dispatchWith openDelayed [| "--steam-launch"; playUri |] = (expectedExit, 0, 0, errors))
                ("R6 Round 2 Steam waits for the real delayed helper exit " + string exitCode)

        let bareExit = TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously)
        recording.OpenResult <- ShellOpenResult(false, bareExit.Task)
        try
            assertUi (dispatch [| playUri |] = (42, 1, 0, []) && not bareExit.Task.IsCompleted)
                "R6 Round 2 bare protocol starts desktop while the helper is pending"
        finally
            bareExit.SetResult 0
            recording.OpenResult <- ShellOpenResult.Confirmed

        use connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + Path.Combine(root, "library.db"))
        connection.Open()
        let sql statement =
            use command = connection.CreateCommand()
            command.CommandText <- statement
            command.ExecuteNonQuery() |> ignore
        let rejectSettings () =
            sql "CREATE TRIGGER reject_r6_settings BEFORE UPDATE ON settings WHEN NEW.key = 'app' BEGIN SELECT RAISE(ABORT, 'R6 forced settings write failure'); END;"
        let allowSettings () = sql "DROP TRIGGER reject_r6_settings"
        let press key = (byLabel key).RaiseEvent(RoutedEventArgs(Button.ClickEvent))
        let clearAndNavigate value expectedApp =
            click (byLabel "nav.settings")
            sql "BEGIN IMMEDIATE"
            try
                editBox "settings-audio-player-path" value
                Dispatcher.UIThread.RunJobs()
                press "nav.library"
                pump ()
                assertUi (present "settings-audio-player-path")
                    "R6 Round 1 immediate sidebar navigation waits for the Settings write"
            finally
                sql "ROLLBACK"
            settleProfile (fun () -> not (present "settings-audio-player-path"))
                "R6 Round 1 sidebar navigation resumes when Settings commits"
            let search = descendants () |> List.pick (function
                | :? TextBox as box when string box.PlaceholderText = Localization.t "library.search" -> Some box
                | _ -> None)
            search.Text <- audioWork.WorkName
            pump ()
            let row = descendants () |> List.pick (function :? Border as b when b.Classes.Contains("work") -> Some b | _ -> None)
            let detailAction = row.ContextMenu.Items |> Seq.cast<MenuItem> |> Seq.head
            detailAction.RaiseEvent(RoutedEventArgs(MenuItem.ClickEvent))
            pump ()
            openMedia expectedApp audioTarget (fun () -> click (buttonByName "detail-open-media"))
                "R6 Round 1 Detail opens immediately with the saved or cleared application"

        settings.Update(fun s -> s.AudioPlayerPath <- player)
        window.Content <- Views.MainView.view ()
        pump ()
        clearAndNavigate "" None
        clearAndNavigate otherPlayer (Some otherPlayer)

        click (byLabel "nav.settings")
        rejectSettings ()
        try
            editBox "settings-audio-player-path" player
            Dispatcher.UIThread.RunJobs()
            press "nav.library"
            settleProfile (fun () ->
                present "settings-audio-player-path" &&
                (textBoxByName "settings-audio-player-path").Text = player &&
                visible (Localization.t "launchProfile.saveFailed") &&
                settings.Current.AudioPlayerPath = otherPlayer && (persisted ()).AudioPlayerPath = otherPlayer)
                "R6 Round 1 failed navigation save retains the draft and the last committed setting"
        finally
            allowSettings ()
        press "nav.library"
        settleProfile (fun () -> not (present "settings-audio-player-path") && (persisted ()).AudioPlayerPath = player)
            "R6 Round 1 retrying navigation commits the draft before leaving Settings"

        click (byLabel "nav.settings")
        let invalid = player + ".missing"
        editBox "settings-audio-player-path" invalid
        Dispatcher.UIThread.RunJobs()
        press "nav.library"
        settleProfile (fun () ->
            present "settings-audio-player-path" && (textBoxByName "settings-audio-player-path").Text = invalid &&
            visible (invalidMessage ()) && (persisted ()).AudioPlayerPath = player)
            "R6 Round 2 immediate Library navigation retains the invalid draft and saved path"
        press "nav.library"
        pump ()
        assertUi (present "settings-audio-player-path" && visible (invalidMessage ()))
            "R6 Round 2 Library navigation remains blocked after validation completes"
        editBox "settings-audio-player-path" "  "
        Dispatcher.UIThread.RunJobs()
        press "nav.library"
        settleProfile (fun () -> not (present "settings-audio-player-path") && isNull (persisted ()).AudioPlayerPath)
            "R6 Round 2 clearing the invalid path commits before Library navigation"

        let currentVideoInput (controls: unit -> ILogical list) =
            controls () |> List.pick (function
                | :? TextBox as box when box.Name = "settings-video-player-path" -> Some box
                | _ -> None)

        let openSettingsWindow () =
            let settingsWindow = MainWindow(Width = 960., Height = 1000.)
            settingsWindow.Show()
            pump ()
            let controls () = settingsWindow.GetLogicalDescendants() |> Seq.toList
            let settingsButton = controls () |> List.pick (function
                | :? Button as b when string b.Content = Localization.t "nav.settings" -> Some b
                | _ -> None)
            click settingsButton
            settingsWindow, controls, currentVideoInput controls

        settings.Update(fun s -> s.AudioPlayerPath <- player; s.VideoPlayerPath <- null)
        click (byLabel "nav.settings")
        Views.SettingsView.FilePickerOverride <- Some (fun _ _ -> Task.FromResult(Some otherPlayer))
        let blockedWrite = ref Task.CompletedTask
        sql "BEGIN IMMEDIATE"
        try
            blockedWrite.Value <- settings.QueueUpdate(fun s -> s.VideoPlayerPath <- otherPlayer)
            click (buttonByName "browse-audio-player")
            settleProfile (fun () -> settings.Current.AudioPlayerPath = otherPlayer)
                "R6 Round 3 queued valid edit A enters settings queue behind an earlier write"
            editBox "settings-audio-player-path" invalid
            Dispatcher.UIThread.RunJobs()
        finally
            Views.SettingsView.FilePickerOverride <- None
            sql "ROLLBACK"
        settleProfile (fun () ->
            blockedWrite.Value.IsCompletedSuccessfully &&
            visible (invalidMessage ()) &&
            settings.Current.AudioPlayerPath = otherPlayer &&
            (persisted ()).AudioPlayerPath = otherPlayer &&
            (persisted ()).VideoPlayerPath = otherPlayer)
            "R6 Round 3 queued valid edit A still persists when invalid edit B follows before SQLite runs"
        editBox "settings-audio-player-path" "  "
        Dispatcher.UIThread.RunJobs()
        press "nav.library"
        settleProfile (fun () -> not (present "settings-audio-player-path") && isNull (persisted ()).AudioPlayerPath)
            "R6 Round 3 clearing draft B commits before leaving Settings"

        settings.Update(fun s -> s.VideoPlayerPath <- player)
        let invalidWindow, invalidControls, invalidInput = openSettingsWindow ()
        invalidInput.Text <- invalid
        Dispatcher.UIThread.RunJobs()
        invalidWindow.Close()
        settleProfile (fun () ->
            invalidWindow.IsVisible && (currentVideoInput invalidControls).Text = invalid &&
            (persisted ()).VideoPlayerPath = player &&
            (invalidControls () |> List.exists (function
                | :? TextBlock as block -> block.IsEffectivelyVisible && block.Text = invalidMessage ()
                | _ -> false)))
            "R6 Round 2 immediate close retains the invalid draft, localized error and saved path"
        (currentVideoInput invalidControls).Text <- "  "
        Dispatcher.UIThread.RunJobs()
        invalidWindow.Close()
        settleProfile (fun () -> not invalidWindow.IsVisible && isNull (persisted ()).VideoPlayerPath)
            "R6 Round 2 clearing the invalid path commits before closing"

        settings.Update(fun s -> s.VideoPlayerPath <- player)
        let raceWindow, raceControls, raceInput = openSettingsWindow ()
        let mutable closingCount = 0
        let mutable canceledClosings = 0
        raceWindow.Closing.Add(fun e ->
            closingCount <- closingCount + 1
            if e.Cancel then canceledClosings <- canceledClosings + 1)
        let flushQueued = TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)
        Views.SettingsView.FlushCompleteQueuedHook <- Some (fun () -> flushQueued.TrySetResult true |> ignore)
        try
            sql "BEGIN IMMEDIATE"
            try
                raceInput.Text <- otherPlayer
                Dispatcher.UIThread.RunJobs()
                raceWindow.Close()
                pump ()
                assertUi (raceWindow.IsVisible && closingCount = 1 && canceledClosings = 1)
                    "R6 Round 3 close waits while the valid edit is still flushing"
            finally
                sql "ROLLBACK"
            assertUi (flushQueued.Task.Wait(5000))
                "R6 Round 3 flush queues its completion callback on the UI dispatcher"
        finally
            Views.SettingsView.FlushCompleteQueuedHook <- None
        // complete () is now guaranteed to be queued ahead of this edit on the UI dispatcher,
        // so this edit runs strictly after complete () calls next () and before next ()'s posted Close().
        Dispatcher.UIThread.Post(fun () ->
            if raceWindow.IsVisible then
                (currentVideoInput raceControls).Text <- invalid)
        settleProfile (fun () ->
            closingCount = 2 && canceledClosings = 2 && raceWindow.IsVisible &&
            (currentVideoInput raceControls).Text = invalid &&
            (persisted ()).VideoPlayerPath = otherPlayer &&
            (raceControls () |> List.exists (function
                | :? TextBlock as block -> block.IsEffectivelyVisible && block.Text = invalidMessage ()
                | _ -> false)))
            "R6 Round 3 posted close rechecks an invalid edit queued after flush completion"
        (currentVideoInput raceControls).Text <- "  "
        Dispatcher.UIThread.RunJobs()
        raceWindow.Close()
        settleProfile (fun () -> not raceWindow.IsVisible && isNull (persisted ()).VideoPlayerPath)
            "R6 Round 3 clearing the post-flush invalid edit allows closing"

        let settingsWindow, windowControls, videoInput = openSettingsWindow ()
        rejectSettings ()
        try
            videoInput.Text <- otherPlayer
            Dispatcher.UIThread.RunJobs()
            settingsWindow.Close()
            settleProfile (fun () ->
                settingsWindow.IsVisible && (currentVideoInput windowControls).Text = otherPlayer &&
                (windowControls () |> List.exists (function
                    | :? TextBlock as block -> block.IsEffectivelyVisible && block.Text = Localization.t "launchProfile.saveFailed"
                    | _ -> false)) &&
                isNull settings.Current.VideoPlayerPath && isNull (persisted ()).VideoPlayerPath)
                "R6 Round 1 failed close keeps the window open with the draft and a localized error"
        finally
            allowSettings ()
        settingsWindow.Close()
        settleProfile (fun () -> not settingsWindow.IsVisible && (persisted ()).VideoPlayerPath = otherPlayer)
            "R6 Round 1 retrying close commits the draft before closing"
    finally
        Views.DetailView.PlatformOverride <- None
        Views.SettingsView.PlatformOverride <- None
        Views.SettingsView.FilePickerOverride <- None
        window.Width <- originalWidth
        Localization.globalI18n.Load(originalLocale, localeDir)

checkExternalMediaUi ()

let checkBackupUi () =
    let originalWidth = window.Width
    let originalLocale = Localization.globalI18n.Locale
    let detailPicker = Views.DetailView.FolderPickerOverride
    let settingsPicker = Views.SettingsView.FolderPickerOverride
    let dialogPicker = Dialogs.pickFolderOverride
    let backups = (Services.get ()).Backups
    let t = Localization.t
    let text name = (byName name :?> TextBlock).Text
    let exists name =
        descendants () |> List.exists (function :? Control as c -> c.Name = name | _ -> false)
    let fits name =
        let control = byName name
        match control.TranslatePoint(Point(0., 0.), window) |> Option.ofNullable with
        | Some p ->
            p.X >= 0. && control.Bounds.Width > 0. &&
            p.X + control.Bounds.Width <= window.ClientSize.Width + 1.
        | None -> false
    let restore id = "detail-backup-restore-" + id
    let delete id = "detail-backup-delete-" + id
    let confirm name action title =
        click (buttonByName action)
        let dialog = waitConfirmDialog ()
        assertUi (dialog.Title = t title) ("R7 localized confirmation " + title)
        clickConfirmDialogButton dialog name
        pump ()
    let summaryText (summary: BackupStorageSummary) =
        let verified = Fmt.fmt2 (t "backup.storageSummary") summary.VerifiedCount (Services.backupSize summary.VerifiedTotalBytes)
        if summary.UnverifiedCount > 0 then
            verified + "\n" + Fmt.fmt2 (t "backup.storageUnverified") summary.UnverifiedCount (Services.backupSize summary.UnverifiedTotalBytes)
        else verified
    try
        window.Width <- 960.
        for locale in [ "ja"; "zh-TW" ] do
            let label = ( + ) ("R7 " + locale + " ")
            Localization.globalI18n.Load(locale, Path.GetFullPath "locales")
            let fixture = Path.Combine(root, "r7-" + locale)
            let mkdir (parts: string array) = Directory.CreateDirectory(Path.Combine(parts)).FullName
            let live = mkdir [| fixture; "live" |]
            let noSaves = mkdir [| fixture; "other"; "live" |]
            let destination = mkdir [| fixture; "exports" |]
            let saveDir = mkdir [| live; "save" |]
            let liveGame = Path.Combine(live, "game.dat")
            let liveSave = Path.Combine(saveDir, "slot.sav")
            File.WriteAllText(liveGame, "current")
            File.WriteAllText(liveSave, "live save")
            let workno = if locale = "ja" then "RJ700001" else "RJ700002"
            let noSavesWorkno = workno + "0"
            let install id path =
                WorkItem(Workno = id, WorkName = id, WorkType = "GAM",
                         InstallPath = path, IsDownloaded = true, LocalUpdateDate = "2026-01-01")
            db.UpsertWorks [ install workno live; install noSavesWorkno noSaves ]
            library.Reload()
            let recovery = mkdir [| fixture; ".dlsite-client"; "backups" |]
            let seed verified days =
                let id = Guid.NewGuid().ToString("N")
                let path = mkdir [| recovery; id |]
                File.WriteAllText(Path.Combine(path, "game.dat"), "previous")
                let oldSave = mkdir [| path; "save" |]
                File.WriteAllText(Path.Combine(oldSave, "slot.sav"), "old save")
                if verified then
                    let sidecar = path + ".origin.txt"
                    File.WriteAllText(sidecar, live)
                    File.SetLastWriteTimeUtc(sidecar, DateTime.UtcNow.AddDays(days))
                id, path
            let sourceId, sourcePath = seed true -3.
            let olderId, olderPath = seed true -5.
            let unverifiedId, unverifiedPath = seed false -7.
            let detailStatus () = text "detail-backup-status"
            Views.DetailView.FolderPickerOverride <- Some (fun _ _ -> Task.FromResult(Some destination))
            showDetail workno ignore
            assertUi (not (exists "detail-backup-summary") &&
                      string (buttonByName "detail-backups-toggle").Content = "▸  " + t "detail.backupsAndSaves")
                (label "Detail starts collapsed")
            click (buttonByName "detail-backups-toggle")
            settleProfile (fun () -> exists (restore sourceId) && exists (restore unverifiedId))
                (label "Detail loads verified and unverified backups")
            assertUi ((buttonByName (restore sourceId)).IsEnabled && (buttonByName (delete sourceId)).IsEnabled &&
                      not (buttonByName (restore unverifiedId)).IsEnabled && not (buttonByName (delete unverifiedId)).IsEnabled)
                (label "Detail allows actions only for verified backups")
            click (buttonByName "detail-backups-refresh")
            confirm "confirm-cancel" (restore sourceId) "backup.confirmRestoreTitle"
            assertUi (File.ReadAllText(liveGame) = "current" &&
                      Directory.GetDirectories(recovery).Length = 3 && Directory.Exists(sourcePath))
                (label "cancelling restore preserves install and backups")
            confirm "confirm-yes" (restore sourceId) "backup.confirmRestoreTitle"
            let mutable safetyId = ""
            settleProfile (fun () ->
                let safety =
                    backups.ListBackupsForWork workno
                    |> Seq.tryFind (fun b -> b.IsVerified && b.BackupId <> sourceId && b.BackupId <> olderId)
                match safety with
                | Some entry when detailStatus () = t "backup.restored" && exists (restore entry.BackupId) ->
                    safetyId <- entry.BackupId
                    File.ReadAllText(Path.Combine(entry.BackupPath, "game.dat")) = "current"
                | _ -> false) (label "restore creates and lists a safety backup")
            assertUi (File.ReadAllText(liveGame) = "previous" && File.ReadAllText(liveSave) = "live save" &&
                      Directory.Exists(sourcePath)) (label "restore retains live saves and source backup")
            confirm "confirm-cancel" (delete sourceId) "backup.confirmDeleteTitle"
            assertUi (Directory.Exists(sourcePath) && exists (delete sourceId)) (label "cancelling delete preserves backup")
            confirm "confirm-yes" (delete sourceId) "backup.confirmDeleteTitle"
            settleProfile (fun () ->
                detailStatus () = t "backup.deleted" && not (Directory.Exists(sourcePath)) && not (exists (delete sourceId)))
                (label "delete removes backup and refreshes list")

            let canonicalMac (p: string) =
                let full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(p))
                if OperatingSystem.IsMacOS() &&
                   (full = "/var" || full.StartsWith("/var/", StringComparison.Ordinal) ||
                    full = "/tmp" || full.StartsWith("/tmp/", StringComparison.Ordinal) ||
                    full = "/etc" || full.StartsWith("/etc/", StringComparison.Ordinal))
                then "/private" + full
                else full

            click (buttonByName "detail-export-saves")
            settleProfile (fun () ->
                Directory.GetDirectories(destination)
                |> Array.exists (fun snapshot ->
                    let file = Path.Combine(snapshot, "save", "slot.sav")
                    File.Exists(file) && File.ReadAllText(file) = "live save" &&
                    detailStatus () = Fmt.fmt2 (t "saves.exported") 1 (canonicalMac snapshot)))
                (label "save snapshot exports the live file and reports destination")
            click (buttonByName "detail-export-ludusavi")
            let yaml = Path.Combine(destination, workno + "-ludusavi.yaml")
            let yamlDisplay = canonicalMac yaml
            settleProfile (fun () -> File.Exists(yaml) && detailStatus () = Fmt.fmt1 (t "saves.ludusaviExported") yamlDisplay)
                (label "Ludusavi YAML exports and reports destination")
            let generated = File.ReadAllText(yaml)
            File.WriteAllText(yaml, "customized YAML")
            let overwriteDialog () =
                click (buttonByName "detail-export-ludusavi")
                let dialog = waitConfirmDialog ()
                assertUi (dialog.Title = t "saves.confirmOverwriteTitle" &&
                          (textOf dialog).Contains(Fmt.fmt1 (t "saves.confirmOverwrite") yamlDisplay))
                    (label "Ludusavi overwrite confirmation shows the exact path")
                dialog
            clickConfirmDialogButton (overwriteDialog ()) "confirm-cancel"
            settleProfile (fun () -> Dialogs.activeConfirmDialog.IsNone && (buttonByName "detail-export-ludusavi").IsEnabled)
                (label "cancelling YAML overwrite clears busy state")
            assertUi (File.ReadAllText(yaml) = "customized YAML") (label "cancelling YAML overwrite preserves custom content")
            clickConfirmDialogButton (overwriteDialog ()) "confirm-yes"
            settleProfile (fun () -> File.ReadAllText(yaml) = generated && detailStatus () = Fmt.fmt1 (t "saves.ludusaviExported") yamlDisplay)
                (label "confirming YAML overwrite replaces customized content")
            let detailControls =
                [ "detail-backups-toggle"; "detail-backup-summary"; "detail-backups-refresh"; "detail-export-saves"
                  "detail-export-ludusavi"; "detail-backup-status"; restore safetyId; delete safetyId
                  restore unverifiedId; delete unverifiedId ]
            assertUi (window.Bounds.Width = 960. && List.forall fits detailControls &&
                      (byName "detail-backup-status" :?> TextBlock).TextWrapping = Avalonia.Media.TextWrapping.Wrap)
                (label "Detail controls and wrapping status fit at 960px")
            showDetail noSavesWorkno ignore
            click (buttonByName "detail-backups-toggle")
            click (buttonByName "detail-export-saves")
            settleProfile (fun () -> detailStatus () <> "")
                (label "work without saves reports an export result")
            assertUi (detailStatus () = t "saves.noSavesFound")
                (label ("work without saves reports the localized error (actual: " + detailStatus () + ")"))
            assertUi (Directory.GetDirectories(destination).Length = 1) (label "no-saves export creates no empty snapshot")

            showSettings ()
            let initial = backups.GetStorageSummary()
            let settingsSummary () = text "settings-backup-summary"
            let settingsStatus () = text "settings-backup-status"
            let keep = "settings-backup-keep"
            let prune = "settings-prune-backups"
            settleProfile (fun () -> initial.UnverifiedCount > 0 && settingsSummary () = summaryText initial)
                (label "Settings loads verified and unverified storage totals")
            assertUi ((textBoxByName keep).Text = "1") (label "Settings defaults to keeping one backup")
            for invalid in [ "-1"; "abc"; "21" ] do
                editBox keep invalid
                pump ()
                click (buttonByName prune)
                assertUi ((textBoxByName keep).Text = invalid &&
                          text "settings-backup-keep-error" = t "settings.validation.backupKeepLatest" &&
                          not (buttonByName prune).IsEnabled && Dialogs.activeConfirmDialog.IsNone &&
                          Directory.Exists(olderPath) && backups.GetStorageSummary() = initial)
                    (label ("invalid retention stays editable and cannot prune: " + invalid))
            editBox keep "20"
            pump ()
            click (buttonByName prune)
            settleProfile (fun () -> settingsStatus () = t "backup.pruneNothing")
                (label "prune reports an empty preview")
            editBox keep "1"
            pump ()
            let preview = backups.PreviewPrune(1)
            click (buttonByName prune)
            let dialog = waitConfirmDialog ()
            let prompt = Fmt.fmt3 (t "backup.confirmPrune") preview.Targets.Count (Services.backupSize preview.TotalBytes) 1
            let target = preview.Targets.[0]
            let date = target.CreatedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)
            let date = if target.IsApproximateDate then Fmt.fmt1 (t "backup.dateApprox") date else date
            let name = library.GetWork(workno).WorkName
            let detail = Fmt.fmt4 (t "backup.confirmPruneItem") (workno + " · " + name) date (olderId.Substring(0, 8)) (Services.backupSize target.SizeBytes)
            let scroll = dialog.GetLogicalDescendants() |> Seq.pick (function
                | :? ScrollViewer as control when control.Name = "confirm-details-scroll" -> Some control
                | _ -> None)
            let lines =
                (scroll.Content :?> StackPanel).Children |> Seq.choose (function
                    | :? TextBlock as item when item.Name = "confirm-detail-item" -> Some item.Text
                    | _ -> None) |> Seq.toList
            assertUi (preview.Targets.Count = 1 && dialog.Title = t "backup.confirmPruneTitle" &&
                      target.BackupId = olderId && (textOf dialog).Contains(prompt) &&
                      scroll.MaxHeight = 180.0 && lines = [detail]) (label "prune confirmation describes the exact preview")
            clickConfirmDialogButton dialog "confirm-cancel"
            pump ()
            assertUi (Directory.Exists(olderPath) && backups.GetStorageSummary() = initial)
                (label "cancelling prune preserves all backups")
            confirm "confirm-yes" prune "backup.confirmPruneTitle"
            settleProfile (fun () ->
                let expected = Fmt.fmt2 (t "backup.pruned") 1 (Services.backupSize preview.TotalBytes)
                settingsStatus () = expected && settingsSummary () = summaryText (backups.GetStorageSummary()))
                (label "prune reports reclaimed space and refreshes storage summary")
            assertUi (not (Directory.Exists(olderPath)) && Directory.Exists(unverifiedPath) &&
                      (backups.ListBackupsForWork workno |> Seq.exists (fun b -> b.BackupId = safetyId)))
                (label "prune keeps newest verified and unverified backups")
            click (buttonByName "settings-backup-refresh")
            settleProfile (fun () -> settingsSummary () = summaryText (backups.GetStorageSummary()))
                (label "Settings can refresh backup storage")
            assertUi (window.Bounds.Width = 960. &&
                      List.forall fits [ keep; prune; "settings-backup-refresh"; "settings-backup-summary"; "settings-backup-status" ] &&
                      (byName "settings-backup-status" :?> TextBlock).TextWrapping = Avalonia.Media.TextWrapping.Wrap)
                (label "Settings controls and wrapping status fit at 960px")
    finally
        Views.DetailView.FolderPickerOverride <- detailPicker
        Views.SettingsView.FolderPickerOverride <- settingsPicker
        Dialogs.pickFolderOverride <- dialogPicker
        window.Width <- originalWidth
        Localization.globalI18n.Load(originalLocale, Path.GetFullPath "locales")

checkBackupUi ()

let checkR8Ui () =
    let originalLocale = Localization.globalI18n.Locale
    let originalWidth = window.Width
    let settingsPicker = Views.SettingsView.FolderPickerOverride
    let originalHttp = offlineHttpOverride
    let svc = Services.get ()
    let t = Localization.t
    let exists name =
        descendants () |> List.exists (function :? Control as c -> c.Name = name | _ -> false)
    let fits name =
        let control = byName name
        match control.TranslatePoint(Point(0., 0.), window) |> Option.ofNullable with
        | Some p ->
            p.X >= 0. && control.Bounds.Width > 0. &&
            p.X + control.Bounds.Width <= window.ClientSize.Width + 1.
        | None -> false
    try
        window.Width <- 960.
        for locale in [ "ja"; "zh-TW" ] do
            let label = ( + ) ("R8 " + locale + " ")
            Localization.globalI18n.Load(locale, Path.GetFullPath "locales")
            let suffix = if locale = "ja" then "ja" else "zh"
            let acctA = "r8-acct-a-" + suffix
            let acctB = "r8-acct-b-" + suffix
            let nestWorkno = if locale = "ja" then "RJ820101" else "RJ820201"
            let localWorkno = if locale = "ja" then "RJ820102" else "RJ820202"
            let scanRoot = Directory.CreateDirectory(Path.Combine(root, "r8-scan-" + suffix)).FullName
            let emptyRoot = Directory.CreateDirectory(Path.Combine(root, "r8-empty-" + suffix)).FullName
            let localWorkDir = Directory.CreateDirectory(Path.Combine(scanRoot, localWorkno + " - Local Sample")).FullName
            let keepFile = Path.Combine(localWorkDir, "keep.txt")
            File.WriteAllText(keepFile, "do-not-delete")

            svc.Auth.ApplyAccountLoginAsync("sid-a-" + suffix, acctA, "Alpha " + suffix).GetAwaiter().GetResult() |> ignore
            svc.Auth.ApplyAccountLoginAsync("sid-b-" + suffix, acctB, "Beta " + suffix).GetAwaiter().GetResult() |> ignore
            svc.Auth.SetActiveAccount(acctA) |> ignore
            db.SetAccountNeedsRelogin(acctB, true)
            db.SetAccountLastSynced(acctA, DateTimeOffset(2026, 12, 4, 10, 30, 0, TimeSpan.Zero))
            svc.Auth.RestoreAsync().GetAwaiter().GetResult()
            // Restore clears needs_relogin when cred exists, so expire acctB explicitly via generation-fenced invalidation.
            let mutable bSnap: AccountSessionSnapshot = null
            if svc.Auth.TryGetAccountSession(acctB, &bSnap) && not (isNull bSnap) then
                svc.Auth.InvalidateAccountSessionAsync(acctB, bSnap.Generation).GetAwaiter().GetResult()
            db.CommitAccountPurchases(
                acctA,
                [ WorkItem(Workno = nestWorkno, WorkName = "Alpha Owned " + suffix, MakerName = "Alpha Circle", WorkType = "RPG", SiteId = "maniax", SourceKind = WorkSourceKind.Nest) ],
                readOnlyDict [ nestWorkno, "2026-12-01" ],
                DateTimeOffset(2026, 12, 4, 10, 30, 0, TimeSpan.Zero)) |> ignore
            library.Reload()

            // SettingsView: linked accounts, active/expired badges, switch active, local folder import (non-empty + empty), remove with cancel/accept, 960px fit.
            let mutable serveHydrated = false
            offlineHttpOverride <- fun req ->
                let url = req.RequestUri.ToString()
                if url.Contains(localWorkno) then
                    if serveHydrated then
                        Some (new HttpResponseMessage(HttpStatusCode.OK, Content = new StringContent("""[{"work_name":"Refreshed Title","maker_name":"Online Maker","work_type":"RPG","site_id":"maniax"}]""", System.Text.Encoding.UTF8, "application/json")))
                    else
                        Some (new HttpResponseMessage(HttpStatusCode.NotFound))
                else None

            showSettings ()
            settleProfile (fun () -> exists ("account-remove-" + acctA) && exists ("account-activate-" + acctB))
                (label "Settings renders linked accounts")
            let settingsAllText = textOf window
            assertUi (settingsAllText.Contains("Alpha " + suffix) && settingsAllText.Contains(t "accounts.activeBadge") &&
                      settingsAllText.Contains(t "accounts.expiredBadge") && settingsAllText.Contains(t "accounts.lastSynced" |> fun s -> s.Split('{').[0]))
                (label "Settings displays account names, active/expired badges, and last-synced label")
            assertUi (window.Bounds.Width = 960. && fits "settings-add-account" && fits "settings-sync-all" && fits "settings-import-local")
                (label "Settings R8 controls fit at 960px")

            click (buttonByName ("account-activate-" + acctB))
            settleProfile (fun () -> svc.Auth.ActiveAccountId = acctB)
                (label "Settings Set Active button switches active account off-UI")
            svc.Auth.SetActiveAccount(acctA) |> ignore
            pump ()

            // DownloadsView partial expiry shows accountExpiredPartial (NOT queuePaused) while acctA is still authenticated.
            window.Content <- Views.DownloadsView.view ()
            pump ()
            let dlText = textOf window
            assertUi (dlText.Contains(t "auth.accountExpiredPartial") && not (dlText.Contains(t "auth.queuePaused")))
                (label "DownloadsView shows partial-expiry notice instead of global queue-paused while another account is healthy")

            // Return to SettingsView for Sync All partial failure reporting and local import checks.
            showSettings ()
            settleProfile (fun () -> exists "settings-sync-all") (label "Settings returns for Sync All check")
            let prevHttp = offlineHttpOverride
            offlineHttpOverride <- fun req ->
                if req.RequestUri.ToString().Contains("/nest/purchases") then
                    Some (new HttpResponseMessage(HttpStatusCode.InternalServerError))
                else prevHttp req
            click (buttonByName "settings-sync-all")
            settleProfile (fun () -> (textOf window).Contains(t "accounts.syncAllFailed"))
                (label "Settings Sync All reports failure when all accounts fail")
            offlineHttpOverride <- prevHttp

            // Local import via folder picker (empty folder first -> noneFound, then scanRoot -> summary + work imported).
            Views.SettingsView.FolderPickerOverride <- Some (fun _ _ -> Task.FromResult(Some emptyRoot))
            click (buttonByName "settings-import-local")
            settleProfile (fun () -> (textOf window).Contains(t "localImport.noneFound"))
                (label "Settings local import reports noneFound on empty folder")

            Views.SettingsView.FolderPickerOverride <- Some (fun _ _ -> Task.FromResult(Some scanRoot))
            click (buttonByName "settings-import-local")
            settleProfile (fun () -> library.GetWork(localWorkno) <> null && (textOf window).Contains(String.Format(t "localImport.summary", 1, 0, 1, 0)))
                (label "Settings local import scans folder off-UI and shows localized summary")

            // LibraryView: Account/Source filter in Advanced Filters.
            let libState = Views.LibraryView.createState ()
            window.Content <- Views.LibraryView.viewWithNavigation libState (ref UiAsync.emptyNavigationFlush) ignore ignore
            pump ()
            let advBtn = buttons () |> List.find (fun b -> string b.Content = Fmt.fmt1 (t "library.filters.count") 0)
            click advBtn
            settleProfile (fun () -> exists "library-account-filter")
                (label "Library advanced filters expose account/source ComboBox")
            let acctCombo = byName "library-account-filter" :?> ComboBox
            let choices = acctCombo.ItemsSource |> Seq.cast<obj> |> Seq.toList
            let localIdx = choices |> List.findIndex (fun c -> c.ToString() = t "library.filter.localOnly")
            acctCombo.SelectedIndex <- localIdx
            pump ()
            assertUi (libState.AccountFilter = Some LibraryService.LocalOnlyAccountFilter &&
                      (textOf window).Contains("Local Sample") && not ((textOf window).Contains("Alpha Owned " + suffix)))
                (label "Library local-only filter shows unmanaged local work and hides Nest work")
            let alphaIdx = choices |> List.findIndex (fun c -> c.ToString() = "Alpha " + suffix)
            acctCombo.SelectedIndex <- alphaIdx
            pump ()
            assertUi (libState.AccountFilter = Some acctA &&
                      (textOf window).Contains("Alpha Owned " + suffix) && not ((textOf window).Contains("Local Sample")))
                (label "Library account filter shows only works owned by selected account")
            let resetBtn = buttons () |> List.find (fun b -> string b.Content = t "library.filters.reset")
            click resetBtn
            assertUi (libState.AccountFilter.IsNone)
                (label "Library reset filters clears account/source filter")

            // DetailView: Nest work shows owning account; unmanaged local work hides Download/Update, refreshes metadata, and removes DB-only on confirm.
            showDetail nestWorkno ignore
            assertUi ((textOf window).Contains("Alpha " + suffix) && not (exists "detail-remove-local") && not (exists "detail-refresh-metadata"))
                (label "Detail shows owning account for Nest work and omits unmanaged-local actions")

            let mutable wentBack = false
            showDetail localWorkno (fun () -> wentBack <- true)
            let localDetailText = textOf window
            assertUi (localDetailText.Contains(t "detail.sourceLocal") &&
                      exists "detail-refresh-metadata" && exists "detail-remove-local" &&
                      not (buttons () |> List.exists (fun b -> string b.Content = t "detail.download" || string b.Content = t "detail.update")))
                (label "Detail shows Local source, exposes refresh/remove actions, and hides Download/Update for unmanaged local work")
            assertUi (fits "detail-refresh-metadata" && fits "detail-remove-local")
                (label "Detail R8 buttons fit at 960px")

            serveHydrated <- true
            click (buttonByName "detail-refresh-metadata")
            settleProfile (fun () ->
                let w = library.GetWork(localWorkno)
                w <> null && w.WorkName = "Refreshed Title" && (textOf window).Contains(t "detail.metadataRefreshed"))
                (label "Detail refresh metadata hydrates unmanaged local work from product.json")

            // Remove from library: cancel preserves work, confirm removes DB row only and leaves disk files intact + navigates back.
            click (buttonByName "detail-remove-local")
            let cancelDlg = waitConfirmDialog ()
            assertUi (cancelDlg.Title = t "detail.confirmRemoveLocalTitle")
                (label "Detail remove-local opens localized confirmation dialog")
            clickConfirmDialogButton cancelDlg "confirm-cancel"
            pump ()
            assertUi (library.GetWork(localWorkno) <> null && not wentBack && File.Exists(keepFile))
                (label "Cancelling remove-local keeps DB row and disk files")

            click (buttonByName "detail-remove-local")
            let acceptDlg = waitConfirmDialog ()
            clickConfirmDialogButton acceptDlg "confirm-yes"
            settleProfile (fun () -> wentBack && library.GetWork(localWorkno) = null && File.Exists(keepFile))
                (label "Confirming remove-local deletes DB entry, keeps files on disk, and navigates back")

            // SettingsView: remove account with confirmation (cancel keeps acctA, confirm removes acctA & acctB cleanly).
            showSettings ()
            settleProfile (fun () -> exists ("account-remove-" + acctA)) (label "Settings shows account remove button")
            click (buttonByName ("account-remove-" + acctA))
            let acctCancel = waitConfirmDialog ()
            assertUi (acctCancel.Title = t "accounts.confirmRemoveTitle")
                (label "Account removal opens localized confirmation dialog")
            clickConfirmDialogButton acctCancel "confirm-cancel"
            pump ()
            assertUi (svc.Auth.Accounts |> Seq.exists (fun a -> a.AccountId = acctA))
                (label "Cancelling account removal preserves account")
            click (buttonByName ("account-remove-" + acctA))
            let acctConfirm = waitConfirmDialog ()
            clickConfirmDialogButton acctConfirm "confirm-yes"
            settleProfile (fun () -> not (svc.Auth.Accounts |> Seq.exists (fun a -> a.AccountId = acctA)))
                (label "Confirming account removal removes account and reloads")
            svc.Auth.RemoveAccountAsync(acctB).GetAwaiter().GetResult()
            library.Reload()
    finally
        offlineHttpOverride <- originalHttp
        Views.SettingsView.FolderPickerOverride <- settingsPicker
        window.Width <- originalWidth
        Localization.globalI18n.Load(originalLocale, Path.GetFullPath "locales")

checkR8Ui ()

let checkR9Ui () =
    let svc = Services.get ()
    let originalLocale = settings.Current.UiLocale
    let originalWidth = window.Width
    let originalHttp = offlineHttpOverride
    let shell = svc.Shell :?> RecordingShell
    let t key = Localization.t key
    let r9Root = Path.Combine(root, "r9-ui")
    Directory.CreateDirectory r9Root |> ignore

    let fits name =
        let ctrl = window.GetLogicalDescendants() |> Seq.choose (function :? Control as c when c.Name = name -> Some c | _ -> None) |> Seq.tryHead
        match ctrl with
        | Some c -> c.Bounds.Width > 0.0 && c.Bounds.Width <= 960.0
        | None -> false
    let exists name =
        window.GetLogicalDescendants() |> Seq.exists (function :? Control as c -> c.Name = name | _ -> false)
    let buttonByName name =
        buttons () |> List.find (fun b -> b.Name = name)
    let checkBoxByName name =
        window.GetLogicalDescendants() |> Seq.choose (function :? CheckBox as c when c.Name = name -> Some c | _ -> None) |> Seq.head
    let textByName name =
        window.GetLogicalDescendants() |> Seq.choose (function :? TextBlock as tb when tb.Name = name -> Some tb.Text | _ -> None) |> Seq.tryHead |> Option.defaultValue ""
    let waitConfirmDialog () =
        let mutable tries = 0
        while Dialogs.activeConfirmDialog.IsNone && tries < 40 do
            pump (); tries <- tries + 1
        match Dialogs.activeConfirmDialog with
        | Some d -> d
        | None -> failwith "Expected active confirm dialog"
    let clickConfirmDialogButton (dlg: Window) (name: string) =
        let btn = dlg.GetLogicalDescendants() |> Seq.choose (function :? Button as b when b.Name = name -> Some b | _ -> None) |> Seq.head
        click btn
    let settle predicate msg =
        let mutable tries = 0
        while not (predicate ()) && tries < 50 do
            pump (); tries <- tries + 1
        assertUi (predicate ()) msg

    try
        window.Width <- 960.0
        for localeCode in [ "ja"; "zh-TW" ] do
            let label msg = "R9 " + localeCode + " " + msg
            Localization.globalI18n.Load(localeCode, Path.GetFullPath "locales")
            settings.Update(fun s -> s.UiLocale <- localeCode; s.CheckAppUpdates <- true; s.EnableDirectGamepad <- false)
            svc.Revisions.ClearCache()

            // 1) DetailView changelog (collapsed by default, loads revisions, handles empty & unavailable, hidden for local)
            let cleanInstall = Path.Combine(r9Root, "clean-" + localeCode)
            Directory.CreateDirectory cleanInstall |> ignore
            File.WriteAllText(Path.Combine(cleanInstall, "Game.exe"), "bin")
            let modInstall = Path.Combine(r9Root, "mod-" + localeCode)
            Directory.CreateDirectory(Path.Combine(modInstall, "BepInEx")) |> ignore
            File.WriteAllText(Path.Combine(modInstall, "winhttp.dll"), "proxy")

            let revWorkno = if localeCode = "ja" then "RJ990101" else "RJ990201"
            let cleanWorkno = if localeCode = "ja" then "RJ990102" else "RJ990202"
            let localWorkno = if localeCode = "ja" then "RJ990103" else "RJ990203"
            db.UpsertWorks [
                WorkItem(Workno = revWorkno, WorkName = "Modded Game " + localeCode, MakerName = "Circle", WorkType = "RPG", SiteId = "maniax",
                         IsDownloaded = true, InstallPath = modInstall, LocalUpdateDate = "2025-01-01", UpdateDate = "2026-06-01")
                WorkItem(Workno = cleanWorkno, WorkName = "Clean Game " + localeCode, MakerName = "Circle", WorkType = "RPG", SiteId = "maniax",
                         IsDownloaded = true, InstallPath = cleanInstall, LocalUpdateDate = "2025-01-01", UpdateDate = "2026-06-01")
                WorkItem(Workno = localWorkno, WorkName = "Local Game " + localeCode, MakerName = "Circle", WorkType = "RPG", SourceKind = WorkSourceKind.Local,
                         IsDownloaded = true, InstallPath = cleanInstall)
            ]
            library.Reload()

            let mutable revResponse = """[{"date":"2026-06-01","version":"1.4","comment":"Added gallery"},{"date":"2026-05-01","comment":"Bug fixes"}]"""
            let mutable revCode = HttpStatusCode.OK
            offlineHttpOverride <- fun req ->
                if req.RequestUri.AbsolutePath.EndsWith("/product/revision/ajax", StringComparison.Ordinal) then
                    Some (new HttpResponseMessage(revCode, Content = new StringContent(revResponse, System.Text.Encoding.UTF8, "application/json")))
                else None

            // Local work omits changelog card
            window.Content <- Views.DetailView.view localWorkno ignore
            pump ()
            assertUi (not (exists "detail-changelog-toggle")) (label "Detail omits changelog card for unmanaged local work")

            // Nest work starts collapsed, loads entries on expand, fits 960px
            window.Content <- Views.DetailView.view revWorkno ignore
            pump ()
            assertUi (exists "detail-changelog-toggle" && not (exists "detail-changelog-list"))
                (label "Detail changelog starts collapsed")
            click (buttonByName "detail-changelog-toggle")
            settle (fun () -> exists "detail-changelog-list" && (textOf window).Contains("Added gallery") && (textOf window).Contains("1.4"))
                (label "Detail changelog loads and formats revision entries off-UI")
            assertUi (fits "detail-changelog-toggle" && fits "detail-changelog-list")
                (label "Detail changelog controls fit at 960px")

            // Refresh with empty history -> Empty label; with 500 -> Unavailable label
            revResponse <- "[]"
            click (buttonByName "detail-changelog-refresh")
            settle (fun () -> textByName "detail-changelog-status" = t "detail.changelogEmpty")
                (label "Detail changelog shows localized empty state")
            revCode <- HttpStatusCode.InternalServerError
            click (buttonByName "detail-changelog-refresh")
            settle (fun () -> textByName "detail-changelog-status" = t "detail.changelogUnavailable")
                (label "Detail changelog shows localized unavailable state on error")

            // 2) Patch-conflict preflight on DetailView Update: modded work prompts confirm, cancel skips queue, accept enqueues
            svc.Downloads.PauseForAuth()
            let wasQueued before = svc.Downloads.UpNext |> Seq.exists (fun j -> j.Workno = before)
            click (buttonByName "detail-update")
            let modDlg = waitConfirmDialog ()
            let modDlgText = textOf modDlg
            assertUi (modDlg.Title = t "update.conflictTitle" && modDlgText.Contains("BepInEx") && modDlgText.Contains("winhttp.dll"))
                (label "Detail Update opens mod-conflict confirmation listing BepInEx and winhttp.dll")
            assertUi (XYFocus.GetNavigationModes(modDlg) = XYFocusNavigationModes.Enabled)
                (label "Confirm dialog enables XYFocus navigation")
            clickConfirmDialogButton modDlg "confirm-cancel"
            pump ()
            assertUi (not (wasQueued revWorkno)) (label "Cancelling mod-conflict dialog does not enqueue update")

            click (buttonByName "detail-update")
            let modDlgAccept = waitConfirmDialog ()
            clickConfirmDialogButton modDlgAccept "confirm-yes"
            settle (fun () -> wasQueued revWorkno) (label "Confirming mod-conflict dialog enqueues update")

            // Clean installed work queues immediately with no modal dialog
            window.Content <- Views.DetailView.view cleanWorkno ignore
            pump ()
            click (buttonByName "detail-update")
            settle (fun () -> wasQueued cleanWorkno && Dialogs.activeConfirmDialog.IsNone)
                (label "Clean install queues update without mod-conflict modal")

            // 3) SettingsView: Input (Direct Gamepad) + App Updates card (version, toggle, manual check, 960px fit)
            let mockTag = if localeCode = "ja" then "v9.9.1" else "v9.9.2"
            let mutable ghPayload = "{\"tag_name\":\"" + mockTag + "\",\"html_url\":\"https://github.com/phillui-37/dlsite-client/releases/tag/" + mockTag + "\",\"name\":\"" + mockTag + "\",\"draft\":false,\"prerelease\":false}"
            offlineHttpOverride <- fun req ->
                if req.RequestUri.Host.Contains("github.com") then
                    Some (new HttpResponseMessage(HttpStatusCode.OK, Content = new StringContent(ghPayload, System.Text.Encoding.UTF8, "application/json")))
                else None

            window.Content <- Views.SettingsView.view ()
            pump ()
            assertUi (exists "settings-direct-gamepad" && exists "settings-check-app-updates" && exists "settings-check-updates-now")
                (label "Settings renders input and app-update controls")
            assertUi (fits "settings-direct-gamepad" && fits "settings-check-updates-now")
                (label "Settings R9 controls fit at 960px")
            let gpCheck = checkBoxByName "settings-direct-gamepad"
            assertUi (gpCheck.IsChecked = Nullable false) (label "Direct gamepad defaults to disabled")
            gpCheck.IsChecked <- Nullable true
            pump ()
            settle (fun () -> settings.Current.EnableDirectGamepad) (label "Toggling direct gamepad persists immediately")
            gpCheck.IsChecked <- Nullable false
            pump ()

            click (buttonByName "settings-check-updates-now")
            settle (fun () -> exists "settings-open-release" && (textByName "settings-app-update-status").Contains(mockTag))
                (label "Manual app update check surfaces available release and Open Release button")

            // 4) MainView: App update banner display + dismiss, plus keyboard/gamepad shell navigation
            let shellHandlers = ref Views.MainView.emptyShellHandlers
            let navFlush = ref UiAsync.emptyNavigationFlush
            window.Content <- Views.MainView.viewWithShell navFlush shellHandlers
            GamepadNavigation.enableXYFocus window
            use keySub = GamepadNavigation.attachKeyboardShortcuts window (fun () -> shellHandlers.Value.OnBack ()) (fun d -> shellHandlers.Value.OnSwitchTab d)
            pump ()
            assertUi (exists "app-update-banner" && exists "app-update-dismiss" && exists "app-update-open")
                (label "MainView renders dismissible app-update banner when newer release found")
            // Judge R2: updating from mockTag -> newerTag refreshes banner text and dismisses the new tag
            let newerTag = if localeCode = "ja" then "v9.9.3" else "v9.9.4"
            ghPayload <- "{\"tag_name\":\"" + newerTag + "\",\"html_url\":\"https://github.com/phillui-37/dlsite-client/releases/tag/" + newerTag + "\",\"name\":\"" + newerTag + "\",\"draft\":false,\"prerelease\":false}"
            let refreshTask = svc.AppUpdates.CheckForUpdatesAsync(true)
            settle (fun () -> refreshTask.IsCompleted && (textByName "app-update-banner-text").Contains(newerTag))
                (label "MainView banner refreshes text when newer release supersedes existing banner")
            click (buttonByName "app-update-dismiss")
            settle (fun () -> not (exists "app-update-banner") && svc.AppUpdates.DismissedVersion = newerTag)
                (label "Dismissing refreshed banner records newer tag and hides banner")

            // Gamepad NextTab / PrevTab switches Library -> Downloads -> Settings -> Library
            assertUi (GamepadNavigation.dispatchAction window GamepadAction.NextTab (fun () -> shellHandlers.Value.OnBack ()) (fun d -> shellHandlers.Value.OnSwitchTab d))
                (label "Gamepad NextTab action switches page")
            pump ()
            assertUi ((textOf window).Contains(t "downloads.resumeAll")) (label "Gamepad NextTab moved from Library to Downloads")
            assertUi (GamepadNavigation.dispatchAction window GamepadAction.NextTab (fun () -> shellHandlers.Value.OnBack ()) (fun d -> shellHandlers.Value.OnSwitchTab d))
                (label "Gamepad second NextTab switches to Settings")
            pump ()
            assertUi (exists "settings-app-version") (label "Gamepad NextTab moved from Downloads to Settings")
            // Judge R2: Back while focused on a Settings control moves focus explicitly to nav-settings and reports handled
            let settingsBtn = buttonByName "settings-check-updates-now"
            settingsBtn.Focus() |> ignore
            pump ()
            assertUi (GamepadNavigation.dispatchAction window GamepadAction.Cancel (fun () -> shellHandlers.Value.OnBack ()) (fun d -> shellHandlers.Value.OnSwitchTab d))
                (label "Gamepad Cancel from Settings content moves focus to nav rail and marks handled")
            pump ()
            assertUi (window.FocusManager.GetFocusedElement() |> function :? Control as c -> c.Name = "nav-settings" | _ -> false)
                (label "Gamepad Cancel focused nav-settings button explicitly")
            assertUi (GamepadNavigation.dispatchAction window GamepadAction.NextTab (fun () -> shellHandlers.Value.OnBack ()) (fun d -> shellHandlers.Value.OnSwitchTab d))
                (label "Gamepad third NextTab wraps back to Library")
            pump ()
            assertUi (exists "nav-library") (label "Gamepad NextTab wrapped back to Library")

            // Ctrl+PageDown keyboard shortcut switches tabs; Detail Back via Gamepad Cancel / Escape returns to Library
            let tabKey = KeyEventArgs(RoutedEvent = InputElement.KeyDownEvent, Key = Key.PageDown, KeyModifiers = KeyModifiers.Control, Source = window)
            window.RaiseEvent(tabKey)
            pump ()
            assertUi (tabKey.Handled && (textOf window).Contains(t "downloads.resumeAll"))
                (label "Ctrl+PageDown switches from Library to Downloads")
            let tabBack = KeyEventArgs(RoutedEvent = InputElement.KeyDownEvent, Key = Key.PageUp, KeyModifiers = KeyModifiers.Control, Source = window)
            window.RaiseEvent(tabBack)
            pump ()

            // Open Detail via deep-link on a non-downloaded work (no launch monitor lease) and return via Gamepad Cancel
            let navWorkno = if localeCode = "ja" then "RJ990104" else "RJ990204"
            db.UpsertWorks [
                WorkItem(Workno = navWorkno, WorkName = "Nav Detail " + localeCode, MakerName = "Circle", WorkType = "RPG", SiteId = "maniax", IsDownloaded = false)
            ]
            library.Reload()
            Services.pendingPlayWorkno <- Some navWorkno
            window.Content <- Views.MainView.viewWithShell navFlush shellHandlers
            pump ()
            assertUi (exists "detail-back") (label "MainView opened Detail page for gamepad Back test")
            assertUi (GamepadNavigation.dispatchAction window GamepadAction.Cancel (fun () -> shellHandlers.Value.OnBack ()) (fun d -> shellHandlers.Value.OnSwitchTab d))
                (label "Gamepad Cancel returns from Detail to Library")
            pump ()
            assertUi (not (exists "detail-back")) (label "MainView returned from Detail to Library on Cancel")
            let _ = shell
            ()
    finally
        offlineHttpOverride <- originalHttp
        window.Width <- originalWidth
        Localization.globalI18n.Load(originalLocale, Path.GetFullPath "locales")
        settings.Update(fun s -> s.UiLocale <- originalLocale; s.EnableDirectGamepad <- false; s.CheckAppUpdates <- true)

checkR9Ui ()

let checkLiveLoggingSwitch () =
    let dir1 = Path.Combine(root, "live-log-1")
    let dir2 = Path.Combine(root, "live-log-2")
    use sink = new Services.SwitchableFileLogSink()
    sink.Configure(dir1, "Information")
    use serilogLogger =
        Serilog.LoggerConfiguration()
            .MinimumLevel.ControlledBy(sink.LevelSwitch)
            .WriteTo.Sink(sink)
            .CreateLogger()
    let sc = Microsoft.Extensions.DependencyInjection.ServiceCollection()
    Microsoft.Extensions.DependencyInjection.LoggingServiceCollectionExtensions.AddLogging(
        sc,
        Action<Microsoft.Extensions.Logging.ILoggingBuilder>(fun b ->
            Microsoft.Extensions.Logging.LoggingBuilderExtensions.ClearProviders(b) |> ignore
            Microsoft.Extensions.Logging.LoggingBuilderExtensions.SetMinimumLevel(b, Microsoft.Extensions.Logging.LogLevel.Trace) |> ignore
            Serilog.SerilogLoggingBuilderExtensions.AddSerilog(b, serilogLogger, dispose = false) |> ignore)) |> ignore
    use sp = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(sc)
    let logger = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<Microsoft.Extensions.Logging.ILogger<LibraryService>>(sp)
    Microsoft.Extensions.Logging.LoggerExtensions.LogInformation(logger, "before-switch-info")
    Microsoft.Extensions.Logging.LoggerExtensions.LogDebug(logger, "before-switch-debug-filtered")
    sink.Configure(dir2, "Verbose")
    Microsoft.Extensions.Logging.LoggerExtensions.LogTrace(logger, "after-switch-trace")
    Microsoft.Extensions.Logging.LoggerExtensions.LogDebug(logger, "after-switch-debug")
    Microsoft.Extensions.Logging.LoggerExtensions.LogInformation(logger, "after-switch-info")
    (sink :> IDisposable).Dispose()
    let dir1Files = Directory.GetFiles(dir1, "dlsite-client-*.log")
    let dir2Files = Directory.GetFiles(dir2, "dlsite-client-*.log")
    assertUi (dir1Files.Length = 1 && dir2Files.Length = 1) "Live log switch writes separate files to old and new log folders"
    let log1 = File.ReadAllText(dir1Files.[0])
    let log2 = File.ReadAllText(dir2Files.[0])
    assertUi (log1.Contains("before-switch-info") && not (log1.Contains("before-switch-debug-filtered")) && not (log1.Contains("after-switch-info")))
        "Old log directory keeps only pre-switch Information entries and stops receiving after switch"
    assertUi (log2.Contains("after-switch-trace") && log2.Contains("after-switch-debug") && log2.Contains("after-switch-info"))
        "Already-resolved ILogger immediately writes Verbose/Debug/Information to newly selected log directory"
    Directory.Delete(dir1, true)
    Directory.Delete(dir2, true)

checkLiveLoggingSwitch ()

let checkDiscreteGpuUi () =
    let localeDir = Path.GetFullPath "locales"
    let originalLocale = Localization.globalI18n.Locale
    try
        for locale in [ "ja"; "zh-TW" ] do
            Localization.globalI18n.Load(locale, localeDir)
            let readyNv = DiscreteGpuInfo(DiscreteGpuStatus.ReadyNvidia, GpuVendor.Nvidia, "0000:01:00.0", "10de", "25a0", "nvidia", "endeavouros", "EndeavourOS", null, false)
            let readyMsg, readyWarn = Localization.gpuStatusMessage readyNv
            assertUi (not readyWarn && readyMsg.Contains("nvidia")) ("ADR-037 " + locale + " ready NVIDIA message formats driver")

            let missingCmd = DiscreteGpuInfo(DiscreteGpuStatus.DriverMissing, GpuVendor.Nvidia, "0000:01:00.0", "10de", "25a0", "nouveau", "endeavouros", "EndeavourOS", "nvidia-inst", false)
            let cmdMsg, cmdWarn = Localization.gpuStatusMessage missingCmd
            assertUi (cmdWarn && cmdMsg.Contains("NVIDIA") && cmdMsg.Contains("EndeavourOS") && cmdMsg.Contains("nvidia-inst"))
                ("ADR-037 " + locale + " missing driver message includes vendor, distro, and command")

            let missingImm = DiscreteGpuInfo(DiscreteGpuStatus.DriverMissing, GpuVendor.Amd, "0000:03:00.0", "1002", "744c", null, "steamos", "SteamOS", null, true)
            let immMsg, immWarn = Localization.gpuStatusMessage missingImm
            assertUi (immWarn && immMsg.Contains("AMD") && immMsg.Contains("SteamOS"))
                ("ADR-037 " + locale + " immutable OS missing driver message omits package command")

        Views.SettingsView.PlatformOverride <- Some (false, true)
        window.Content <- Views.SettingsView.view ()
        pump ()
        let gpuToggle =
            descendants () |> List.pick (function :? CheckBox as cb when cb.Name = "settings-use-discrete-gpu" -> Some cb | _ -> None)
        let gpuStatus =
            descendants () |> List.pick (function :? TextBlock as tb when tb.Name = "settings-gpu-status" -> Some tb | _ -> None)
        assertUi (gpuToggle.IsChecked = Nullable true && not (String.IsNullOrWhiteSpace gpuStatus.Text))
            "ADR-037 Settings Linux card renders discrete GPU toggle (default on) and GPU status"
        gpuToggle.IsChecked <- Nullable false
        pump ()
        settleProfile (fun () -> not settings.Current.UseDiscreteGpu)
            "ADR-037 toggling UseDiscreteGpu in Settings persists immediately"
        gpuToggle.IsChecked <- Nullable true
        pump ()
        settleProfile (fun () -> settings.Current.UseDiscreteGpu)
            "ADR-037 re-enabling UseDiscreteGpu in Settings persists immediately"
    finally
        Views.SettingsView.PlatformOverride <- None
        Localization.globalI18n.Load(originalLocale, localeDir)

checkDiscreteGpuUi ()

let checkMacOsFontFallback () =
    assertUi (Program.createFontManagerOptions false "ja" |> Option.isNone) "Non-macOS ja returns None for FontManagerOptions"
    assertUi (Program.createFontManagerOptions false "zh-TW" |> Option.isNone) "Non-macOS zh-TW returns None for FontManagerOptions"

    let fallbackNames (opts: Avalonia.Media.FontManagerOptions) =
        opts.FontFallbacks
        |> Seq.map (fun fb -> fb.FontFamily.Name)
        |> Seq.toList

    match Program.createFontManagerOptions true "ja" with
    | Some opts ->
        assertUi (isNull opts.DefaultFamilyName) "macOS ja FontManagerOptions preserves default Latin family"
        assertUi (fallbackNames opts = [ "Hiragino Sans"; "PingFang TC"; "PingFang SC" ]) "macOS ja FontFallbacks prioritizes Hiragino Sans"
    | None -> assertUi false "macOS ja expected Some FontManagerOptions"

    for twLocale in [ "zh-TW"; "zh_TW"; "zh-Hant" ] do
        match Program.createFontManagerOptions true twLocale with
        | Some opts ->
            assertUi (isNull opts.DefaultFamilyName) ("macOS " + twLocale + " FontManagerOptions preserves default Latin family")
            assertUi (fallbackNames opts = [ "PingFang TC"; "Hiragino Sans"; "PingFang SC" ]) ("macOS " + twLocale + " FontFallbacks prioritizes PingFang TC")
        | None -> assertUi false ("macOS " + twLocale + " expected Some FontManagerOptions")

    match Program.createFontManagerOptions true null with
    | Some opts ->
        assertUi (fallbackNames opts = [ "Hiragino Sans"; "PingFang TC"; "PingFang SC" ]) "macOS null locale defaults to Hiragino Sans first"
    | None -> assertUi false "macOS null locale expected Some FontManagerOptions"

    let fm = Avalonia.Media.FontManager.Current
    let culture = Globalization.CultureInfo.CurrentUICulture
    let resolveChar (ch: char) (weight: Avalonia.Media.FontWeight) =
        let matched, tf = fm.TryMatchCharacter(int ch, Avalonia.Media.FontStyle.Normal, weight, Avalonia.Media.FontStretch.Normal, Avalonia.Media.FontFamily.Default, culture)
        if not matched then None
        else
            let gotGt, gt = fm.TryGetGlyphTypeface(tf)
            if gotGt then Some gt else None

    let semiBoldRa = resolveChar 'ラ' Avalonia.Media.FontWeight.SemiBold
    let boldRa = resolveChar 'ラ' Avalonia.Media.FontWeight.Bold

    if OperatingSystem.IsMacOS() then
        match semiBoldRa, boldRa with
        | Some semiGt, Some boldGt ->
            assertUi (int semiGt.Weight >= int Avalonia.Media.FontWeight.Medium) "macOS SemiBold Katakana resolves to Medium (W5) or heavier"
            assertUi (int boldGt.Weight >= int Avalonia.Media.FontWeight.SemiBold) "macOS Bold Katakana resolves to SemiBold (W6) or heavier"
            assertUi (int boldGt.Weight >= int semiGt.Weight) "macOS Bold Katakana is at least as heavy as SemiBold"
        | _ -> assertUi false "macOS SemiBold/Bold Katakana did not resolve a GlyphTypeface"

    for ch in [ 'ナ'; 'シ'; '【'; 'で'; '修' ] do
        match resolveChar ch Avalonia.Media.FontWeight.Normal with
        | Some gt ->
            assertUi (int gt.Weight < int Avalonia.Media.FontWeight.SemiBold && (gt.FontSimulations &&& Avalonia.Media.FontSimulations.Bold) = Avalonia.Media.FontSimulations.None)
                ("Normal weight probe '" + string ch + "' resolves below SemiBold without synthetic bold")
            if OperatingSystem.IsMacOS() then
                let semiWeight = semiBoldRa |> Option.map (fun s -> int s.Weight) |> Option.defaultValue (int Avalonia.Media.FontWeight.Medium)
                assertUi (int gt.Weight < semiWeight) ("macOS Normal probe '" + string ch + "' is lighter than SemiBold Katakana")
        | None ->
            if OperatingSystem.IsMacOS() then
                assertUi false ("macOS Normal probe '" + string ch + "' failed to resolve a GlyphTypeface")

checkMacOsFontFallback ()

Dialogs.setDefaultOwner None
Dialogs.pickFolderOverride <- None
window.Close()
Services.shared <- None
Views.SettingsView.flushPendingSettings().GetAwaiter().GetResult()
settings.FlushAsync().GetAwaiter().GetResult()
provider.DisposeAsync().AsTask().GetAwaiter().GetResult()
Services.closeLogging ()
Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools()
Directory.Delete(root, true)
Console.WriteLine("Library UI selection checks passed.")
