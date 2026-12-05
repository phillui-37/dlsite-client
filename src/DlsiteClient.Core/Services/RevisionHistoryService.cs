using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using DlsiteClient.Core.Api;
using DlsiteClient.Core.Models;

namespace DlsiteClient.Core.Services;

public sealed class RevisionHistoryService
{
    private static readonly Regex DatePattern = new(@"\d{4}[/\-.年]\d{1,2}[/\-.月]\d{1,2}", RegexOptions.CultureInvariant);
    private readonly DlsiteApiClient _api;
    private readonly AuthSession _auth;
    private readonly SettingsService _settings;
    private readonly ConcurrentDictionary<string, Lazy<Task<WorkRevisionResult>>> _cache = new(StringComparer.Ordinal);

    public RevisionHistoryService(DlsiteApiClient api, AuthSession auth, SettingsService settings)
    { _api = api; _auth = auth; _settings = settings; }

    internal string? CurrentLocaleOverrideForTest { get; set; }

    public async Task<WorkRevisionResult> GetRevisionsAsync(WorkItem work, CancellationToken ct = default)
    {
        var locale = CurrentLocaleOverrideForTest ?? _settings.Current.ApiLocale;
        var section = !string.IsNullOrWhiteSpace(work.SiteId) && work.SiteId.All(char.IsAsciiLetter) ? work.SiteId : "maniax";
        section = section.ToLowerInvariant();
        var authenticated = _auth.TryResolveSessionForWork(work, out var session);
        var sid = authenticated ? session!.SessionId : "";
        var sessionKey = authenticated ? $"{session!.AccountId}:{session.Generation}" : "anon";
        var key = $"{work.Workno}|{section}|{locale}|{sessionKey}";
        var lazy = _cache.GetOrAdd(key, _ => new Lazy<Task<WorkRevisionResult>>(
            () => FetchAsync(work.Workno, section, locale, sid), LazyThreadSafetyMode.ExecutionAndPublication));
        var task = lazy.Value;
        try
        {
            var result = await task.WaitAsync(ct).ConfigureAwait(false);
            if (result.Status == WorkRevisionStatus.Unavailable) RemoveIfSame(key, lazy);
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested && !task.IsCompleted)
        {
            throw;
        }
        catch
        {
            RemoveIfSame(key, lazy);
            throw;
        }
    }

