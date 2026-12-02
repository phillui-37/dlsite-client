using System.Globalization;
using DlsiteClient.Core.Models;
using DlsiteClient.Platform;

namespace DlsiteClient.Core.Services;

public enum SteamShortcutError
{
    None, NoSteamAccount, InvalidVdf, UnsupportedVdf, Conflict, ClientExecutableUnavailable, WriteFailed, SteamRunning
}

public sealed record SteamShortcutResult(SteamShortcutError Error, uint AccountId = 0, bool ArtworkCopied = false);

public sealed class SteamShortcutService(
    ISteamEnvironment environment,
    IReadOnlyList<string>? steamUserdataRootsOverride = null,
    Func<string?>? clientExecutableOverride = null,
    Action? beforeMove = null,
    Action<string>? beforeBackup = null,
    Func<bool>? isSteamRunningOverride = null)
{
    public const int MaxVdfBytes = 16 * 1024 * 1024;

    private bool IsSteamRunning() => isSteamRunningOverride?.Invoke()
        ?? (steamUserdataRootsOverride is null && environment.IsSteamRunning());

    private sealed record Account(uint Id, string Path, DateTime LastUse);
    private static readonly string[] ImageExtensions = [".jpg", ".jpeg", ".png", ".webp"];

    public SteamShortcutResult AddOrUpdateShortcut(WorkItem work, byte[]? artwork)
    {
        try
        {
            var account = SelectAccount();
            if (account is null)
                return new(SteamShortcutError.NoSteamAccount);

            var exe = SteamPaths.PersistentExecutable(clientExecutableOverride is null
                ? environment.ResolveClientExecutablePath() : clientExecutableOverride());
            if (exe is null)
                return new(SteamShortcutError.ClientExecutableUnavailable);

            if (IsSteamRunning())
                return new(SteamShortcutError.SteamRunning);

            using var accountLock = AcquireLock(account.Path);
            if (IsSteamRunning())
                return new(SteamShortcutError.SteamRunning);

            var config = Path.Combine(account.Path, "config");
            var shortcuts = Path.Combine(config, "shortcuts.vdf");
            var original = ReadIfPresent(shortcuts);
            var vdf = SteamShortcutsVdf.Parse(original ?? []);
            if (!vdf.TryUpsert(work.Workno, work.WorkName, $"\"{exe}\"",
                    $"\"{Path.GetDirectoryName(exe)}\"", out var appId))
                return new(SteamShortcutError.Conflict);

            var updated = vdf.Serialize();
            if (updated.Length > MaxVdfBytes)
                return new(SteamShortcutError.InvalidVdf);
            if (original is null || !original.AsSpan().SequenceEqual(updated))
                Commit(config, shortcuts, original, updated);

            return new(SteamShortcutError.None, account.Id, CopyArtwork(config, appId, artwork));
        }
        catch (SteamShortcutFormatException)
        {
            return new(SteamShortcutError.UnsupportedVdf);
        }
        catch (InvalidDataException)
        {
            return new(SteamShortcutError.InvalidVdf);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                   or System.Security.SecurityException)
        {
            return new(SteamShortcutError.WriteFailed);
        }
    }

    private Account? SelectAccount()
    {
        var roots = steamUserdataRootsOverride ?? environment.DiscoverUserdataRoots();
        var accounts = new Dictionary<string, Account>(OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        foreach (var root in roots.Where(Directory.Exists))
        {
            foreach (var path in Directory.EnumerateDirectories(root))
            {
                if (!uint.TryParse(Path.GetFileName(path), NumberStyles.None,
                        CultureInfo.InvariantCulture, out var id) || id == 0)
                    continue;

                var canonical = SteamPaths.CanonicalDirectory(path);
                if (!accounts.TryGetValue(canonical, out var previous) || id < previous.Id)
                {
                    var config = Path.Combine(canonical, "config");
                    accounts[canonical] = new(id, canonical,
                        Timestamp(config, "localconfig.vdf") ?? Timestamp(config, "shortcuts.vdf") ?? DateTime.MinValue);
                }
            }
        }

        return accounts.Values.OrderByDescending(account => account.LastUse)
            .ThenBy(account => account.Id).ThenBy(account => account.Path, StringComparer.Ordinal).FirstOrDefault();
    }

    private static DateTime? Timestamp(string config, string name)
    {
        var file = new FileInfo(Path.Combine(config, name));
        return file.Exists ? file.LastWriteTimeUtc : null;
    }

    private static FileStream AcquireLock(string account)
    {
        var path = Path.Combine(account, ".dlsite-shortcuts.lock");
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (elapsed.Elapsed < TimeSpan.FromSeconds(5))
            {
                Thread.Sleep(25);
            }
        }
    }

    private static byte[]? ReadIfPresent(string path)
    {
        try
        {
            using var input = File.OpenRead(path);
            if (input.Length > MaxVdfBytes)
                throw new InvalidDataException("Steam shortcuts exceed the size limit.");
            using var snapshot = new MemoryStream();
            Span<byte> buffer = stackalloc byte[8192];
            while (true)
            {
                var remaining = MaxVdfBytes + 1 - (int)snapshot.Length;
                var count = input.Read(buffer[..Math.Min(buffer.Length, remaining)]);
                if (count == 0)
                    return snapshot.ToArray();
                if (count == remaining)
                    throw new InvalidDataException("Steam shortcuts exceed the size limit.");
                snapshot.Write(buffer[..count]);
            }
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static void VerifySnapshot(string path, byte[]? original)
    {
        var current = ReadIfPresent(path);
        if (original is null ? current is not null : current is null || !original.AsSpan().SequenceEqual(current))
            throw new IOException("Steam shortcuts changed during the update.");
    }

    private void Commit(string config, string shortcuts, byte[]? original, byte[] updated)
    {
        Directory.CreateDirectory(config);
        WriteAtomically(shortcuts, updated, original is not null, () =>
        {
            VerifySnapshot(shortcuts, original);
            if (original is not null)
            {
                var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
                var suffix = Guid.NewGuid().ToString("N")[..12];
                var backup = $"{shortcuts}.bak-{stamp}-{suffix}";
                beforeBackup?.Invoke(backup);
                File.Copy(shortcuts, backup, overwrite: false);
            }
            beforeMove?.Invoke();
            VerifySnapshot(shortcuts, original);
        });
    }

    private static void WriteAtomically(string target, byte[] bytes, bool overwrite, Action? beforeCommit = null)
    {
        var temp = $"{target}.{Guid.NewGuid():N}.tmp";
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None
            };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var output = new FileStream(temp, options))
            {
                output.Write(bytes);
                output.Flush(flushToDisk: true);
            }

            beforeCommit?.Invoke();
            if (!OperatingSystem.IsWindows() && overwrite)
                File.SetUnixFileMode(temp, File.GetUnixFileMode(target));
            File.Move(temp, target, overwrite);
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }

    private static string? ImageExtension(ReadOnlySpan<byte> image)
    {
        if (image.StartsWith(new byte[] { 0xff, 0xd8, 0xff }))
            return ".jpg";
        if (image.StartsWith(new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a }))
            return ".png";
        if (image.Length >= 12 && image.StartsWith("RIFF"u8) && image[8..].StartsWith("WEBP"u8))
            return ".webp";
        return null;
    }

    private static bool CopyArtwork(string config, uint appId, byte[]? image)
    {
        if (image is null || ImageExtension(image) is not string extension)
            return false;

        var grid = Path.Combine(config, "grid");
        try { Directory.CreateDirectory(grid); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }

        var id = appId.ToString(CultureInfo.InvariantCulture);
        var copied = false;
        var failed = false;
        foreach (var slot in new[] { id + "p", id, id + "_hero" })
        {
            try
            {
                if (HasArtwork(grid, slot))
                    continue;
                WriteAtomically(Path.Combine(grid, slot + extension), image, overwrite: false, () =>
                {
                    if (HasArtwork(grid, slot))
                        throw new IOException("Steam grid artwork appeared during the update.");
                });
                copied = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed = true;
            }
        }
        return copied && !failed;
    }

    private static bool HasArtwork(string grid, string slot) =>
        Directory.EnumerateFiles(grid, slot + ".*").Any(path =>
            Path.GetFileNameWithoutExtension(path).Equals(slot, StringComparison.OrdinalIgnoreCase) &&
            ImageExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase));
}
