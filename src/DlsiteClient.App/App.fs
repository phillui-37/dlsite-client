namespace DlsiteClient.App

open Avalonia
open Avalonia.Controls.ApplicationLifetimes
open Avalonia.FuncUI.Hosts
open Avalonia.Themes.Simple
open Avalonia.Media
open System
open System.IO
open DlsiteClient.App.GamepadNavigation
open DlsiteClient.App.Localization
#if WINDOWS
open DlsiteClient.App.NestImportPrompt
#endif
open DlsiteClient.App.Services
open DlsiteClient.App.UiAsync
open DlsiteClient.App.Views

type MainWindow() as this =
    inherit HostWindow()
    do
        base.Title <- t "app.title"
        base.Width <- 1440.0
        base.MinWidth <- 960.0
        base.MinHeight <- 640.0
        base.Height <- 800.0
        enableXYFocus this
        let focusScrollSub = attachFocusScrollTracking this
        try
            let iconCandidates =
                [ Path.Combine(AppContext.BaseDirectory, "packaging", "assets", "dlsite-client.ico")
                  Path.Combine(AppContext.BaseDirectory, "dlsite-client.png")
                  Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Resources", "dlsite-client.png"))
                  Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "packaging", "assets", "dlsite-client.ico")) ]
            match iconCandidates |> List.tryFind File.Exists with
            | Some iconPath -> base.Icon <- Avalonia.Controls.WindowIcon(iconPath)
            | None -> ()
        with _ -> ()
        match steamLaunchPicker with
        | Some (decision, choose) ->
            base.MinWidth <- 420.0
            base.MinHeight <- 200.0
            base.Width <- 520.0
            base.Height <- 240.0
            this.Closed.Add(fun _ -> focusScrollSub.Dispose())
            this.Content <- MainView.steamPicker decision
                (fun exe remember ->
                    choose exe remember
                    this.Close())
                (fun () -> this.Close())
        | None ->
            let navigationFlush = ref emptyNavigationFlush
            let shellHandlers = ref MainView.emptyShellHandlers
            let mutable waitingForFlush = false
            let keySub = attachKeyboardShortcuts this (fun () -> shellHandlers.Value.OnBack ()) (fun delta -> shellHandlers.Value.OnSwitchTab delta)
            let gamepadSub = startNativeGamepadLoop this (get ()) (fun () -> shellHandlers.Value.OnBack ()) (fun delta -> shellHandlers.Value.OnSwitchTab delta)
            this.Closed.Add(fun _ ->
                gamepadSub.Dispose()
                keySub.Dispose()
                focusScrollSub.Dispose())
            this.Closing.Add(fun e ->
                if waitingForFlush then
                    e.Cancel <- true
                else
                    waitingForFlush <- true
                    let next () =
                        Avalonia.Threading.Dispatcher.UIThread.Post(fun () ->
                            waitingForFlush <- false
                            this.Close())
                    let blocked () = waitingForFlush <- false
                    if navigationFlush.Value true next blocked then
                        e.Cancel <- true
                    else
                        waitingForFlush <- false)
            this.Content <- MainView.viewWithShell navigationFlush shellHandlers

type App() =
    inherit Application()

    override this.Initialize() =
        this.Styles.Add(SimpleTheme())
        this.RequestedThemeVariant <- Styling.ThemeVariant.Light
        for key, color in [
            "PaperBrush", Palette.Paper; "SurfaceBrush", Palette.Surface
            "InkBrush", Palette.Ink; "InkMutedBrush", Palette.InkMuted
            "CharcoalBrush", Palette.Charcoal; "CharcoalSelectedBrush", Palette.CharcoalSelected
            "RailTextBrush", Palette.RailText; "ClayBrush", Palette.Clay
            "ClayHoverBrush", Palette.ClayHover; "ClayContainerBrush", Palette.ClayContainer
            "MossBrush", Palette.Moss; "MossContainerBrush", Palette.MossContainer
            "ControlOutlineBrush", Palette.OutlineStrong; "FocusBrush", Palette.Focus
            "HoverBrush", Palette.Hover; "PressedBrush", Palette.Pressed
            "ThemeBackgroundBrush", Palette.Paper; "ThemeForegroundBrush", Palette.Ink
            "ThemeBorderLowBrush", Palette.OutlineStrong; "ThemeBorderMidBrush", Palette.Clay
            "ThemeBorderHighBrush", Palette.Focus; "ThemeControlLowBrush", Palette.Surface
            "ThemeControlMidBrush", Palette.Surface; "ThemeControlHighBrush", Palette.Pressed
            "ThemeControlVeryHighBrush", Palette.ClayContainer
            "ThemeAccentBrush", Palette.Clay; "ThemeAccentBrush2", Palette.Moss
            "HighlightBrush", Palette.Clay; "HighlightBrush2", Palette.ClayContainer
            "ThemeControlHighlightLowBrush", Palette.MossContainer
            "ThemeControlHighlightMidBrush", Palette.ClayContainer
            "ThemeControlHighlightHighBrush", Palette.Clay
        ] do
            this.Resources.[key] <- SolidColorBrush(Color.Parse color)
        this.Styles.Add WabiSabi.styles

    override this.OnFrameworkInitializationCompleted() =
        match this.ApplicationLifetime with
        | :? IClassicDesktopStyleApplicationLifetime as desktop ->
            let win = MainWindow()
            desktop.MainWindow <- win
#if WINDOWS
            let mutable asked = false
            win.Opened.Add(fun _ ->
                if not asked && steamLaunchPicker.IsNone then
                    asked <- true
                    maybeAskAsync (get ()) (Some (win :> Avalonia.Controls.Window)) ignore)
#endif
        | _ -> ()
        base.OnFrameworkInitializationCompleted()
