module DlsiteClient.App.GamepadNavigation

open System
open Avalonia
open Avalonia.Controls
open Avalonia.Input
open Avalonia.Interactivity
open Avalonia.Threading
open Avalonia.VisualTree
open DlsiteClient.App.Services
open DlsiteClient.Core.Services
open DlsiteClient.Platform

let enableXYFocus (topLevel: TopLevel) =
    XYFocus.SetNavigationModes(topLevel, XYFocusNavigationModes.Enabled)

let attachFocusScrollTracking (topLevel: TopLevel) : IDisposable =
    let handler = EventHandler<FocusChangedEventArgs>(fun _ args ->
        match args.Source with
        | :? Control as control -> control.BringIntoView()
        | _ -> ())
    topLevel.AddHandler(InputElement.GotFocusEvent, handler, RoutingStrategies.Bubble)
    { new IDisposable with member _.Dispose() = topLevel.RemoveHandler(InputElement.GotFocusEvent, handler) }

let private focusedControlOf (topLevel: TopLevel) =
    topLevel.FocusManager
    |> Option.ofObj
    |> Option.bind (fun manager -> Option.ofObj (manager.GetFocusedElement()))

let private moveDirection (topLevel: TopLevel) (direction: NavigationDirection) (fallback: NavigationDirection) =
    match topLevel.FocusManager |> Option.ofObj with
    | None -> false
    | Some manager ->
        if manager.TryMoveFocus(direction) then true
        else manager.TryMoveFocus(fallback)

let dispatchAction (topLevel: TopLevel) (action: GamepadAction) (onBack: unit -> bool) (onSwitchTab: int -> bool) : bool =
    let activeDialog =
        match Dialogs.activeConfirmDialog with
        | Some dlg when dlg.IsVisible && not (obj.ReferenceEquals(dlg, topLevel)) -> Some dlg
        | _ -> None

    match activeDialog with
    | Some dlg ->
        let target = dlg :> TopLevel
        match action with
        | GamepadAction.PrevTab | GamepadAction.NextTab -> false
        | GamepadAction.Cancel ->
            dlg.Close(false)
            true
        | GamepadAction.Confirm ->
            match focusedControlOf target with
            | Some (:? Button as button) when button.IsEffectivelyEnabled ->
                button.RaiseEvent(RoutedEventArgs(Button.ClickEvent))
                true
            | _ -> false
        | GamepadAction.Up -> moveDirection target NavigationDirection.Up NavigationDirection.Previous
        | GamepadAction.Down -> moveDirection target NavigationDirection.Down NavigationDirection.Next
        | GamepadAction.Left -> moveDirection target NavigationDirection.Left NavigationDirection.Previous
        | GamepadAction.Right -> moveDirection target NavigationDirection.Right NavigationDirection.Next
    | None ->
        if not topLevel.IsVisible then false
        else
            let focused = focusedControlOf topLevel
            let openCombo =
                match focused with
                | Some (:? ComboBox as cb) when cb.IsDropDownOpen -> Some cb
                | _ -> None
            let inTextBox =
                match focused with
                | Some (:? TextBox as tb) when tb.IsFocused -> true
                | _ -> false
            match action with
            | GamepadAction.PrevTab ->
                if openCombo.IsSome then false else onSwitchTab -1
            | GamepadAction.NextTab ->
                if openCombo.IsSome then false else onSwitchTab 1
            | GamepadAction.Cancel ->
                match openCombo with
                | Some cb -> cb.IsDropDownOpen <- false; true
                | None -> onBack ()
            | GamepadAction.Confirm ->
                match focused with
                | Some (:? CheckBox as checkbox) when checkbox.IsEffectivelyEnabled ->
                    checkbox.IsChecked <- Nullable(not (checkbox.IsChecked = Nullable true))
                    checkbox.RaiseEvent(RoutedEventArgs(Button.ClickEvent))
                    true
                | Some (:? Button as button) when button.IsEffectivelyEnabled ->
                    button.RaiseEvent(RoutedEventArgs(Button.ClickEvent))
                    true
                | Some (:? ComboBox as combo) when combo.IsEffectivelyEnabled ->
                    combo.IsDropDownOpen <- not combo.IsDropDownOpen
                    true
                | Some (:? Border as border) when border.Focusable && border.Classes.Contains("work") ->
                    let args = KeyEventArgs(RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter, Source = border)
                    border.RaiseEvent(args)
                    args.Handled
                | _ -> false
            | GamepadAction.Up ->
                if openCombo.IsSome then false
                else moveDirection topLevel NavigationDirection.Up NavigationDirection.Previous
            | GamepadAction.Down ->
                if openCombo.IsSome then false
                else moveDirection topLevel NavigationDirection.Down NavigationDirection.Next
            | GamepadAction.Left ->
                if openCombo.IsSome || inTextBox then false
                else moveDirection topLevel NavigationDirection.Left NavigationDirection.Previous
            | GamepadAction.Right ->
                if openCombo.IsSome || inTextBox then false
                else moveDirection topLevel NavigationDirection.Right NavigationDirection.Next

