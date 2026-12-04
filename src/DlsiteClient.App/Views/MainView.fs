module DlsiteClient.App.Views.MainView

open System
open Avalonia.Controls
open Avalonia.Input
open Avalonia.Layout
open Avalonia.Media
open Avalonia.FuncUI
open Avalonia.FuncUI.DSL
open Avalonia.FuncUI.Types
open DlsiteClient.App.Localization
open DlsiteClient.App.Palette
open DlsiteClient.App.OAuthLogin
open DlsiteClient.App.Services
open DlsiteClient.App.UiAsync
open DlsiteClient.App.Views

type Page =
    | Library
    | Downloads
    | Settings
    | Detail of string

let internal steamPicker (decision: DlsiteClient.Core.Services.LaunchDecision) onLaunch onCancel =
    let exes = decision.Candidates |> Seq.toList
    Component(fun ctx ->
        let selected = ctx.useState (List.head exes)
        let always = ctx.useState false
        Border.create [
            Border.padding 16.0
            Border.background Paper
            Border.child (DetailView.exePicker exes selected always onLaunch onCancel)
        ])

let internal viewWithNavigation (navigationFlush: NavigationFlush ref) =
    Component(fun ctx ->
        let svc = get ()
        let initial =
            match pendingPlayWorkno with
            | Some w -> Page.Detail w
            | None -> Page.Library
        let page = ctx.useState initial
        let navigate target =
            let next () = page.Set target
            if not (navigationFlush.Value false next ignore) then next ()
        let libraryState = ctx.useState (LibraryView.createState ())
        let needsRelogin = ctx.useState svc.Auth.NeedsRelogin
        let reloginBusy = ctx.useState false

        ctx.useEffect (
            (fun () ->
                let onAuth () =
                    Avalonia.Threading.Dispatcher.UIThread.Post(fun () ->
                        needsRelogin.Set svc.Auth.NeedsRelogin)
                svc.Auth.add_Changed onAuth
                svc.Auth.add_SessionExpired onAuth
                { new IDisposable with
                    member _.Dispose() =
                        svc.Auth.remove_Changed onAuth
                        svc.Auth.remove_SessionExpired onAuth }),
            [ EffectTrigger.AfterInit ])

        let tab (target: Page) (key: string) : IView =
            let active =
                match page.Current, target with
                | Library, Library -> true
                | Downloads, Downloads -> true
                | Settings, Settings -> true
                | Detail _, Library -> true
                | _ -> false
            Button.create [
                Button.classes [ "nav" ]
                Button.background (if active then CharcoalSelected else Charcoal)
                Button.horizontalAlignment HorizontalAlignment.Stretch
                Button.horizontalContentAlignment HorizontalAlignment.Left
                Button.minHeight 44.0
                Button.padding (16.0, 10.0)
                Button.cornerRadius 3.0
                Button.foreground RailText
                Button.borderBrush (if active then RailText else Charcoal)
                Button.borderThickness (3.0, 0.0, 0.0, 0.0)
                Button.content (t key)
                Button.fontWeight (if active then FontWeight.SemiBold else FontWeight.Normal)
                Button.onClick (fun _ -> navigate target)
            ]
            :> IView

        let nav : IView =
            Border.create [
                DockPanel.dock Dock.Left
                Border.width 176.0
                Border.background Charcoal
                Border.borderBrush CharcoalSelected
                Border.borderThickness (0.0, 0.0, 0.0, 1.0)
                Border.child (
                    DockPanel.create [
                        DockPanel.children [
                            StackPanel.create [
                                DockPanel.dock Dock.Top
                                StackPanel.spacing 8.0
                                StackPanel.margin (12.0, 20.0)
                                StackPanel.children [
                                    StackPanel.create [
                                        StackPanel.orientation Orientation.Horizontal
                                        StackPanel.spacing 10.0
                                        StackPanel.margin (12.0, 0.0, 0.0, 26.0)
                                        StackPanel.children [
                                            Border.create [
                                                Border.width 10.0
                                                Border.height 20.0
                                                Border.cornerRadius 3.0
                                                Border.background Moss
                                                Border.verticalAlignment VerticalAlignment.Center
                                            ]
                                            TextBlock.create [
                                                TextBlock.text (t "app.title")
                                                TextBlock.foreground Surface
                                                TextBlock.fontSize 17.0
                                                TextBlock.fontWeight FontWeight.Bold
                                                TextBlock.verticalAlignment VerticalAlignment.Center
                                            ]
                                        ]
                                    ]
                                    tab Page.Library "nav.library"
                                    tab Page.Downloads "nav.downloads"
                                    tab Page.Settings "nav.settings"
                                ]
                            ]
                            Border.create [ Border.height 1.0 ]
                        ]
                    ])
            ]
            :> IView

        let sessionBanner : IView =
            Border.create [
                DockPanel.dock Dock.Top
                Border.background ClayContainer
                Border.borderBrush Clay
                Border.borderThickness (0.0, 0.0, 0.0, 1.0)
                Border.padding (16.0, 10.0)
                Border.child (
                    DockPanel.create [
                        DockPanel.children [
                            Button.create [
                                DockPanel.dock Dock.Right
                                Button.content (t "auth.relogin")
                                Button.isEnabled (not reloginBusy.Current)
                                Button.onClick (fun _ ->
                                    reloginBusy.Set true
                                    runAsync
                                        (fun () ->
                                            let expired = svc.Auth.Accounts |> Seq.tryFind (fun account -> account.NeedsRelogin)
                                            loginAccountAsync svc None (expired |> Option.map (fun account -> account.AccountId)))
                                        (fun r ->
                                            if r = "ok" then
                                                needsRelogin.Set false
                                                runPoolAsyncUnit
                                                    (fun () ->
                                                        if svc.Auth.Accounts.Count = 0 then svc.Library.SyncPurchasesAsync()
                                                        else svc.Library.SyncAllAccountsAsync() :> System.Threading.Tasks.Task)
                                                    (fun () -> reloginBusy.Set false)
                                                    (fun _ ->
                                                        reloginBusy.Set false
                                                        needsRelogin.Set svc.Auth.NeedsRelogin)
                                            else
                                                reloginBusy.Set false
                                                needsRelogin.Set svc.Auth.NeedsRelogin)
                                        (fun _ ->
                                            reloginBusy.Set false
                                            needsRelogin.Set svc.Auth.NeedsRelogin))
                            ]
                            StackPanel.create [
                                StackPanel.orientation Orientation.Vertical
                                StackPanel.spacing 2.0
                                StackPanel.verticalAlignment VerticalAlignment.Center
                                StackPanel.children [
                                    TextBlock.create [
                                        TextBlock.text (t "auth.sessionExpired")
                                        TextBlock.foreground Error
                                        TextBlock.fontWeight FontWeight.SemiBold
                                        TextBlock.textWrapping TextWrapping.Wrap
                                    ]
                                    TextBlock.create [
                                        TextBlock.text (t (if svc.Auth.HasAnyAuthenticatedAccount then "auth.accountExpiredPartial" else "auth.queuePaused"))
                                        TextBlock.foreground ClayHover
                                        TextBlock.fontSize 12.0
                                        TextBlock.opacity 0.85
                                    ]
                                ]
                            ]
                        ]
                    ])
            ]
            :> IView

        let body : IView =
            ContentControl.create [
                ContentControl.content (
                    match page.Current with
                    | Library ->
                        LibraryView.viewWithNavigation libraryState.Current navigationFlush
                            (fun workno -> navigate (Detail workno))
                            (fun () -> navigate Downloads)
                        :> obj
                    | Downloads -> DownloadsView.view () :> obj
                    | Settings -> SettingsView.viewWithNavigation navigationFlush :> obj
                    | Detail workno -> DetailView.viewWithNavigation workno (fun () -> page.Set Library) navigationFlush :> obj)
            ]
            :> IView

        let children : IView list =
            nav
            :: (if needsRelogin.Current then [ sessionBanner ] else [])
            @ [ body ]

        DockPanel.create [
            DockPanel.background Paper
            DockPanel.children children
        ])

let view () = viewWithNavigation (ref emptyNavigationFlush)
