module DlsiteClient.App.Localization

open System
open System.Collections.Generic
open System.IO
open System.Globalization
open DlsiteClient.Core.Models
open System.Text.Json

type I18n() =
    let mutable map = Dictionary<string, string>(StringComparer.Ordinal)
    let mutable locale = "ja"

    member _.Locale = locale

    member _.Load(localeCode: string, localesDir: string) =
        locale <- localeCode
        let file =
            match localeCode with
            | "zh-TW" | "zh_TW" | "zh-Hant" -> "zh-TW.json"
            | _ -> "ja.json"
        let path = Path.Combine(localesDir, file)
        map.Clear()
        if File.Exists path then
            use doc = JsonDocument.Parse(File.ReadAllText path)
            for prop in doc.RootElement.EnumerateObject() do
                let v = prop.Value.GetString()
                map[prop.Name] <- if isNull v then "" else v
        else
            System.Console.Error.WriteLine("Locale file missing: " + path)

    member _.T(key: string) =
        match map.TryGetValue key with
        | true, v -> v
        | _ -> key

    member this.Tf(key: string, [<ParamArray>] args: obj[]) =
        let fmt = this.T key
        try String.Format(fmt, args) with _ -> fmt

let mutable globalI18n = I18n()

let t key = globalI18n.T key

/// Work type label: API display name, then the workType.<code> locale entry, then the raw code.
let workTypeLabel (apiName: string) (code: string) =
    if not (System.String.Equals(apiName, code, System.StringComparison.Ordinal)) then apiName
    else
        let key = "workType." + code
        let loc = t key
        if loc = key then code else loc
let tf key ([<ParamArray>] args) = globalI18n.Tf(key, args)

let launchErrorText key line = if line > 0 then tf key [| box line |] else t key

let errorText (ex: exn) =
    match ex with
    | :? WorkMetadataException as validation -> t validation.ErrorKey
    | :? DlsiteClient.Core.Services.MediaOpenException as media -> t media.ErrorKey
    | :? DlsiteClient.Platform.LaunchConfigurationException as config ->
        launchErrorText config.ErrorKey config.Line
    | _ ->
        match ex.Message with
        | "secret-service-unavailable" -> t "auth.secretServiceUnavailable"
        | "keychain-unavailable" -> t "auth.keychainUnavailable"
        | "steam-runtime-missing" -> t "launcher.steamRuntimeMissing"
        | message -> message


let uiCulture () =
    match globalI18n.Locale with
    | "zh-TW" | "zh_TW" | "zh-Hant" -> CultureInfo.GetCultureInfo "zh-TW"
    | _ -> CultureInfo.GetCultureInfo "ja-JP"

let playStatuses =
    [ PlayStatus.None, "playStatus.none"
      PlayStatus.Playing, "playStatus.playing"
      PlayStatus.Completed, "playStatus.completed"
      PlayStatus.OnHold, "playStatus.onHold" ]

let playtimeText (work: WorkItem) =
    if not work.LastPlayedAt.HasValue then "-"
    elif work.PlaySeconds < 60L then t "playtime.lessThanMinute"
    elif work.PlaySeconds < 3600L then tf "playtime.minutes" [| box (work.PlaySeconds / 60L) |]
    else tf "playtime.hoursMinutes" [| box (work.PlaySeconds / 3600L); box (work.PlaySeconds / 60L % 60L) |]

let lastPlayedText (work: WorkItem) =
    if work.LastPlayedAt.HasValue then work.LastPlayedAt.Value.ToLocalTime().ToString("g", uiCulture ())
    else "-"

let metadataError fallback (ex: exn) =
    match ex with
    | :? WorkMetadataException as validation -> t validation.ErrorKey
    | _ -> t fallback

let gpuVendorLabel (vendor: DlsiteClient.Platform.GpuVendor) =
    match vendor with
    | DlsiteClient.Platform.GpuVendor.Nvidia -> "NVIDIA"
    | DlsiteClient.Platform.GpuVendor.Amd -> "AMD"
    | DlsiteClient.Platform.GpuVendor.Intel -> "Intel"
    | _ -> "GPU"

let gpuStatusMessage (gpu: DlsiteClient.Platform.DiscreteGpuInfo) : string * bool =
    let vendor = gpuVendorLabel gpu.Vendor
    let driver = if String.IsNullOrWhiteSpace gpu.DriverName then "-" else gpu.DriverName
    let distro =
        if not (String.IsNullOrWhiteSpace gpu.DistroName) then gpu.DistroName
        elif not (String.IsNullOrWhiteSpace gpu.DistroId) then gpu.DistroId
        else "Linux"
    match gpu.Status with
    | DlsiteClient.Platform.DiscreteGpuStatus.ReadyNvidia ->
        tf "gpu.readyNvidia" [| box driver |], false
    | DlsiteClient.Platform.DiscreteGpuStatus.ReadyMesaPrime ->
        tf "gpu.readyMesaPrime" [| box vendor; box driver |], false
    | DlsiteClient.Platform.DiscreteGpuStatus.DriverMissing ->
        if gpu.IsImmutableOs then
            tf "gpu.driverMissingImmutable" [| box vendor; box distro |], true
        elif not (String.IsNullOrWhiteSpace gpu.InstallCommand) then
            tf "gpu.driverMissingCommand" [| box vendor; box distro; box gpu.InstallCommand |], true
        else
            tf "gpu.driverMissingGeneric" [| box vendor; box distro |], true
    | _ ->
        t "gpu.defaultOnly", false