let attachKeyboardShortcuts (topLevel: TopLevel) (onBack: unit -> bool) (onSwitchTab: int -> bool) : IDisposable =
    let handler = EventHandler<KeyEventArgs>(fun _ event ->
        if not event.Handled then
            let focused = focusedControlOf topLevel
            let openCombo =
                match focused with
                | Some (:? ComboBox as cb) when cb.IsDropDownOpen -> true
                | _ -> false
            let inTextBox =
                match focused with
                | Some (:? TextBox as tb) when tb.IsFocused -> true
                | _ -> false
            if event.KeyModifiers.HasFlag(KeyModifiers.Control) && event.Key = Key.PageUp then
                if not openCombo && onSwitchTab -1 then event.Handled <- true
            elif event.KeyModifiers.HasFlag(KeyModifiers.Control) && event.Key = Key.PageDown then
                if not openCombo && onSwitchTab 1 then event.Handled <- true
            elif (event.Key = Key.Escape || event.Key = Key.BrowserBack) then
                if not openCombo && onBack () then event.Handled <- true
            elif event.Key = Key.Left && event.KeyModifiers.HasFlag(KeyModifiers.Alt) then
                if not openCombo && not inTextBox && onBack () then event.Handled <- true)
    topLevel.AddHandler(InputElement.KeyDownEvent, handler, RoutingStrategies.Bubble)
    { new IDisposable with member _.Dispose() = topLevel.RemoveHandler(InputElement.KeyDownEvent, handler) }

let focusControlByName (root: Control) (name: string) : bool =
    let target =
        root.GetVisualDescendants()
        |> Seq.choose (function :? Control as c when c.Name = name -> Some c | _ -> None)
        |> Seq.tryFind (fun c -> c.IsAttachedToVisualTree() && c.IsVisible && c.IsEffectivelyEnabled && c.Focusable)
    match target with
    | Some ctrl ->
        let top = TopLevel.GetTopLevel(root)
        let alreadyFocused =
            if isNull top then false
            else
                match focusedControlOf top with
                | Some current -> obj.ReferenceEquals(current, ctrl)
                | None -> false
        if alreadyFocused then false
        else ctrl.Focus(NavigationMethod.Directional)
    | None -> false

let recoverFocusIfOrphaned (root: Control) (preferredNames: string list) =
    Dispatcher.UIThread.Post((fun () ->
        let top = TopLevel.GetTopLevel(root)
        let focused = if isNull top then None else focusedControlOf top
        match focused with
        | Some (:? Control as control) when control.IsAttachedToVisualTree() && control.IsVisible && control.IsEffectivelyEnabled -> ()
        | _ ->
            let candidates =
                root.GetVisualDescendants()
                |> Seq.choose (function :? Control as control -> Some control | _ -> None)
                |> Seq.toList
            let byPreferred =
                preferredNames
                |> List.tryPick (fun name ->
                    candidates
                    |> List.tryFind (fun c -> c.Name = name && c.IsAttachedToVisualTree() && c.IsVisible && c.IsEffectivelyEnabled && c.Focusable))
            byPreferred
            |> Option.orElseWith (fun () ->
                candidates |> List.tryFind (fun c -> c.IsAttachedToVisualTree() && c.IsVisible && c.IsEffectivelyEnabled && c.Focusable))
            |> Option.iter (fun control -> control.Focus(NavigationMethod.Directional) |> ignore)),
        DispatcherPriority.Loaded)

let startNativeGamepadLoop (win: Window) (svc: AppServices) (onBack: unit -> bool) (onSwitchTab: int -> bool) : IDisposable =
    let translator = GamepadActionTranslator()
    let timer = DispatcherTimer(Interval = TimeSpan.FromMilliseconds(16.0))
    let mutable disposed = false
    let isWindowOrModalActive () =
        win.IsActive
        || (match Dialogs.activeConfirmDialog with Some d -> d.IsActive | None -> false)
    let syncTimer () =
        if not disposed then
            if svc.Settings.Current.EnableDirectGamepad && isWindowOrModalActive () then
                if not timer.IsEnabled then timer.Start()
            else
                translator.Reset(true)
                if timer.IsEnabled then timer.Stop()
    timer.Tick.Add(fun _ ->
        if disposed || not svc.Settings.Current.EnableDirectGamepad || not (isWindowOrModalActive ()) then
            translator.Reset(true)
            timer.Stop()
        else
            let mutable snapshot = GamepadSnapshot()
            if svc.Gamepad.TryPoll(&snapshot) then
                for action in translator.Update(snapshot) do
                    if not disposed && isWindowOrModalActive () then
                        dispatchAction (win :> TopLevel) action onBack onSwitchTab |> ignore
            else
                translator.Reset(true))
    let onActivated = EventHandler(fun _ _ -> syncTimer ())
    let onDeactivated = EventHandler(fun _ _ ->
        if not (isWindowOrModalActive ()) then
            translator.Reset(true)
            if timer.IsEnabled then timer.Stop())
    let mutable trackedDialog: Window option = None
    let detachDialog () =
        match trackedDialog with
        | Some dlg ->
            dlg.Activated.RemoveHandler(onActivated)
            dlg.Deactivated.RemoveHandler(onDeactivated)
            trackedDialog <- None
        | None -> ()
    let attachDialog (next: Window option) =
        detachDialog ()
        match next with
        | Some dlg when not disposed ->
            trackedDialog <- Some dlg
            dlg.Activated.AddHandler(onActivated)
            dlg.Deactivated.AddHandler(onDeactivated)
        | _ -> ()
        syncTimer ()
    let dialogSub = Dialogs.activeConfirmDialogChanged.Publish.Subscribe(attachDialog)
    let onSettingsChanged = Action(fun () ->
        Dispatcher.UIThread.Post(fun () -> syncTimer ()))
    win.Activated.AddHandler(onActivated)
    win.Deactivated.AddHandler(onDeactivated)
    svc.Settings.add_Changed(onSettingsChanged)
    attachDialog Dialogs.activeConfirmDialog
    { new IDisposable with
        member _.Dispose() =
            disposed <- true
            timer.Stop()
            dialogSub.Dispose()
            detachDialog ()
            win.Activated.RemoveHandler(onActivated)
            win.Deactivated.RemoveHandler(onDeactivated)
            svc.Settings.remove_Changed(onSettingsChanged) }
