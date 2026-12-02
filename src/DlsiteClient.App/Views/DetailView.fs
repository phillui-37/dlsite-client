module DlsiteClient.App.Views.DetailView

open System
open System.IO
open System.Runtime.InteropServices
open System.Threading.Tasks
open DlsiteClient.Platform
open DlsiteClient.App.Dialogs
open Avalonia.Controls
open Avalonia.Layout
open Avalonia.Media
open Avalonia.Threading
open Avalonia.FuncUI
open Avalonia.FuncUI.DSL
open Avalonia.FuncUI.Types
open DlsiteClient.Core.Services
open DlsiteClient.Core.Models
open DlsiteClient.Core.Storage
open DlsiteClient.App.Localization
open DlsiteClient.App.Services
open DlsiteClient.App.Fmt
open DlsiteClient.App.ThumbCache
open DlsiteClient.App.UiAsync
open DlsiteClient.App.Palette

let mutable internal PlatformOverride: (bool * bool) option = None
let mutable internal FilePickerOverride: (string -> string -> Task<string option>) option = None
let mutable internal FolderPickerOverride: (string -> string -> Task<string option>) option = None

let private colorOutline = Outline
let private colorOnSurfaceVariant = InkMuted
let private colorPrimary = Clay

let private orDash (s: string) =
    if String.IsNullOrEmpty s then "-" else s

// Work-type codes must render via i18n / Nest names, never raw-only (REQUIREMENTS Library).
let private workTypeLabel (svc: AppServices) (code: string) =
    let api = svc.Library.WorkTypeDisplay code
    if not (String.Equals(api, code, StringComparison.Ordinal)) then api
    else
        let key = "workType." + code
        let loc = t key
        if loc = key then code else loc

let private fileNameOrPath (p: string) =
    if String.IsNullOrEmpty p then ""
    else
        try Path.GetFileName p
        with _ -> p

let private card (children: IView list) : IView =
    Border.create [
        Border.cornerRadius 8.0
        Border.background Surface
        Border.borderBrush colorOutline
        Border.borderThickness 1.0
        Border.padding 16.0
        Border.child (
            StackPanel.create [
                StackPanel.spacing 10.0
                StackPanel.children children
            ])
    ]
    :> IView

let private cardTitle (key: string) : IView =
    TextBlock.create [
        TextBlock.text (t key)
        TextBlock.fontSize 16.0
        TextBlock.fontWeight FontWeight.SemiBold
        TextBlock.foreground Ink
    ]
    :> IView

let private metaRow (labelKey: string) (value: string) : IView =
    DockPanel.create [
        DockPanel.minHeight 28.0
        DockPanel.children [
            TextBlock.create [
                DockPanel.dock Dock.Left
                TextBlock.width 160.0
                TextBlock.text (t labelKey)
                TextBlock.foreground colorOnSurfaceVariant
                TextBlock.verticalAlignment VerticalAlignment.Center
            ]
            TextBlock.create [
                TextBlock.text value
                TextBlock.textWrapping TextWrapping.Wrap
                TextBlock.verticalAlignment VerticalAlignment.Center
            ]
        ]
    ]
    :> IView

let internal exePicker (exes: string list) (selectedExe: IWritable<string>) (always: IWritable<bool>) onLaunch onCancel =
    StackPanel.create [
        StackPanel.spacing 6.0
        StackPanel.children [
            TextBlock.create [ TextBlock.text (t "launcher.multiExe") ]
            ComboBox.create [
                ComboBox.width 360.0
                ComboBox.horizontalAlignment HorizontalAlignment.Left
                ComboBox.dataItems exes
                ComboBox.selectedItem selectedExe.Current
                ComboBox.onSelectedItemChanged (fun o ->
                    match o with
                    | :? string as s -> selectedExe.Set s
                    | _ -> ())
            ]
            CheckBox.create [
                CheckBox.content (t "launcher.alwaysUse")
                CheckBox.isChecked always.Current
                CheckBox.onIsCheckedChanged (fun e ->
                    match e.Source with
                    | :? CheckBox as cb -> always.Set (cb.IsChecked = Nullable true)
                    | _ -> ())
            ]
            StackPanel.create [
                StackPanel.orientation Orientation.Horizontal
                StackPanel.spacing 8.0
                StackPanel.children [
                    Button.create [
                        Button.content (t "launcher.launch")
                        Button.onClick (fun _ ->
                            onLaunch selectedExe.Current always.Current)
                    ]
                    Button.create [
                        Button.content (t "launcher.cancel")
                        Button.onClick (fun _ -> onCancel ())
                    ]
                ]
            ]
        ]
    ]

let private steamMessage (result: SteamShortcutResult) =
    match result.Error with
    | SteamShortcutError.None ->
        let key = if result.ArtworkCopied then "steamShortcut.saved" else "steamShortcut.savedNoArtwork"
        String.Format(t key, result.AccountId.ToString(Globalization.CultureInfo.InvariantCulture))
    | SteamShortcutError.SteamRunning -> t "steamShortcut.steamRunning"
    | SteamShortcutError.NoSteamAccount -> t "steamShortcut.noAccount"
    | SteamShortcutError.InvalidVdf -> t "steamShortcut.invalidVdf"
    | SteamShortcutError.UnsupportedVdf -> t "steamShortcut.unsupportedVdf"
    | SteamShortcutError.Conflict -> t "steamShortcut.conflict"
    | SteamShortcutError.ClientExecutableUnavailable -> t "steamShortcut.clientUnavailable"
    | _ -> t "steamShortcut.writeFailed"

