module DlsiteClient.App.UpdatePreflight

open System
open System.Threading.Tasks
open DlsiteClient.App.Fmt
open DlsiteClient.App.Localization
open DlsiteClient.App.Services
open DlsiteClient.App.UiAsync
open DlsiteClient.Core.Models
open DlsiteClient.Core.Services

let private maxDetailLines = 12

let enqueueUpdateWithConflictCheck (svc: AppServices) (source: obj option) (works: WorkItem list) (isAlive: unit -> bool) (onQueued: unit -> unit) =
    let snapshot =
        works
        |> List.filter (fun work -> not work.IsUnmanagedLocal)
        |> List.distinctBy (fun work -> work.Workno)
    if not snapshot.IsEmpty then
        run
            (fun () ->
                let items = snapshot |> List.toArray
                let results = Array.zeroCreate<WorkItem * ModScanResult> items.Length
                let opts = ParallelOptions(MaxDegreeOfParallelism = 4)
                Parallel.For(0, items.Length, opts, fun i ->
                    let work = items.[i]
                    results.[i] <- (work, ModArtifactDetector.ScanInstallDirectory(work.InstallPath)))
                |> ignore
                results |> Array.toList)
            (fun scans ->
                if isAlive () then
                    let affected = scans |> List.filter (fun (_, scan) -> scan.HasWarnings)
                    if affected.IsEmpty then
                        svc.Downloads.Enqueue(snapshot, true)
                        onQueued ()
                    else
                        let allDetails =
                            affected
                            |> List.collect (fun (work, scan) ->
                                let label = if String.IsNullOrWhiteSpace work.WorkName then work.Workno else work.WorkName
                                let matches = scan.Matches |> Seq.truncate 4 |> Seq.toList
                                let lines =
                                    matches
                                    |> List.map (fun item ->
                                        let path =
                                            if item.Confidence = ModArtifactConfidence.PossibleConflict then
                                                fmt1 (t "update.conflictPossibleTag") item.RelativePath
                                            else item.RelativePath
                                        fmt2 (t "update.conflictWorkItem") label path)
                                let lines =
                                    if scan.ScanIncomplete then
                                        lines @ [ fmt2 (t "update.conflictWorkItem") label (t "update.conflictIncomplete") ]
                                    else lines
                                let extra = max 0 (scan.Matches.Count - matches.Length)
                                if extra > 0 then lines @ [ fmt1 (t "update.conflictMore") extra ] else lines)
                        let details =
                            if allDetails.Length > maxDetailLines then
                                (allDetails |> List.truncate (maxDetailLines - 1))
                                @ [ fmt1 (t "update.conflictMore") (allDetails.Length - (maxDetailLines - 1)) ]
                            else allDetails
                        runAsync (fun () ->
                            Dialogs.confirmWithDetailsAsync source
                                (fmt1 (t "update.conflictMessage") affected.Length)
                                details (t "update.conflictTitle"))
                            (fun confirmed ->
                                if confirmed && isAlive () then
                                    svc.Downloads.Enqueue(snapshot, true)
                                    onQueued ())
                            ignore)
            ignore
