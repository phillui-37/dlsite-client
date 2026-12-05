using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using DlsiteClient.Core.Api;
using DlsiteClient.Core.Models;
using DlsiteClient.Core.Storage;

namespace DlsiteClient.Core.Services;

public sealed class LocalImportService
{
    private static readonly Regex WorknoRegex = new(@"(?<![A-Za-z0-9])((?:RJ|BJ|VJ)[0-9]{6,8})(?![A-Za-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private readonly LibraryDatabase _db;
    private readonly DlsiteApiClient _api;
    private readonly DownloadQueueService _downloads;
    private readonly LibraryService _library;

    public LocalImportService(LibraryDatabase db, DlsiteApiClient api, DownloadQueueService downloads, LibraryService library)
    { _db = db; _api = api; _downloads = downloads; _library = library; }

    public static bool TryExtractWorkno(string folderName, out string workno)
    {
        var match = WorknoRegex.Match(folderName);
        workno = match.Success ? match.Groups[1].Value.ToUpperInvariant() : "";
        return match.Success;
    }

    public static string[] StoreSectionsForWorkno(string workno) => workno.StartsWith("RJ", StringComparison.OrdinalIgnoreCase)
        ? ["maniax", "home"] : workno.StartsWith("BJ", StringComparison.OrdinalIgnoreCase)
        ? ["books", "maniax"] : workno.StartsWith("VJ", StringComparison.OrdinalIgnoreCase)
        ? ["pro", "maniax"] : ["maniax"];

    public async Task<LocalImportResult> ImportFolderAsync(string rootPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rootPath)) throw new ArgumentException(nameof(rootPath));
        if (!IsSafePathWithoutReparseOrRecovery(rootPath)) throw new ArgumentException(nameof(rootPath));
        if (!Directory.Exists(rootPath)) throw new DirectoryNotFoundException(rootPath);
        if ((File.GetAttributes(rootPath) & FileAttributes.ReparsePoint) != 0) throw new ArgumentException(nameof(rootPath));
        var candidates = new List<(string Workno, string Path, int Depth)>();
        var pending = new Queue<(string Path, int Depth)>();
        pending.Enqueue((RecoveryPaths.Normalize(rootPath), 0));
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (path, depth) = pending.Dequeue();
            if (TryExtractWorkno(Path.GetFileName(path), out var workno))
            { candidates.Add((workno, path, depth)); continue; }
            if (depth == 3) continue;
            foreach (var child in Directory.EnumerateDirectories(path))
            {
                var name = Path.GetFileName(child);
                if (string.Equals(name, ".dlsite-client", StringComparison.OrdinalIgnoreCase)) continue;
                if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) continue;
                pending.Enqueue((child, depth + 1));
            }
        }
        var selected = candidates.GroupBy(x => x.Workno, StringComparer.Ordinal)
            .SelectMany(group => group.OrderBy(x => x.Depth).ThenBy(x => x.Path, StringComparer.Ordinal).Take(1)).ToList();
        var duplicateCount = candidates.Count - selected.Count;
        var imported = 0; var linked = 0; var fallback = 0; var skipped = 0; var active = 0;
        var importedWorknos = new ConcurrentBag<string>();
        var toHydrate = new List<(string Workno, string Path)>();
        foreach (var candidate in selected)
        {
            var stub = CreateLocal(candidate.Workno, candidate.Path, "", "", "", "", 0, 0, null, null, null, "[]");
            if (_db.GetWork(candidate.Workno) is not null)
            {
                var reserved = _downloads.TryExecuteIfNotDownloading(candidate.Workno, () =>
                {
                    if (!IsSafePathWithoutReparseOrRecovery(candidate.Path) || !Directory.Exists(candidate.Path))
                    { skipped++; return; }
                    if (_db.InsertOrLinkLocalWork(stub, out _, out var wasLinked) && wasLinked) linked++;
                    else skipped++;
                });
                if (!reserved) active++;
            }
            else if (_downloads.IsWorkActive(candidate.Workno)) active++;
            else toHydrate.Add((candidate.Workno, candidate.Path));
        }
        await Parallel.ForEachAsync(toHydrate, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (candidate, token) =>
            {
                var hydrated = await HydrateWorkFromPublicAsync(candidate.Workno, candidate.Path, token).ConfigureAwait(false);
                var reserved = _downloads.TryExecuteIfNotDownloading(candidate.Workno, () =>
                {
                    if (!IsSafePathWithoutReparseOrRecovery(candidate.Path) || !Directory.Exists(candidate.Path))
                    { Interlocked.Increment(ref skipped); return; }
                    if (_db.InsertOrLinkLocalWork(hydrated.Work, out var wasExisting, out var wasLinked))
                    {
                        if (!wasExisting)
                        {
                            if (!hydrated.Found) Interlocked.Increment(ref fallback);
                            Interlocked.Increment(ref imported);
                            importedWorknos.Add(candidate.Workno);
                        }
                        else if (wasLinked) Interlocked.Increment(ref linked);
                        else Interlocked.Increment(ref skipped);
                    }
                    else Interlocked.Increment(ref skipped);
                });
                if (!reserved) Interlocked.Increment(ref active);
            }).ConfigureAwait(false);
        _library.Reload();
        return new(imported, linked, fallback, skipped, duplicateCount, active,
            importedWorknos.OrderBy(x => x, StringComparer.Ordinal).ToArray());
    }

    public async Task<bool> RefreshUnmanagedMetadataAsync(string workno, CancellationToken ct = default)
    {
        var existing = _db.GetWork(workno);
        if (existing is null || !existing.IsUnmanagedLocal) return false;
        var result = await HydrateWorkFromPublicAsync(workno, existing.InstallPath ?? "", ct).ConfigureAwait(false);
        if (!result.Found) return false;
        var updated = _db.UpdateLocalWorkMetadata(result.Work);
        if (updated) _library.Reload();
        return updated;
    }

    private async Task<(WorkItem Work, bool Found)> HydrateWorkFromPublicAsync(string workno, string path, CancellationToken ct)
    {
        var sections = StoreSectionsForWorkno(workno);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        foreach (var section in sections)
        {
            JsonDocument? document;
            try
            {
                document = await _api.GetProductJsonAsync(workno, deadline.Token, section, sessionIdOverride: "").ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { continue; }
            using var doc = document;
            if (doc is null) continue;
            try
            {
            var item = doc.RootElement;
            if (item.ValueKind == JsonValueKind.Array && item.GetArrayLength() > 0) item = item[0];
            if (item.ValueKind != JsonValueKind.Object) continue;
            string Text(string key) => item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
            string? Optional(string key) => item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            var rawName = Text("work_name");
            var maker = Text("maker_name");
            var workType = Text("work_type");
            var imageMain = Image(item, "image_main");
            var imageThumb = Image(item, "image_thumb") ?? imageMain;
            double rate = 0;
            var hasRating = item.TryGetProperty("rate_average_2dp", out var rating) && rating.ValueKind == JsonValueKind.Number && rating.TryGetDouble(out rate);
            var point = hasRating ? (int)Math.Round(rate * 10) : 0;
            var size = Number(item, "file_size", "contents_file_size");
            var hasGenres = LibraryService.TryExtractGenres(item, out var genres);
            var salesDate = Optional("sales_date");
            if (rawName.Length == 0 && maker.Length == 0 && workType.Length == 0 && imageMain is null && imageThumb is null && !hasRating && !hasGenres && salesDate is null)
                continue;
            var name = rawName.Length > 0 ? rawName : DeriveFallbackTitle(path, workno);
            var tags = hasGenres
                ? System.Text.Json.JsonSerializer.Serialize(genres, DlsiteClient.Core.Serialization.AppJsonContext.Default.ListString) : "[]";
            var hydrated = CreateLocal(workno, path, name, maker, workType,
                Text("site_id").Length > 0 ? Text("site_id") : section, size, point,
                Optional("regist_date"), salesDate, imageThumb, tags);
            hydrated.MainImageUrl = imageMain;
            return (hydrated, true);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { continue; }
        }
        var fallbackWork = CreateLocal(workno, path, DeriveFallbackTitle(path, workno), "", "", sections[0], 0, 0, null, null, null, "[]");
        return (fallbackWork, false);
    }

    private static bool IsSafePathWithoutReparseOrRecovery(string path)
    {
        var current = RecoveryPaths.Normalize(path);
        while (!string.IsNullOrEmpty(current))
        {
            if (string.Equals(Path.GetFileName(current), ".dlsite-client", StringComparison.OrdinalIgnoreCase))
                return false;
            if (Directory.Exists(current)
                && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0
                && !RecoveryPaths.IsMacOsSystemRootLink(current))
                return false;
            current = Directory.GetParent(current)?.FullName ?? "";
        }
        return true;
    }

    private static WorkItem CreateLocal(string workno, string path, string name, string maker, string type, string site,
        long size, int point, string? regist, string? sales, string? thumb, string tags) => new()
    {
        Workno = workno, SourceKind = WorkSourceKind.Local, WorkName = name, MakerName = maker,
        WorkType = type, SiteId = site, ContentsFileSize = size, Point = point, RegistDate = regist,
        SalesDate = sales, ThumbUrl = NormalizeImage(thumb), IsDownloaded = true, InstallPath = path,
        LocalUpdateDate = LibraryService.InferDirectoryStamp(path), TagsJson = tags
    };

    private static string? Image(JsonElement item, string key)
    {
        if (!item.TryGetProperty(key, out var value)) return null;
        if (value.ValueKind == JsonValueKind.String) return NormalizeImage(value.GetString());
        if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("url", out var url) && url.ValueKind == JsonValueKind.String)
            return NormalizeImage(url.GetString());
        return null;
    }

    private static string? NormalizeImage(string? value) => value?.StartsWith("//", StringComparison.Ordinal) == true ? "https:" + value : value;
    private static long Number(JsonElement item, string first, string second)
    {
        if (item.TryGetProperty(first, out var v) && TryLong(v, out var n)) return n;
        return item.TryGetProperty(second, out v) && TryLong(v, out n) ? n : 0;
    }
    private static bool TryLong(JsonElement value, out long number)
    {
        if (value.ValueKind == JsonValueKind.Number) return value.TryGetInt64(out number);
        if (value.ValueKind == JsonValueKind.String)
            return long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number);
        number = 0;
        return false;
    }
    private static string DeriveFallbackTitle(string path, string workno)
    {
        var name = Path.GetFileName(path);
        var cleaned = WorknoRegex.Replace(name, "").Trim(' ', '-', '_', '[', ']', '(', ')');
        return cleaned.Length == 0 ? workno : cleaned;
    }
}