exception private MetadataSaveError of string * exn

let private detail (workno: string) (onBack: unit -> unit) (navigationFlush: NavigationFlush ref) =
    Component.create(workno, fun ctx ->
        let svc = get ()
        let work = svc.Library.GetWork workno |> Option.ofObj
        let exeChoice = ctx.useState (None: string list option)
        let selectedExe = ctx.useState ""
        let always = ctx.useState true
        let status = ctx.useState ""
        let mediaOpening = ctx.useState false
        let tick = ctx.useState 0
        let steamStatus = ctx.useState ""
        let steamPending = ctx.useState false
        let steamBusy = (ctx.useState (ref false)).Current

        let onLinux = RuntimeInformation.IsOSPlatform OSPlatform.Linux
        let onWindows = RuntimeInformation.IsOSPlatform OSPlatform.Windows
        let showWindows, showLinux = defaultArg PlatformOverride (onWindows, onLinux)
        let fromWork read = work |> Option.bind (read >> Option.ofObj) |> Option.defaultValue ""
        let notes = ctx.useState (fromWork (fun w -> w.Notes))
        let notesError = ctx.useState ""
        let playStatusError = ctx.useState ""
        let playStatusDraft = ctx.useState (None: PlayStatus option)
        let newCollection = ctx.useState ""
        let shelfDrafts = ctx.useState (Map.empty<int64, bool>)
        let collectionError = ctx.useState ""
        let collectionBusy = ctx.useState false
        let collectionWrite = (ctx.useState (ref (Task.FromResult true))).Current
        let launchArgs = ctx.useState (fromWork (fun w -> w.LaunchArgs))
        let launchEnv = ctx.useState (fromWork (fun w -> w.LaunchEnv))
        let runnerPath = ctx.useState (fromWork (fun w -> w.ProtonPath))
        let customRunner = ctx.useState false
        let useLe = ctx.useState (work |> Option.exists (fun w -> w.UseLocaleEmulator))
        let tools = ctx.useState ([]: CompatibilityTool list)
        let argsError = ctx.useState (None: LaunchProfileError option)
        let envError = ctx.useState (None: LaunchProfileError option)
        let debouncer = (ctx.useState (lazy (new FieldDebouncer(400)))).Current.Value
        let active = (ctx.useState (ref true)).Current
        let pending = (ctx.useState (ref Map.empty<string, unit -> unit>)).Current
        let queue = (ctx.useState (ref Task.CompletedTask)).Current
        let submitted = (ctx.useState (ref Map.empty<string, (unit -> unit) * Task>)).Current
        let envComparer = if showWindows then StringComparer.OrdinalIgnoreCase else StringComparer.Ordinal
        let mediaCategory = work |> Option.map (fun w -> LibraryService.ClassifyMedia w.WorkType) |> Option.defaultValue MediaFilter.Other
        let isExternalMedia = LibraryService.IsExternalMedia mediaCategory
        let mediaLabel () =
            match mediaCategory with
            | MediaFilter.Audio -> t "detail.openAudio"
            | MediaFilter.Images -> t "detail.openImages"
            | _ -> t "detail.openVideo"

        let saveError ex =
            if active.Value then
                match ex with
                | MetadataSaveError ("notes", cause) -> notesError.Set (metadataError "detail.notesSaveFailed" cause)
                | MetadataSaveError ("playStatus", cause) -> playStatusError.Set (metadataError "detail.playStatusSaveFailed" cause)
                | MetadataSaveError (_, cause) -> collectionError.Set (metadataError "collections.saveFailed" cause)
                | _ -> status.Set (t "launchProfile.saveFailed")

        let save keys =
            let writes =
                keys |> List.choose (fun key ->
                    match Map.tryFind key pending.Value, Map.tryFind key submitted.Value with
                    | Some write, Some (running, completion) when obj.ReferenceEquals(write, running) && not completion.IsFaulted -> None
                    | Some write, _ -> Some (key, write)
                    | _ -> None)
            for key in keys do debouncer.Cancel key
            if not writes.IsEmpty then
                let previous = queue.Value
                queue.Value <-
                    Task.Run(Func<Task>(fun () ->
                        task {
                            // Failed writes remain in pending for the next flush.
                            try do! previous with _ -> ()
                            for key, write in writes do
                                let deletedShelf =
                                    try
                                        write ()
                                        None
                                    with
                                    | :? CollectionNotFoundException as ex ->
                                        svc.Library.Reload()
                                        Some ex.CollectionId
                                    | ex when key = "notes" || key = "playStatus" || key.StartsWith("shelf:", StringComparison.Ordinal) ->
                                        raise (MetadataSaveError (key, ex))
                                // Complete the queue entry only after acknowledging the saved draft on the dispatcher.
                                do! Dispatcher.UIThread.InvokeAsync(Action(fun () ->
                                    if active.Value then
                                        match Map.tryFind key pending.Value with
                                        | Some current when obj.ReferenceEquals(current, write) ->
                                            pending.Value <- Map.remove key pending.Value
                                            submitted.Value <- Map.remove key submitted.Value
                                            deletedShelf |> Option.iter (fun id ->
                                                shelfDrafts.Set (Map.remove id shelfDrafts.Current)
                                                collectionError.Set "")
                                            match key with
                                            | "notes" -> notesError.Set ""
                                            | "playStatus" ->
                                                playStatusDraft.Set None
                                                playStatusError.Set ""
                                            | _ -> ()
                                        | _ -> ())).GetTask()
                        } :> Task))
                for key, write in writes do
                    submitted.Value <- Map.add key (write, queue.Value) submitted.Value
            elif Map.isEmpty pending.Value && queue.Value.IsFaulted then
                queue.Value <- Task.CompletedTask
            queue.Value

        let saveField key =
            let saved = save [ key ]
            runAsyncUnit (fun () -> saved) ignore saveError

        let schedule key write =
            pending.Value <- Map.add key write pending.Value
            debouncer.Schedule(key, fun () -> if active.Value then saveField key)

        let optionalText raw = if String.IsNullOrEmpty raw then null else raw
        let readArgs raw =
            match LaunchProfileParser.TryParseArgs raw with
            | true, _, _ -> None
            | false, _, error -> Some error
        let readEnv raw =
            match LaunchProfileParser.TryParseEnv(raw, envComparer) with
            | true, _, _ -> None
            | false, _, error -> Some error
        let edit key (draft: IWritable<string>) (error: IWritable<LaunchProfileError option>) parse persist raw =
            let raw = Option.ofObj raw |> Option.defaultValue ""
            if raw <> draft.Current then
                draft.Set raw
                debouncer.Cancel key
                pending.Value <- Map.remove key pending.Value
                let problem = parse raw
                error.Set problem
                if problem.IsNone then schedule key (fun () -> persist (optionalText raw))

        let rec flush requireValid next blocked =
            if not isExternalMedia then
                argsError.Set(readArgs launchArgs.Current)
                envError.Set(readEnv launchEnv.Current)
            let saved = save (pending.Value |> Map.toList |> List.map fst)
            runAsyncUnit (fun () -> saved)
                (fun () ->
                    if active.Value then
                        if not (Map.isEmpty pending.Value) || not (obj.ReferenceEquals(saved, queue.Value)) then
                            flush requireValid next blocked
                        elif not requireValid || (argsError.Current.IsNone && envError.Current.IsNone) then next ()
                        else blocked ()
                    else blocked ())
                (fun ex ->
                    saveError ex
                    blocked ())

        let cancelPreparation () = svc.Launcher.CancelPreparation workno

        let launch exePath always useJapan =
            flush true (fun () ->
                run
                    (fun () -> svc.Launcher.ConfirmAndLaunch(workno, exePath, always, useJapan))
                    (fun () ->
                        if active.Value then
                            exeChoice.Set None
                            status.Set ""
                            tick.Set(tick.Current + 1))
                    (fun _ -> if active.Value then status.Set "")) cancelPreparation

        let beginPlay (useJapan: bool) =
            flush true (fun () ->
                status.Set ""
                if svc.Launcher.TryBeginPreparation workno then
                    run
                        (fun () -> svc.Launcher.PrepareLaunch workno)
                        (fun d ->
                            if active.Value && d.NeedsUserChoice then
                                cancelPreparation ()
                                let list = d.Candidates |> Seq.toList
                                exeChoice.Set(Some list)
                                selectedExe.Set(match list with | h :: _ -> h | [] -> "")
                                tick.Set(tick.Current + 1)
                            elif active.Value then launch d.ExePath false useJapan)
                        (fun ex ->
                            if active.Value then
                                cancelPreparation ()
                                status.Set (errorText ex))) ignore

        let setRunner raw immediate =
            let raw = Option.ofObj raw |> Option.defaultValue ""
            runnerPath.Set raw
            schedule "runner" (fun () ->
                svc.Library.SetProtonPath(workno, if String.IsNullOrWhiteSpace raw then null else raw.Trim()))
            if immediate then saveField "runner"

        let pickRunner folder source =
            let initial = runnerPath.Current
            let title = t "detail.runner"
            runAsync
                (fun () ->
                    if folder then
                        match FolderPickerOverride with
                        | Some picker -> picker title initial
                        | None -> pickFolderAsync (Some source) title initial
                    else
                        match FilePickerOverride with
                        | Some picker -> picker title initial
                        | None -> pickFileAsync source title None)
                (fun picked ->
                    if active.Value && customRunner.Current && runnerPath.Current = initial then
                        picked |> Option.iter (fun path -> setRunner path true))
                (fun ex -> if active.Value then status.Set (errorText ex))

        let rec flushNavigation requireValid next blocked =
            let resume () =
                if active.Value then
                    if not (flushNavigation requireValid next blocked) then next ()
                else blocked ()
            if waitForWrite collectionWrite.Value resume blocked then true
            elif not (Map.isEmpty pending.Value) || not queue.Value.IsCompletedSuccessfully ||
               (requireValid && not isExternalMedia &&
                ((readArgs launchArgs.Current).IsSome || (readEnv launchEnv.Current).IsSome)) then
                flush requireValid (fun () ->
                    if not (waitForWrite collectionWrite.Value resume blocked) then next ()) blocked
                true
            else false

        let openMedia () =
            let openTarget () =
                mediaOpening.Set true
                let delayedFailure () =
                    if active.Value then status.Set (t "mediaOpen.openFailed")
                run
                    (fun () -> svc.MediaOpener.Open workno)
                    (fun result ->
                        if active.Value then
                            mediaOpening.Set false
                            status.Set ""
                        if result.HelperStillRunning then
                            runAsync
                                (fun () -> nonNull result.HelperExitCode)
                                (fun code -> if code <> 0 then delayedFailure ())
                                (fun _ -> delayedFailure ()))
                    (fun ex ->
                        if active.Value then
                            mediaOpening.Set false
                            status.Set (errorText ex))
            if not (flushNavigation false openTarget ignore) then openTarget ()

        let back () =
            if not (flushNavigation false onBack ignore) then onBack ()

        ctx.useEffect (
            (fun () ->
                let registeredFlush: NavigationFlush = flushNavigation
                navigationFlush.Value <- registeredFlush
                if not isExternalMedia then
                    argsError.Set(readArgs launchArgs.Current)
                    envError.Set(readEnv launchEnv.Current)
                if showLinux && not isExternalMedia then
                    run
                        (fun () -> svc.Launcher.DiscoverCompatibilityTools() |> Seq.toList)
                        (fun found -> if active.Value then tools.Set found)
                        (fun ex -> if active.Value then status.Set (errorText ex))
                let thumbSub =
                    subscribe (Action(fun () -> tick.Set(tick.Current + 1)))
                let changed = Action(fun () ->
                    postUi (fun () ->
                        if active.Value then
                            if not (Map.containsKey "notes" pending.Value) then
                                match svc.Library.GetWork workno |> Option.ofObj with
                                | Some stored -> notes.Set (Option.ofObj stored.Notes |> Option.defaultValue "")
                                | None -> ()
                            tick.Set(tick.Current + 1)))
                svc.Library.add_Changed changed
                svc.Launcher.add_Changed changed
                runPoolAsyncUnit
                    (fun () -> svc.Library.EnsureTagsAsync workno)
                    (fun () -> if active.Value then tick.Set(tick.Current + 1))
                    (fun _ -> ())
                match pendingPlayWorkno with
                | Some w when w = workno ->
                    pendingPlayWorkno <- None
                    match svc.Library.Works |> Seq.tryFind (fun x -> x.Workno = workno) with
                    | Some ww when ww.IsDownloaded && isExternalMedia ->
                        openMedia ()
                    | Some ww when ww.IsDownloaded ->
                        beginPlay ww.UseJapanLocale
                        tick.Set(tick.Current + 1)
                    | _ -> status.Set (t "detail.notFound")
                | _ -> ()
                { new IDisposable with
                    member _.Dispose() =
                        if obj.ReferenceEquals(navigationFlush.Value, registeredFlush) then
                            navigationFlush.Value <- emptyNavigationFlush
                        active.Value <- false
                        debouncer.Dispose()
                        pending.Value <- Map.empty
                        submitted.Value <- Map.empty
                        if not isExternalMedia then cancelPreparation ()
                        thumbSub.Dispose()
                        svc.Library.remove_Changed changed
                        svc.Launcher.remove_Changed changed }),
            [ EffectTrigger.AfterInit ])

        let _ = tick.Current

        match work with
        | None ->
            StackPanel.create [
                StackPanel.margin 16.0
                StackPanel.spacing 8.0
                StackPanel.children [
                    Button.create [ Button.content (t "common.back"); Button.onClick (fun _ -> back ()) ]
                    TextBlock.create [ TextBlock.text (t "detail.notFound") ]
                ]
            ]
        | Some w ->
            let tags = LibraryService.ParseTags(w.TagsJson) |> Seq.toList
            let launchState = svc.Launcher.GetLaunchState workno
            let starting = launchState = GameLaunchState.Preparing || launchState = GameLaunchState.Starting
            let hasSavedExe = not (String.IsNullOrEmpty w.SelectedExe)

            let headerCard =
                card [
                    DockPanel.create [
                        DockPanel.children [
                            Border.create [
                                DockPanel.dock Dock.Left
                                Border.margin (0.0, 0.0, 16.0, 0.0)
                                Border.cornerRadius 8.0
                                Border.clipToBounds true
                                Border.child (thumbView (if isNull w.ThumbUrl then "" else w.ThumbUrl) 120.0 120.0)
                            ]
                            StackPanel.create [
                                StackPanel.spacing 6.0
                                StackPanel.verticalAlignment VerticalAlignment.Center
                                StackPanel.children [
                                    TextBlock.create [
                                        TextBlock.text w.WorkName
                                        TextBlock.fontSize 22.0
                                        TextBlock.fontWeight FontWeight.Bold
                                        TextBlock.textWrapping TextWrapping.Wrap
                                    ]
                                    TextBlock.create [
                                        TextBlock.text w.MakerName
                                        TextBlock.fontSize 14.0
                                        TextBlock.foreground colorOnSurfaceVariant
                                    ]
                                    StackPanel.create [
                                        StackPanel.orientation Orientation.Horizontal
                                        StackPanel.spacing 8.0
                                        StackPanel.children [
                                            Border.create [
                                                Border.cornerRadius 10.0
                                                Border.background ClayContainer
                                                Border.padding (10.0, 3.0)
                                                Border.child (
                                                    TextBlock.create [
                                                        TextBlock.text (workTypeLabel svc w.WorkType)
                                                        TextBlock.fontSize 12.0
                                                        TextBlock.foreground colorPrimary
                                                    ])
                                            ]
                                            Border.create [
                                                Border.cornerRadius 10.0
                                                Border.background SurfaceMuted
                                                Border.padding (10.0, 3.0)
                                                Border.child (
                                                    TextBlock.create [
                                                        TextBlock.text (w.RatingText)
                                                        TextBlock.fontSize 12.0
                                                        TextBlock.foreground colorOnSurfaceVariant
                                                    ])
                                            ]
                                        ]
                                    ]
                                ]
                            ]
                        ]
                    ]
                ]

            let actionButtons : IView list =
                [ if w.IsDownloaded && isExternalMedia then
                      Button.create [
                          Button.name "detail-open-media"
                          Button.classes [ "primary" ]
                          Button.content (mediaLabel ())
                          Button.isEnabled (not mediaOpening.Current)
                          Button.minHeight 40.0
                          Button.onClick (fun _ -> openMedia ())
                      ]
                  elif w.IsDownloaded then
                      Button.create [
                          Button.classes [ "primary" ]
                          Button.content (if launchState = GameLaunchState.Running then t "launcher.running" else t "detail.play")
                          Button.isEnabled (not starting && launchState <> GameLaunchState.Running)
                          Button.background colorPrimary
                          Button.foreground Surface
                          Button.fontWeight FontWeight.SemiBold
                          Button.minHeight 40.0
                          Button.cornerRadius 6.0
                          Button.onClick (fun _ ->
                              beginPlay w.UseJapanLocale
                              tick.Set(tick.Current + 1))
                      ]
                  Button.create [
                      Button.classes (if w.IsDownloaded then [] else [ "primary" ])
                      Button.content (t "detail.download")
                      Button.minHeight 40.0
                      Button.onClick (fun _ -> svc.Downloads.Enqueue([ w ], false))
                  ]
                  if w.HasUpdate then
                      Button.create [
                          Button.content (t "library.action.update")
                          Button.minHeight 40.0
                          Button.onClick (fun _ ->
                              svc.Downloads.Enqueue([ w ], true))
                      ]
                  if w.IsDownloaded && not isExternalMedia then
                      Button.create [
                          Button.name "detail-add-to-steam"
                          Button.content (if steamPending.Current then t "steamShortcut.adding" else t "steamShortcut.add")
                          Button.isEnabled (not steamPending.Current)
                          Button.minHeight 40.0
                          Button.onClick (fun _ ->
                              if active.Value && not steamBusy.Value then
                                  steamBusy.Value <- true
                                  steamPending.Set true
                                  steamStatus.Set ""
                                  let finish message =
                                      if active.Value then
                                          steamBusy.Value <- false
                                          steamPending.Set false
                                          steamStatus.Set message
                                  run
                                      (fun () ->
                                          let cover = tryGetExportBytes w.MainImageUrl |> Option.orElseWith (fun () -> tryGetExportBytes w.ThumbUrl)
                                          svc.SteamShortcuts.AddOrUpdateShortcut(w, Option.toObj cover))
                                      (steamMessage >> finish)
                                      (fun _ -> finish (t "steamShortcut.writeFailed")))
                      ] |> View.withKey "detail-add-to-steam"
                      Button.create [
                          Button.content (t "launcher.changeExe")
                          Button.minHeight 40.0
                          Button.onClick (fun _ ->
                              let install =
                                  if isNull w.InstallPath then "" else w.InstallPath
                              run
                                  (fun () ->
                                      svc.Launcher.FindExecutables install |> Seq.toList)
                                  (fun exes ->
                                      if exes.IsEmpty then
                                          status.Set (t "launcher.noExe")
                                      else
                                          always.Set false
                                          exeChoice.Set(Some exes)
                                          selectedExe.Set(List.head exes)
                                          status.Set ""
                                      tick.Set(tick.Current + 1))
                                  (fun ex ->
                                      status.Set (errorText ex)
                                      tick.Set(tick.Current + 1)))
                      ]
                  Button.create [
                      Button.content (t "detail.openFolder")
                      Button.minHeight 40.0
                      Button.isEnabled (not (String.IsNullOrWhiteSpace w.InstallPath) && Directory.Exists w.InstallPath)
                      Button.onClick (fun _ ->
                          run
                              (fun () -> svc.Shell.OpenFolder w.InstallPath)
                              (fun () -> ())
                              (fun ex -> status.Set (errorText ex)))
                  ]
                  Button.create [
                      Button.content (t "detail.openStore")
                      Button.minHeight 40.0
                      Button.onClick (fun _ ->
                          let floor =
                              if String.IsNullOrEmpty w.SiteId then "maniax" else w.SiteId
                          let url =
                              fmt2
                                  "https://www.dlsite.com/{0}/work/=/product_id/{1}.html"
                                  floor
                                  w.Workno
                          svc.Shell.OpenUrl url)
                  ] ]

            let actionBar : IView =
                WrapPanel.create [
                    WrapPanel.classes [ "actions" ]
                    WrapPanel.orientation Orientation.Horizontal
                    WrapPanel.children [
                        for b in actionButtons -> b :> IView
                    ]
                ]
                :> IView

            let infoCard =
                card [
                    cardTitle "detail.info"
                    metaRow "library.col.maker" w.MakerName
                    metaRow "library.col.rating" w.RatingText
                    metaRow "library.col.purchaseDate" (orDash w.RegistDate)
                    metaRow "library.col.salesDate" (orDash w.SalesDate)
                    metaRow "library.col.workType" (workTypeLabel svc w.WorkType)
                    metaRow "detail.playtime" (playtimeText w)
                    metaRow "detail.lastPlayed" (lastPlayedText w)
                    cardTitle "detail.playStatus"
                    ComboBox.create [
                        ComboBox.name "detail-play-status"
                        ComboBox.dataItems (playStatuses |> List.map (snd >> t))
                        ComboBox.selectedIndex (playStatuses |> List.findIndex (fun (value, _) -> value = defaultArg playStatusDraft.Current w.PlayStatus))
                        ComboBox.onSelectedIndexChanged (fun index ->
                            match List.tryItem index playStatuses with
                            | Some (value, _) when value <> defaultArg playStatusDraft.Current w.PlayStatus ->
                                playStatusDraft.Set (Some value)
                                playStatusError.Set ""
                                schedule "playStatus" (fun () -> svc.Library.SetPlayStatus(workno, value))
                                saveField "playStatus"
                            | _ -> ())
                    ]
                    if playStatusError.Current <> "" then
                        TextBlock.create [
                            TextBlock.text playStatusError.Current
                            TextBlock.foreground Error
                            TextBlock.textWrapping TextWrapping.Wrap
                        ]
                    if w.IsDlc && svc.Library.DlcFeatureEnabled then
                        TextBlock.create [
                            TextBlock.text (
                                fmt2 "{0} {1}" (t "library.dlcBadge") (orDash w.ParentWorkno))
                            TextBlock.foreground Clay
                        ]
                    TextBlock.create [
                        TextBlock.text (t "detail.tags")
                        TextBlock.fontWeight FontWeight.SemiBold
                    ]
                    if tags.IsEmpty then
                        TextBlock.create [
                            TextBlock.text "-"
                            TextBlock.foreground colorOnSurfaceVariant
                        ]
                    else
                        ScrollViewer.create [
                            ScrollViewer.name "detail-tags"
                            ScrollViewer.maxHeight 120.0
                            ScrollViewer.horizontalScrollBarVisibility Primitives.ScrollBarVisibility.Disabled
                            ScrollViewer.content (
                                WrapPanel.create [
                                    WrapPanel.children (
                                        tags
                                        |> List.map (fun tag ->
                                            Border.create [
                                                Border.margin 2.0
                                                Border.padding (8.0, 3.0)
                                                Border.cornerRadius 10.0
                                                Border.background MossContainer
                                                Border.child (TextBlock.create [ TextBlock.text tag; TextBlock.fontSize 12.0 ])
                                            ]
                                            :> IView))
                                ]
                            )
                        ]
                    if isExternalMedia then
                        TextBlock.create [
                            TextBlock.name "detail-external-app"
                            TextBlock.text (
                                fmt2 "{0}: {1}" (t "detail.externalApp") (
                                    match svc.MediaOpener.GetConfiguredAppPath mediaCategory |> Option.ofObj with
                                    | Some path when not (String.IsNullOrWhiteSpace path) -> fileNameOrPath path
                                    | _ -> t "detail.externalAppDefault"))
                            TextBlock.textWrapping TextWrapping.Wrap
                        ]
                ]

            let collectionsCard =
                card [
                    cardTitle "collections.title"
                    WrapPanel.create [
                        WrapPanel.name "detail-collections"
                        WrapPanel.children [
                            for shelf in svc.Library.Collections do
                                let assigned = w.CollectionIds |> Seq.contains shelf.Id
                                CheckBox.create [
                                    CheckBox.content shelf.Name
                                    CheckBox.margin (0.0, 0.0, 12.0, 0.0)
                                    CheckBox.isChecked (shelfDrafts.Current |> Map.tryFind shelf.Id |> Option.defaultValue assigned)
                                    CheckBox.onClick (fun e ->
                                        match e.Source with
                                        | :? CheckBox as box ->
                                            let enabled = box.IsChecked = Nullable true
                                            let key = "shelf:" + shelf.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)
                                            shelfDrafts.Set (Map.add shelf.Id enabled shelfDrafts.Current)
                                            collectionError.Set ""
                                            schedule key (fun () ->
                                                svc.Library.SetWorkCollection(workno, shelf.Id, enabled)
                                                postUi (fun () ->
                                                    if active.Value && Map.tryFind shelf.Id shelfDrafts.Current = Some enabled then
                                                        shelfDrafts.Set (Map.remove shelf.Id shelfDrafts.Current)))
                                            saveField key
                                        | _ -> ())
                                ] |> View.withKey (shelf.Id.ToString(System.Globalization.CultureInfo.InvariantCulture))
                        ]
                    ]
                    WrapPanel.create [
                        WrapPanel.children [
                            TextBox.create [
                                TextBox.name "detail-new-collection"
                                TextBox.placeHolderText (t "collections.name")
                                TextBox.width 220.0
                                TextBox.margin (0.0, 0.0, 8.0, 0.0)
                                TextBox.text newCollection.Current
                                TextBox.onTextChanged (fun value -> newCollection.Set (Option.ofObj value |> Option.defaultValue ""))
                            ]
                            Button.create [
                                Button.name "detail-create-collection"
                                Button.content (t "collections.add")
                                Button.isEnabled (not collectionBusy.Current)
                                Button.onClick (fun _ ->
                                    if not collectionBusy.Current then
                                        let name = newCollection.Current
                                        collectionBusy.Set true
                                        collectionError.Set ""
                                        collectionWrite.Value <-
                                            runTrackedWrite (fun () -> svc.Library.CreateCollectionAndAssign(name, workno))
                                                (fun _ ->
                                                    if active.Value then
                                                        if newCollection.Current = name then newCollection.Set ""
                                                        collectionBusy.Set false)
                                                (fun ex ->
                                                    if active.Value then
                                                        collectionBusy.Set false
                                                        collectionError.Set (metadataError "collections.saveFailed" ex)))
                            ]
                        ]
                    ]
                    if collectionError.Current <> "" then
                        TextBlock.create [
                            TextBlock.text collectionError.Current
                            TextBlock.foreground Error
                            TextBlock.textWrapping TextWrapping.Wrap
                        ]
                ]

            let notesCard =
                card [
                    cardTitle "detail.notes"
                    TextBox.create [
                        TextBox.name "detail-notes"
                        TextBox.acceptsReturn true
                        TextBox.textWrapping TextWrapping.Wrap
                        TextBox.minHeight 96.0
                        TextBox.maxHeight 180.0
                        TextBox.maxLength LibraryDatabase.NotesMaxLength
                        TextBox.text notes.Current
                        TextBox.onTextChanged (fun value ->
                            let draft = Option.ofObj value |> Option.defaultValue ""
                            if draft <> notes.Current then
                                notes.Set draft
                                notesError.Set ""
                                schedule "notes" (fun () -> svc.Library.SetNotes(workno, draft)))
                    ]
                    TextBlock.create [
                        TextBlock.text (fmt2 (t "detail.notesCount") notes.Current.Length LibraryDatabase.NotesMaxLength)
                        TextBlock.foreground colorOnSurfaceVariant
                    ]
                    if notesError.Current <> "" then
                        TextBlock.create [
                            TextBlock.text notesError.Current
                            TextBlock.foreground Error
                            TextBlock.textWrapping TextWrapping.Wrap
                        ]
                ]

            let launchCard =
                card [
                    cardTitle "detail.launchSettings"
                    TextBlock.create [ TextBlock.text (t "detail.launchArgs") ]
                    TextBox.create [
                        TextBox.name "detail-launch-args"
                        TextBox.text launchArgs.Current
                        TextBox.onTextChanged (edit "args" launchArgs argsError readArgs (fun raw -> svc.Library.SetLaunchArgs(workno, raw)))
                    ]
                    for problem in Option.toList argsError.Current do
                        TextBlock.create [ TextBlock.text (launchErrorText problem.Key problem.Line); TextBlock.foreground Error ]
                    TextBlock.create [ TextBlock.text (t "detail.launchEnv") ]
                    TextBox.create [
                        TextBox.name "detail-launch-env"
                        TextBox.acceptsReturn true
                        TextBox.minHeight 64.0
                        TextBox.maxHeight 140.0
                        TextBox.text launchEnv.Current
                        TextBox.onTextChanged (edit "env" launchEnv envError readEnv (fun raw -> svc.Library.SetLaunchEnv(workno, raw)))
                    ]
                    for problem in Option.toList envError.Current do
                        TextBlock.create [ TextBlock.text (launchErrorText problem.Key problem.Line); TextBlock.foreground Error ]
                    if showLinux then
                        let selectedRunnerIndex () =
                            let found = tools.Current
                            let customIndex = found.Length + 1
                            if customRunner.Current then customIndex
                            elif runnerPath.Current = "" then 0
                            else
                                found |> List.tryFindIndex (fun tool -> tool.Path = runnerPath.Current)
                                |> Option.map ((+) 1) |> Option.defaultValue customIndex
                        let found = tools.Current
                        let runnerIndex = selectedRunnerIndex ()
                        TextBlock.create [ TextBlock.text (t "detail.runner") ]
                        ComboBox.create [
                            ComboBox.name "detail-proton-select"
                            ComboBox.dataItems ([ t "detail.runnerDefault" ] @ (found |> List.map (fun tool -> tool.Name + " (" + tool.Path + ")")) @ [ t "detail.runnerCustom" ])
                            ComboBox.selectedIndex runnerIndex
                            ComboBox.onSelectedIndexChanged (fun index ->
                                let currentTools = tools.Current
                                let customIndex = currentTools.Length + 1
                                if index <> selectedRunnerIndex () && index >= 0 && index <= customIndex then
                                    customRunner.Set (index >= customIndex)
                                    if index = 0 then setRunner "" true
                                    elif index < customIndex then setRunner currentTools.[index - 1].Path true)
                        ]
                        if runnerIndex = found.Length + 1 then
                            TextBox.create [
                                TextBox.name "detail-proton-custom"
                                TextBox.text runnerPath.Current
                                TextBox.onTextChanged (fun path ->
                                    if path <> runnerPath.Current then
                                        customRunner.Set true
                                        setRunner path false)
                            ]
                            StackPanel.create [
                                StackPanel.orientation Orientation.Horizontal
                                StackPanel.spacing 8.0
                                StackPanel.children [
                                    Button.create [
                                        Button.name "detail-proton-browse-file"
                                        Button.content (t "launchProfile.browseFile")
                                        Button.onClick (fun e -> customRunner.Set true; pickRunner false e.Source)
                                    ]
                                    Button.create [
                                        Button.name "detail-proton-browse-folder"
                                        Button.content (t "launchProfile.browseFolder")
                                        Button.onClick (fun e -> customRunner.Set true; pickRunner true e.Source)
                                    ]
                                ]
                            ]
                    if showWindows then
                        CheckBox.create [
                            CheckBox.name "detail-use-le"
                            CheckBox.content (t "detail.useLocaleEmulator")
                            CheckBox.isChecked useLe.Current
                            CheckBox.onIsCheckedChanged (fun e ->
                                match e.Source with
                                | :? CheckBox as cb ->
                                    let enabled = cb.IsChecked = Nullable true
                                    if enabled <> useLe.Current then
                                        useLe.Set enabled
                                        schedule "localeEmulator" (fun () -> svc.Library.SetUseLocaleEmulator(workno, enabled))
                                        saveField "localeEmulator"
                                | _ -> ())
                        ]
                        if useLe.Current || String.IsNullOrWhiteSpace svc.Settings.Current.LocaleEmulatorPath then
                            TextBlock.create [
                                TextBlock.name "detail-le-hint"
                                TextBlock.text (t "detail.localeEmulatorHint")
                                TextBlock.textWrapping TextWrapping.Wrap
                            ]
                    CheckBox.create [
                        CheckBox.content (t "detail.japanLocale")
                        CheckBox.isChecked w.UseJapanLocale
                        CheckBox.onIsCheckedChanged (fun e ->
                            match e.Source with
                            | :? CheckBox as cb ->
                                svc.Library.SetJapanLocale(w.Workno, cb.IsChecked = Nullable true)
                                tick.Set(tick.Current + 1)
                            | _ -> ())
                    ]
                    if hasSavedExe then
                        TextBlock.create [
                            TextBlock.text (
                                fmt2 "{0} : {1}" (t "launcher.savedExe") (fileNameOrPath w.SelectedExe))
                            TextBlock.opacity 0.8
                        ]
                    if starting then
                        StackPanel.create [
                            StackPanel.orientation Orientation.Horizontal
                            StackPanel.spacing 8.0
                            StackPanel.children [
                                ProgressBar.create [ ProgressBar.width 64.0; ProgressBar.height 4.0; ProgressBar.verticalAlignment VerticalAlignment.Center; ProgressBar.isIndeterminate true ]
                                TextBlock.create [ TextBlock.text (t "launcher.starting"); TextBlock.verticalAlignment VerticalAlignment.Center ]
                            ]
                        ]
                    if launchState = GameLaunchState.Failed then
                        TextBlock.create [ TextBlock.text (launchErrorText (svc.Launcher.GetLaunchError workno) (svc.Launcher.GetLaunchErrorLine workno)); TextBlock.foreground Error ]
                    match svc.Launcher.GetTrackingError workno |> Option.ofObj with
                    | Some key -> TextBlock.create [ TextBlock.text (t key); TextBlock.foreground Error ]
                    | None -> ()
                    match exeChoice.Current with
                    | None -> TextBlock.create [ TextBlock.text "" ]
                    | Some exes ->
                        exePicker exes selectedExe always
                            (fun exe remember -> launch exe remember w.UseJapanLocale)
                            (fun () -> exeChoice.Set None)
                    TextBlock.create [
                        TextBlock.text status.Current
                        TextBlock.foreground Error
                        TextBlock.textWrapping TextWrapping.Wrap
                    ]
                ]

            DockPanel.create [
                DockPanel.background Paper
                DockPanel.children [
                    Button.create [
                        DockPanel.dock Dock.Top
                        Button.horizontalAlignment HorizontalAlignment.Left
                        Button.margin (12.0, 8.0)
                        Button.content (t "common.back")
                        Button.onClick (fun _ -> back ())
                    ]
                    ScrollViewer.create [
                        ScrollViewer.content (
                            StackPanel.create [
                                StackPanel.margin (16.0, 8.0, 16.0, 16.0)
                                StackPanel.spacing 12.0
                                StackPanel.maxWidth 860.0
                                StackPanel.horizontalAlignment HorizontalAlignment.Left
                                StackPanel.children [
                                    headerCard
                                    actionBar
                                    TextBlock.create [
                                        TextBlock.name "detail-steam-status"
                                        TextBlock.isVisible (steamStatus.Current <> "")
                                        TextBlock.text steamStatus.Current
                                        TextBlock.textWrapping TextWrapping.Wrap
                                    ]
                                    TextBlock.create [
                                        TextBlock.name "detail-media-status"
                                        TextBlock.isVisible (status.Current <> "" && isExternalMedia)
                                        TextBlock.text status.Current
                                        TextBlock.foreground Error
                                        TextBlock.textWrapping TextWrapping.Wrap
                                    ]
                                    infoCard
                                    collectionsCard
                                    notesCard
                                    if not isExternalMedia then launchCard
                                ]
                            ])
                    ]
                ]
            ])

let internal viewWithNavigation workno onBack navigationFlush =
    Component(fun _ -> detail workno onBack navigationFlush)

let view workno onBack =
    Component(fun ctx -> detail workno onBack (ctx.useState (ref emptyNavigationFlush)).Current)