    private async Task<WorkRevisionResult> FetchAsync(string workno, string section, string locale, string sid)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var response = await _api.GetWorkRevisionsRawAsync(workno, section, locale, timeout.Token, sid).ConfigureAwait(false);
        if (!response.Ok) return new(WorkRevisionStatus.Unavailable, []);
        return ParseRevisions(response.Body, workno);
    }

    private void RemoveIfSame(string key, Lazy<Task<WorkRevisionResult>> lazy) =>
        ((ICollection<KeyValuePair<string, Lazy<Task<WorkRevisionResult>>>>)_cache)
        .Remove(new KeyValuePair<string, Lazy<Task<WorkRevisionResult>>>(key, lazy));

    public void ClearCache() => _cache.Clear();

    public static WorkRevisionResult ParseRevisions(string body, string? workno = null)
    {
        if (string.IsNullOrWhiteSpace(body)) return new(WorkRevisionStatus.Unavailable, []);
        var text = body.Trim();
        if (text.StartsWith("[", StringComparison.Ordinal) || text.StartsWith("{", StringComparison.Ordinal))
        {
            try
            {
                using var doc = JsonDocument.Parse(text);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Array) return ParseArray(root);
                if (root.ValueKind == JsonValueKind.Object)
                {
                    if (!root.EnumerateObject().Any()) return new(WorkRevisionStatus.Empty, []);
                    foreach (var name in new[] { "data", "revisions", "list", "history", workno ?? "" })
                        if (name.Length > 0 && root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array)
                            return ParseArray(value);
                    var mapped = new List<WorkRevisionEntry>();
                    foreach (var property in root.EnumerateObject())
                    {
                        if (!DatePattern.IsMatch(property.Name)) continue;
                        if (property.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(property.Value.GetString()))
                            mapped.Add(new(Clean(property.Name), null, Clean(property.Value.GetString()!)));
                        else if (property.Value.ValueKind == JsonValueKind.Object
                            && ParseObject(property.Value, property.Name) is { } parsed)
                            mapped.Add(parsed);
                    }
                    return mapped.Count == 0 ? new(WorkRevisionStatus.Unavailable, []) : Found(mapped);
                }
            }
            catch (JsonException) { return new(WorkRevisionStatus.Unavailable, []); }
        }
        if (HasLoginPageMarkers(text)) return new(WorkRevisionStatus.Unavailable, []);
        var container = ExtractRevisionHtmlContainer(text);
        if (container is not null)
        {
            var entries = ParseHtmlLinear(container);
            return entries.Count == 0 ? new(WorkRevisionStatus.Unavailable, []) : Found(entries);
        }
        return new(WorkRevisionStatus.Unavailable, []);
    }

    private static bool HasLoginPageMarkers(string html)
    {
        var pos = 0;
        var inHeading = false;
        var currentHeading = new System.Text.StringBuilder();
        var visible = new System.Text.StringBuilder(html.Length);
        while (pos < html.Length)
        {
            var lt = html.IndexOf('<', pos);
            if (lt < 0)
            {
                visible.Append(html, pos, html.Length - pos);
                if (inHeading) currentHeading.Append(html, pos, html.Length - pos);
                break;
            }
            visible.Append(html, pos, lt - pos);
            if (inHeading) currentHeading.Append(html, pos, lt - pos);
            if (TrySkipComment(html, lt, out var afterComment)) { pos = afterComment; continue; }
            var gt = FindTagEnd(html, lt);
            if (gt < 0) break;

            var tagSpan = html.AsSpan(lt + 1, gt - lt - 1);
            var isClosing = tagSpan.Length > 0 && tagSpan[0] == '/';
            var nameStart = isClosing ? 1 : 0;
            var nameEnd = nameStart;
            while (nameEnd < tagSpan.Length && char.IsAsciiLetterOrDigit(tagSpan[nameEnd])) nameEnd++;
            var tagName = tagSpan[nameStart..nameEnd];
            if (!isClosing && nameEnd < tagSpan.Length)
            {
                if (HasLoginTagAttribute(tagName, tagSpan[nameEnd..])) return true;
            }

            if (TrySkipRawTextElement(html, lt, gt, out var afterRaw)) { pos = afterRaw; continue; }
            if (StartsWithTag(html, lt, "<title") || StartsWithTag(html, lt, "<h1") || StartsWithTag(html, lt, "<h2"))
            {
                inHeading = true;
                currentHeading.Clear();
            }
            else if (StartsWithTag(html, lt, "</title") || StartsWithTag(html, lt, "</h1") || StartsWithTag(html, lt, "</h2"))
            {
                if (IsErrorPageHeading(currentHeading.ToString())) return true;
                inHeading = false;
                currentHeading.Clear();
            }
            pos = gt + 1;
        }
        if (inHeading && IsErrorPageHeading(currentHeading.ToString())) return true;
        return visible.ToString().Contains("購入できません", StringComparison.Ordinal);
    }

    private static bool IsErrorPageHeading(string rawHeading)
    {
        var heading = Regex.Replace(WebUtility.HtmlDecode(rawHeading), @"\s+", " ").Trim();
        return heading.Equals("SORRY", StringComparison.OrdinalIgnoreCase)
            || heading.Equals("SORRY!", StringComparison.OrdinalIgnoreCase)
            || heading.StartsWith("SORRY -", StringComparison.OrdinalIgnoreCase)
            || heading.StartsWith("SORRY |", StringComparison.OrdinalIgnoreCase)
            || heading.EndsWith("- SORRY", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasLoginTagAttribute(ReadOnlySpan<char> tagName, ReadOnlySpan<char> attrs)
    {
        var isForm = tagName.Equals("form", StringComparison.OrdinalIgnoreCase);
        var isInput = tagName.Equals("input", StringComparison.OrdinalIgnoreCase);
        var i = 0;
        while (i < attrs.Length)
        {
            while (i < attrs.Length && (char.IsWhiteSpace(attrs[i]) || attrs[i] == '/')) i++;
            if (i >= attrs.Length) break;
            var nameStart = i;
            while (i < attrs.Length && !char.IsWhiteSpace(attrs[i]) && attrs[i] is not ('=' or '/')) i++;
            var name = attrs[nameStart..i];
            while (i < attrs.Length && char.IsWhiteSpace(attrs[i])) i++;
            if (i >= attrs.Length || attrs[i] != '=') continue;
            i++;
            while (i < attrs.Length && char.IsWhiteSpace(attrs[i])) i++;
            if (i >= attrs.Length) break;
            ReadOnlySpan<char> value;
            if (attrs[i] is '"' or '\'')
            {
                var q = attrs[i++];
                var valStart = i;
                while (i < attrs.Length && attrs[i] != q) i++;
                value = attrs[valStart..i];
                if (i < attrs.Length) i++;
            }
            else
            {
                var valStart = i;
                while (i < attrs.Length && !char.IsWhiteSpace(attrs[i])) i++;
                value = attrs[valStart..i];
            }
            if (isInput && name.Equals("type", StringComparison.OrdinalIgnoreCase)
                && value.Trim().Equals("password", StringComparison.OrdinalIgnoreCase))
                return true;
            if ((name.Equals("href", StringComparison.OrdinalIgnoreCase)
                 || name.Equals("action", StringComparison.OrdinalIgnoreCase)
                 || name.Equals("src", StringComparison.OrdinalIgnoreCase))
                && IsLoginNavigationUrl(value, isForm))
                return true;
        }
        return false;
    }

    private static bool IsLoginNavigationUrl(ReadOnlySpan<char> raw, bool isForm)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0) return false;
        var q = trimmed.IndexOfAny('?', '#');
        var withoutQuery = q >= 0 ? trimmed[..q] : trimmed;
        var candidate = withoutQuery.ToString();
        if (Uri.TryCreate(candidate, UriKind.Absolute, out var abs))
        {
            if (abs.Host.Equals("login.dlsite.com", StringComparison.OrdinalIgnoreCase)) return true;
            if (abs.AbsolutePath.Contains("oauth2/auth", StringComparison.OrdinalIgnoreCase)) return true;
            return isForm && abs.AbsolutePath.Contains("/login", StringComparison.OrdinalIgnoreCase);
        }
        if (withoutQuery.Contains("login.dlsite.com".AsSpan(), StringComparison.OrdinalIgnoreCase)
            || withoutQuery.Contains("oauth2/auth".AsSpan(), StringComparison.OrdinalIgnoreCase))
            return true;
        return isForm && withoutQuery.Contains("/login".AsSpan(), StringComparison.OrdinalIgnoreCase);
    }

    private static bool TrySkipRawTextElement(string html, int lt, int gt, out int afterClose)
    {
        afterClose = gt + 1;
        string? closePrefix = StartsWithTag(html, lt, "<script") ? "</script"
            : StartsWithTag(html, lt, "<style") ? "</style"
            : null;
        if (closePrefix is null) return false;
        var pos = gt + 1;
        while (pos < html.Length)
        {
            var closeLt = html.IndexOf('<', pos);
            if (closeLt < 0) { afterClose = html.Length; return true; }
            if (StartsWithTag(html, closeLt, closePrefix))
            {
                var closeGt = html.IndexOf('>', closeLt + closePrefix.Length);
                afterClose = closeGt < 0 ? html.Length : closeGt + 1;
                return true;
            }
            pos = closeLt + 1;
        }
        afterClose = html.Length;
        return true;
    }

    private static readonly HashSet<string> RevisionMarkers = new(StringComparer.OrdinalIgnoreCase)
        { "work_revision", "update_history", "revision_history", "ver_up" };

    private static string? ExtractRevisionHtmlContainer(string html)
    {
        var pos = 0;
        while (pos < html.Length)
        {
            var lt = html.IndexOf('<', pos);
            if (lt < 0) return null;
            if (TrySkipComment(html, lt, out var afterComment)) { pos = afterComment; continue; }
            var gt = FindTagEnd(html, lt);
            if (gt < 0) return null;
            if (TrySkipRawTextElement(html, lt, gt, out var afterRaw)) { pos = afterRaw; continue; }
            pos = gt + 1;
            if (lt + 1 >= html.Length || html[lt + 1] is '/' or '!' or '?') continue;
            var tagSpan = html.AsSpan(lt + 1, gt - lt - 1);
            var nameEnd = 0;
            while (nameEnd < tagSpan.Length && char.IsAsciiLetterOrDigit(tagSpan[nameEnd])) nameEnd++;
            if (nameEnd == 0) continue;
            if (nameEnd < tagSpan.Length && !char.IsWhiteSpace(tagSpan[nameEnd]) && tagSpan[nameEnd] != '/') continue;
            var tagName = tagSpan[..nameEnd].ToString().ToLowerInvariant();
            if (tagName is not ("div" or "section" or "dl" or "table" or "ul")) continue;
            var (hasMarker, selfClosing) = InspectTagAttributes(tagSpan[nameEnd..]);
            if (!hasMarker || selfClosing) continue;
            var closeEnd = FindMatchingCloseTagEnd(html, gt + 1, tagName);
            return html[(gt + 1)..closeEnd];
        }
        return null;
    }

    private static bool TrySkipComment(string html, int lt, out int afterComment)
    {
        afterComment = lt;
        if (lt + 3 < html.Length && html.AsSpan(lt, 4).Equals("<!--", StringComparison.Ordinal))
        {
            var end = html.IndexOf("-->", lt + 4, StringComparison.Ordinal);
            afterComment = end < 0 ? html.Length : end + 3;
            return true;
        }
        return false;
    }

    private static int FindTagEnd(string html, int lt)
    {
        char quote = '\0';
        for (var i = lt + 1; i < html.Length; i++)
        {
            var c = html[i];
            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
                continue;
            }
            if (c is '"' or '\'') quote = c;
            else if (c == '>') return i;
        }
        return -1;
    }

    private static (bool HasMarker, bool SelfClosing) InspectTagAttributes(ReadOnlySpan<char> attrs)
    {
        var i = 0;
        var hasMarker = false;
        var selfClosing = false;
        while (i < attrs.Length)
        {
            while (i < attrs.Length && char.IsWhiteSpace(attrs[i])) i++;
            if (i >= attrs.Length) break;
            if (attrs[i] == '/')
            {
                i++;
                while (i < attrs.Length && char.IsWhiteSpace(attrs[i])) i++;
                if (i >= attrs.Length) { selfClosing = true; break; }
                continue;
            }
            var nameStart = i;
            while (i < attrs.Length && !char.IsWhiteSpace(attrs[i]) && attrs[i] is not ('=' or '/')) i++;
            var name = attrs[nameStart..i];
            while (i < attrs.Length && char.IsWhiteSpace(attrs[i])) i++;
            if (i >= attrs.Length || attrs[i] != '=') continue;
            i++;
            while (i < attrs.Length && char.IsWhiteSpace(attrs[i])) i++;
            if (i >= attrs.Length) break;
            ReadOnlySpan<char> value;
            if (attrs[i] is '"' or '\'')
            {
                var q = attrs[i++];
                var valStart = i;
                while (i < attrs.Length && attrs[i] != q) i++;
                value = attrs[valStart..i];
                if (i < attrs.Length) i++;
            }
            else
            {
                var valStart = i;
                while (i < attrs.Length && !char.IsWhiteSpace(attrs[i])) i++;
                value = attrs[valStart..i];
            }
            if (name.Equals("id", StringComparison.OrdinalIgnoreCase))
            {
                if (RevisionMarkers.Contains(value.ToString())) hasMarker = true;
            }
            else if (name.Equals("class", StringComparison.OrdinalIgnoreCase))
            {
                var str = value.ToString();
                foreach (var token in str.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                    if (RevisionMarkers.Contains(token)) hasMarker = true;
            }
        }
        return (hasMarker, selfClosing);
    }

    private static int FindMatchingCloseTagEnd(string html, int start, string tagName)
    {
        var depth = 1;
        var pos = start;
        var openPrefix = "<" + tagName;
        var closePrefix = "</" + tagName;
        while (pos < html.Length)
        {
            var lt = html.IndexOf('<', pos);
            if (lt < 0) return html.Length;
            if (TrySkipComment(html, lt, out var afterComment)) { pos = afterComment; continue; }
            var gt = FindTagEnd(html, lt);
            if (gt < 0) return html.Length;
            if (TrySkipRawTextElement(html, lt, gt, out var afterRaw)) { pos = afterRaw; continue; }
            if (StartsWithTag(html, lt, closePrefix))
            {
                depth--;
                if (depth == 0) return lt;
            }
            else if (StartsWithTag(html, lt, openPrefix))
            {
                var attrStart = lt + openPrefix.Length;
                var (_, nestedSelfClosing) = InspectTagAttributes(html.AsSpan(attrStart, gt - attrStart));
                if (!nestedSelfClosing) depth++;
            }
            pos = gt + 1;
        }
        return html.Length;
    }

    private static bool StartsWithTag(string html, int pos, string prefix)
    {
        if (pos + prefix.Length >= html.Length) return false;
        if (!html.AsSpan(pos, prefix.Length).Equals(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        var next = html[pos + prefix.Length];
        return next is '>' or '/' || char.IsWhiteSpace(next);
    }

    private static List<WorkRevisionEntry> ParseHtmlLinear(string html)
    {
        var result = new List<WorkRevisionEntry>();
        var pos = 0;
        while (pos < html.Length && result.Count < 50)
        {
            if (!TryReadTagContent(html, pos, "dt", out var dtInner, out var afterDt)) break;
            pos = afterDt;
            if (!TryReadNextTagContent(html, pos, "dd", out var ddInner, out var afterDd)) continue;
            pos = afterDd;
            var date = CleanHtml(dtInner);
            var summary = CleanHtml(ddInner);
            if (DatePattern.IsMatch(date) && summary.Length > 0) result.Add(new(date, null, summary));
        }
        pos = 0;
        while (pos < html.Length && result.Count < 50)
        {
            if (!TryReadTagContent(html, pos, "tr", out var trInner, out var afterTr)) break;
            pos = afterTr;
            var cells = new List<string>(4);
            var cellPos = 0;
            while (cellPos < trInner.Length && cells.Count < 8)
            {
                if (!TryReadTagContent(trInner, cellPos, "td", out var tdInner, out var afterTd)) break;
                cells.Add(tdInner);
                cellPos = afterTd;
            }
            if (cells.Count < 2) continue;
            var date = CleanHtml(cells[0]);
            if (!DatePattern.IsMatch(date)) continue;
            var summary = CleanHtml(string.Join(" ", cells.Skip(1)));
            if (summary.Length > 0) result.Add(new(date, null, summary));
        }
        return result;
    }

    private static bool TryReadTagContent(string html, int start, string tag, out string inner, out int nextPos)
    {
        inner = "";
        nextPos = html.Length;
        var openPrefix = "<" + tag;
        var closePrefix = "</" + tag;
        var pos = start;
        while (pos < html.Length)
        {
            var lt = html.IndexOf('<', pos);
            if (lt < 0) return false;
            if (TrySkipComment(html, lt, out var afterComment)) { pos = afterComment; continue; }
            var gt = FindTagEnd(html, lt);
            if (gt < 0) return false;
            if (TrySkipRawTextElement(html, lt, gt, out var afterRaw)) { pos = afterRaw; continue; }
            if (!StartsWithTag(html, lt, openPrefix)) { pos = gt + 1; continue; }
            var closeStart = FindCloseTag(html, gt + 1, openPrefix, closePrefix, out var closeEnd);
            if (closeStart < 0) { pos = gt + 1; continue; }
            inner = html[(gt + 1)..closeStart];
            nextPos = closeEnd;
            return true;
        }
        return false;
    }

    private static bool TryReadNextTagContent(string html, int start, string tag, out string inner, out int nextPos)
    {
        inner = "";
        nextPos = start;
        var pos = start;
        while (pos < html.Length)
        {
            while (pos < html.Length && char.IsWhiteSpace(html[pos])) pos++;
            if (TrySkipComment(html, pos, out var afterComment)) { pos = afterComment; continue; }
            if (pos < html.Length && html[pos] == '<')
            {
                var triviaGt = FindTagEnd(html, pos);
                if (triviaGt >= 0 && TrySkipRawTextElement(html, pos, triviaGt, out var afterRaw))
                {
                    pos = afterRaw;
                    continue;
                }
            }
            break;
        }
        var openPrefix = "<" + tag;
        var closePrefix = "</" + tag;
        if (!StartsWithTag(html, pos, openPrefix)) return false;
        var gt = FindTagEnd(html, pos);
        if (gt < 0) return false;
        var closeStart = FindCloseTag(html, gt + 1, openPrefix, closePrefix, out var closeEnd);
        if (closeStart < 0) return false;
        inner = html[(gt + 1)..closeStart];
        nextPos = closeEnd;
        return true;
    }

    private static int FindCloseTag(string html, int start, string openPrefix, string closePrefix, out int afterClose)
    {
        afterClose = html.Length;
        var pos = start;
        while (pos < html.Length)
        {
            var lt = html.IndexOf('<', pos);
            if (lt < 0) return -1;
            if (TrySkipComment(html, lt, out var afterComment)) { pos = afterComment; continue; }
            var gt = FindTagEnd(html, lt);
            if (gt < 0) return -1;
            if (TrySkipRawTextElement(html, lt, gt, out var afterRaw)) { pos = afterRaw; continue; }
            if (StartsWithTag(html, lt, closePrefix))
            {
                afterClose = gt + 1;
                return lt;
            }
            // Do not scan past another unclosed sibling opening tag of the same name (keeps parsing O(N)).
            if (StartsWithTag(html, lt, openPrefix)) return -1;
            pos = gt + 1;
        }
        return -1;
    }

    private static WorkRevisionResult ParseArray(JsonElement array)
    {
        if (array.GetArrayLength() == 0) return new(WorkRevisionStatus.Empty, []);
        var entries = array.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object)
            .Select(x => ParseObject(x, "")).Where(x => x is not null).Select(x => x!).ToList();
        return entries.Count == 0 ? new(WorkRevisionStatus.Unavailable, []) : Found(entries);
    }

    private static WorkRevisionEntry? ParseObject(JsonElement obj, string fallbackDate)
    {
        var date = GetString(obj, "date", "update_date", "regist_date", "created_at", "updated_at", "revision_date") ?? fallbackDate;
        var version = GetString(obj, "version", "ver", "revision");
        var summary = GetString(obj, "comment", "description", "body", "text", "note", "notes", "content", "message", "title");
        if ((string.IsNullOrWhiteSpace(date) && string.IsNullOrWhiteSpace(version)) || string.IsNullOrWhiteSpace(summary)) return null;
        return new(Clean(date), NullIfEmpty(Clean(version ?? "")), Clean(summary));
    }

    private static string? GetString(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (!obj.TryGetProperty(name, out var value)) continue;
            if (value.ValueKind == JsonValueKind.String) return value.GetString();
            if (value.ValueKind == JsonValueKind.Number) return value.GetRawText();
        }
        return null;
    }

    private static string CleanHtml(string value) => Clean(Regex.Replace(WebUtility.HtmlDecode(StripHtmlMarkup(value)), @"\s+", " ").Trim());

    private static string StripHtmlMarkup(string html)
    {
        var sb = new System.Text.StringBuilder(html.Length);
        var pos = 0;
        while (pos < html.Length)
        {
            var lt = html.IndexOf('<', pos);
            if (lt < 0) { sb.Append(html, pos, html.Length - pos); break; }
            sb.Append(html, pos, lt - pos);
            if (TrySkipComment(html, lt, out var afterComment))
            {
                sb.Append(' ');
                pos = afterComment;
                continue;
            }
            var gt = FindTagEnd(html, lt);
            if (gt < 0) break;
            if (TrySkipRawTextElement(html, lt, gt, out var afterRaw))
            {
                sb.Append(' ');
                pos = afterRaw;
                continue;
            }
            sb.Append(' ');
            pos = gt + 1;
        }
        return sb.ToString();
    }
    private static string Clean(string value) => new string(value.Where(c => !char.IsControl(c) || c == '\n').Take(2000).ToArray()).Trim();
    private static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;
    private static WorkRevisionResult Found(IEnumerable<WorkRevisionEntry> entries) =>
        new(WorkRevisionStatus.Found, entries.Take(50).ToArray());
}
