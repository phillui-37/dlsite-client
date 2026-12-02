module DlsiteClient.App.NestImportPrompt

open Avalonia.Controls
open DlsiteClient.App.Dialogs
open DlsiteClient.App.Localization
open DlsiteClient.App.Services
open DlsiteClient.App.UiAsync
open DlsiteClient.Platform

let private tryUpdate (svc: AppServices) (mutate: DlsiteClient.Core.Models.AppSettings -> unit) =
    try
        svc.Settings.QueueUpdate(mutate) |> ignore
    with ex ->
        // Never kill startup on settings I/O (AOT JSON bugs, disk, etc.)
        System.Diagnostics.Debug.WriteLine("NestImport settings update failed: " + ex.Message)

/// Windows first-run / settings trigger: offer Nest library/cache paths only (never credentials).
let maybeAskAsync (svc: AppServices) (owner: Window option) (onApplied: unit -> unit) =
    if svc.Settings.Current.NestImportAsked then ()
    else
        let mutable paths: NestPathImport = Unchecked.defaultof<_>
        if svc.NestImport.TryReadPaths(&paths) && not (isNull (box paths)) then
            let imported = paths
            runAsync
                (fun () -> confirmAsync (owner |> Option.map box) (t "settings.nestImport") (t "settings.nestImportTitle"))
                (fun accepted ->
                    if accepted then
                        tryUpdate svc (fun s ->
                            s.LibraryDirectory <- imported.LibraryDirectory
                            s.CacheDirectory <- imported.CacheDirectory
                            s.NestImportAsked <- true)
                        runPoolAsyncUnit
                            (fun () -> svc.Library.ReconcileLocalInstallsAsync())
                            (fun () -> ())
                            (fun _ -> ())
                        onApplied ()
                    else
                        tryUpdate svc (fun s -> s.NestImportAsked <- true))
                (fun _ ->
                    tryUpdate svc (fun s -> s.NestImportAsked <- true))
        else
            tryUpdate svc (fun s -> s.NestImportAsked <- true)
