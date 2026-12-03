module DlsiteClient.App.Dialogs

open System
open System.IO
open System.Threading.Tasks
open Avalonia
open Avalonia.Controls
open Avalonia.Controls.ApplicationLifetimes
open Avalonia.Layout
open Avalonia.Media
open Avalonia.Platform.Storage
open DlsiteClient.App.Localization
open DlsiteClient.App.Palette

let mutable private defaultOwner: Window option = None
let mutable activeConfirmDialog: Window option = None

/// Optional test seam for folder selection when running under Avalonia Headless (which has no OS file dialog).
let mutable pickFolderOverride: (string -> string -> Task<string option>) option = None

let setDefaultOwner (owner: Window option) =
    defaultOwner <- owner

let resolveOwner (source: obj option) : Window option =
    let fromVisual =
        match source with
        | Some (:? Window as w) -> Some w
        | Some (:? Visual as v) ->
            match TopLevel.GetTopLevel v with
            | :? Window as w -> Some w
            | _ -> None
        | _ -> None
    match fromVisual with
    | Some w -> Some w
    | None ->
        match Application.Current with
        | null -> defaultOwner
        | app ->
            match app.ApplicationLifetime with
            | :? IClassicDesktopStyleApplicationLifetime as desktop ->
                match desktop.MainWindow with
                | null -> defaultOwner
                | w -> Some w
            | _ -> defaultOwner

let private buildConfirmWindow (message: string) (details: string list) (title: string) : Window =
    let dialog = Window()
    dialog.Title <- title
    dialog.Width <- 440.0
    dialog.MinWidth <- 360.0
    dialog.MaxWidth <- 560.0
    dialog.SizeToContent <- SizeToContent.Height
    dialog.CanResize <- false
    dialog.WindowStartupLocation <- WindowStartupLocation.CenterOwner
    dialog.Background <- SolidColorBrush(Color.Parse Paper)

    let cancelBtn = Button()
    cancelBtn.Name <- "confirm-cancel"
    cancelBtn.Content <- t "common.cancel"
    cancelBtn.IsCancel <- true
    cancelBtn.MinWidth <- 88.0
    cancelBtn.Click.Add(fun _ -> dialog.Close(false))

    let yesBtn = Button()
    yesBtn.Name <- "confirm-yes"
    yesBtn.Content <- t "common.yes"
    yesBtn.Classes.Add("primary")
    yesBtn.IsDefault <- true
    yesBtn.MinWidth <- 88.0
    yesBtn.Click.Add(fun _ -> dialog.Close(true))

    let actions = StackPanel()
    actions.Orientation <- Orientation.Horizontal
    actions.HorizontalAlignment <- HorizontalAlignment.Right
    actions.Spacing <- 8.0
    actions.Children.Add(cancelBtn)
    actions.Children.Add(yesBtn)

    let bodyText = TextBlock()
    bodyText.Name <- "confirm-message"
    bodyText.Text <- message
    bodyText.TextWrapping <- TextWrapping.Wrap
    bodyText.FontSize <- 14.0
    bodyText.Foreground <- SolidColorBrush(Color.Parse Ink)

    let stack = StackPanel()
    stack.Spacing <- 18.0
    stack.Children.Add(bodyText)
    if not details.IsEmpty then
        let items = StackPanel(Spacing = 6.0)
        for detail in details do
            items.Children.Add(TextBlock(Name = "confirm-detail-item", Text = detail, TextWrapping = TextWrapping.Wrap))
        stack.Children.Add(ScrollViewer(Name = "confirm-details-scroll", MaxHeight = 180.0, Content = items))
    stack.Children.Add(actions)

    let frame = Border()
    frame.Padding <- Thickness(20.0)
    frame.Background <- SolidColorBrush(Color.Parse Surface)
    frame.BorderBrush <- SolidColorBrush(Color.Parse Outline)
    frame.BorderThickness <- Thickness(1.0)
    frame.Child <- stack

    dialog.Content <- frame
    dialog

/// In-app modal confirmation dialog usable on both Windows and Linux/SteamOS.
let confirmWithDetailsAsync (source: obj option) (message: string) (details: string list) (title: string) : Task<bool> =
    task {
        match resolveOwner source with
        | None -> return false
        | Some owner ->
            let dialog = buildConfirmWindow message details title
            activeConfirmDialog <- Some dialog
            try
                return! dialog.ShowDialog<bool>(owner)
            finally
                match activeConfirmDialog with
                | Some current when obj.ReferenceEquals(current, dialog) -> activeConfirmDialog <- None
                | _ -> ()
    }

let confirmAsync source message title = confirmWithDetailsAsync source message [] title

/// Native folder picker via Avalonia StorageProvider. Returns None when cancelled or unsupported.
let pickFolderAsync (source: obj option) (title: string) (initialPath: string) : Task<string option> =
    task {
        match pickFolderOverride with
        | Some picker -> return! picker title initialPath
        | None ->
            let topLevel : TopLevel option =
                match source with
                | Some (:? Visual as v) -> Option.ofObj (TopLevel.GetTopLevel v)
                | _ -> resolveOwner source |> Option.map (fun w -> w :> TopLevel)
            match topLevel with
            | Some tl when tl.StorageProvider.CanPickFolder ->
                let opts = FolderPickerOpenOptions()
                opts.Title <- title
                opts.AllowMultiple <- false
                if not (String.IsNullOrWhiteSpace initialPath) && Directory.Exists initialPath then
                    try
                        let! start = tl.StorageProvider.TryGetFolderFromPathAsync(Uri(Path.GetFullPath initialPath))
                        match start with
                        | null -> ()
                        | folder -> opts.SuggestedStartLocation <- folder
                    with _ -> ()
                let! picked = tl.StorageProvider.OpenFolderPickerAsync(opts)
                if picked.Count > 0 then
                    match picked.[0].TryGetLocalPath() with
                    | null -> return None
                    | path when String.IsNullOrWhiteSpace path -> return None
                    | path -> return Some path
                else
                    return None
            | _ -> return None
    }


/// Native single-file picker. Headless callers can override the picker in their view.
let pickFileAsync (source: obj) (title: string) (fileType: FilePickerFileType option) : Task<string option> =
    task {
        let topLevel =
            match source with
            | :? Visual as v -> Option.ofObj (TopLevel.GetTopLevel v)
            | _ -> resolveOwner (Some source) |> Option.map (fun w -> w :> TopLevel)
        match topLevel with
        | Some tl when tl.StorageProvider.CanOpen ->
            let opts = FilePickerOpenOptions(Title = title, AllowMultiple = false)
            fileType |> Option.iter (fun filter -> opts.FileTypeFilter <- [ filter ])
            let! picked = tl.StorageProvider.OpenFilePickerAsync opts
            if picked.Count = 0 then return None
            else return picked.[0].TryGetLocalPath() |> Option.ofObj
        | _ -> return None
    }
