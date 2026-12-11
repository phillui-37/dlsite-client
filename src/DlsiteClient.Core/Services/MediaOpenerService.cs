using System.ComponentModel;
using System.IO.Enumeration;
using DlsiteClient.Core.Models;
using DlsiteClient.Core.Storage;
using DlsiteClient.Platform;
using Microsoft.Extensions.Logging;

namespace DlsiteClient.Core.Services;

public sealed class MediaOpenException(string errorKey) : Exception(errorKey)
{
    public string ErrorKey { get; } = errorKey;
}

public sealed record MediaOpenResult(MediaFilter Category, string TargetPath, string? AppPath,
    bool HelperStillRunning = false, Task<int>? HelperExitCode = null);

public sealed class MediaOpenerService(
    LibraryDatabase db,
    SettingsService settings,
    IShell shell,
    ILogger<MediaOpenerService> logger,
    Func<string, bool>? isExecutable = null)
{
    private static readonly HashSet<string> PlaylistExtensions = new(StringComparer.OrdinalIgnoreCase) { ".m3u8", ".m3u", ".pls" };
    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase) { ".flac", ".wav", ".mp3", ".m4a", ".ogg", ".opus", ".aac", ".wma" };
    private static readonly HashSet<string> BookExtensions = new(StringComparer.OrdinalIgnoreCase) { ".pdf", ".cbz", ".cbr", ".epub" };
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".webp", ".avif", ".gif", ".bmp" };
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase) { ".mp4", ".mkv", ".webm", ".mov", ".avi", ".wmv", ".m4v" };

    public string? GetConfiguredAppPath(MediaFilter category) => category switch
    {
        MediaFilter.Audio => settings.Current.AudioPlayerPath,
        MediaFilter.Images => settings.Current.ImageViewerPath,
        MediaFilter.Videos => settings.Current.VideoPlayerPath,
        _ => null
    };

    public static string ResolveOpenTarget(MediaFilter category, string installPath, bool hasCustomApp)
    {
        var root = Path.GetFullPath(installPath);
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new MediaOpenException("mediaOpen.installMissing");

        var entries = new FileSystemEnumerable<string>(root, (ref FileSystemEntry entry) => entry.ToFullPath(),
            new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            })
        {
            ShouldIncludePredicate = (ref FileSystemEntry entry) => !entry.IsDirectory,
            ShouldRecursePredicate = (ref FileSystemEntry entry) =>
                !entry.FileName.Equals(".dlsite-client", StringComparison.OrdinalIgnoreCase)
        };
        var files = entries
            .Select(path => new { Path = path, Relative = Path.GetRelativePath(root, path) })
            .OrderBy(file => PathDepth(file.Relative))
            .ThenBy(file => file.Relative, StringComparer.OrdinalIgnoreCase)
            .ThenBy(file => file.Relative, StringComparer.Ordinal)
            .Select(file => file.Path)
            .ToArray();

        string? First(HashSet<string> extensions) => files.FirstOrDefault(path => extensions.Contains(Path.GetExtension(path)));
        var target = category switch
        {
            MediaFilter.Audio => First(PlaylistExtensions)
                ?? (hasCustomApp && files.Count(path => AudioExtensions.Contains(Path.GetExtension(path))) > 1
                    ? root : First(AudioExtensions)),
            MediaFilter.Images => First(BookExtensions) ?? First(ImageExtensions),
            MediaFilter.Videos => First(VideoExtensions),
            _ => null
        };
        return target ?? root;
    }

    public MediaOpenResult Open(string workno)
    {
        var work = db.GetWork(workno) ?? throw new MediaOpenException("launcher.workNotFound");
        var category = LibraryService.ClassifyMedia(work.WorkType);
        if (string.IsNullOrWhiteSpace(work.InstallPath) || !Directory.Exists(work.InstallPath))
            throw new MediaOpenException("mediaOpen.installMissing");
        var app = GetConfiguredAppPath(category)?.Trim();
        if (app is { Length: 0 }) app = null;
        if (!LaunchProfileParser.ValidateExternalAppPath(app, isExecutable))
            throw new MediaOpenException("mediaOpen.appInvalid");
        try
        {
            var target = ResolveOpenTarget(category, work.InstallPath, app is not null);
            if (app is null)
            {
                var result = shell.OpenPath(target);
                return new(category, target, null, !result.ConfirmedExited, result.ExitCodeTask);
            }

            try
            {
                shell.OpenWithApp(app, target);
            }
            catch (Win32Exception ex) when (IsInvalidApplication(ex.NativeErrorCode))
            {
                logger.LogWarning(ex, "Configured media application could not start for {Workno}", workno);
                throw new MediaOpenException("mediaOpen.appInvalid");
            }
            catch (FileNotFoundException) when (!LaunchProfileParser.ValidateExternalAppPath(app, isExecutable))
            {
                throw new MediaOpenException("mediaOpen.appInvalid");
            }
            return new(category, target, app);
        }
        catch (Exception ex) when (ex is not MediaOpenException)
        {
            logger.LogWarning(ex, "External media open failed for {Workno}", workno);
            throw new MediaOpenException("mediaOpen.openFailed");
        }
    }
    private static int PathDepth(string relativePath)
    {
        var depth = 0;
        foreach (var ch in relativePath)
            if (ch == Path.DirectorySeparatorChar || ch == Path.AltDirectorySeparatorChar)
                depth++;
        return depth;
    }

    private static bool IsInvalidApplication(int code) =>
        OperatingSystem.IsWindows() ? code is 2 or 3 or 5 or 191 or 192 or 193 or 216
        : (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) && code is 2 or 8 or 13;
}
