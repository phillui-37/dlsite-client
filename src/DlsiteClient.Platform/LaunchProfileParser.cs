using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Text;

namespace DlsiteClient.Platform;

public readonly record struct LaunchProfileError(string Key, int Line = 0);

public sealed class LaunchConfigurationException(string key, int line = 0) : Exception(key)
{
    public string ErrorKey { get; } = key;
    public int Line { get; } = line;
}

public static class LaunchProfileParser
{
    public static bool TryParseArgs(string? input, out IReadOnlyList<string> args, out LaunchProfileError error)
    {
        input ??= "";
        args = [];
        error = default;
        if (input.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0)
        {
            error = new("launcher.argsInvalidCharacter");
            return false;
        }

        var tokens = new List<string>();
        var token = new StringBuilder();
        var quoted = false;
        var started = false;
        for (var i = 0; i < input.Length;)
        {
            if (!quoted && input[i] is ' ' or '\t')
            {
                if (started) tokens.Add(token.ToString());
                token.Clear();
                started = false;
                i++;
                continue;
            }

            started = true;
            var start = i;
            while (i < input.Length && input[i] == '\\') i++;
            var slashes = i - start;
            if (i < input.Length && input[i] == '"')
            {
                token.Append('\\', slashes / 2);
                if (slashes % 2 == 0) quoted = !quoted;
                else token.Append('"');
                i++;
            }
            else if (slashes > 0)
            {
                token.Append('\\', slashes);
            }
            else
            {
                token.Append(input[i++]);
            }
        }

        if (quoted)
        {
            error = new("launcher.argsUnmatchedQuote");
            return false;
        }
        if (started) tokens.Add(token.ToString());
        args = tokens;
        return true;
    }

    public static bool TryParseEnv(string? input, StringComparer comparer,
        out IReadOnlyList<KeyValuePair<string, string>> overrides, out LaunchProfileError error)
    {
        overrides = [];
        error = default;
        var values = new Dictionary<string, string>(comparer);
        var lines = (input ?? "").Split('\n');
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index];
            if (index < lines.Length - 1 && line.EndsWith('\r')) line = line[..^1];
            if (line.Contains('\0'))
            {
                error = new("launcher.envInvalidLine", index + 1);
                return false;
            }
            if (string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith('#')) continue;
            var equals = line.IndexOf('=');
            var key = equals >= 0 ? line[..equals].Trim() : "";
            if (key.Length == 0 || !(char.IsAsciiLetter(key[0]) || key[0] == '_')
                || key.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '_')))
            {
                error = new("launcher.envInvalidLine", index + 1);
                return false;
            }
            values.Remove(key);
            values[key] = line[(equals + 1)..];
        }

        overrides = values.ToArray();
        return true;
    }

    public static string FormatWindowsCommandLineTail(IReadOnlyList<string> args)
    {
        var tail = new StringBuilder();
        foreach (var arg in args)
        {
            if (tail.Length > 0) tail.Append(' ');
            tail.Append('"');
            var slashes = 0;
            foreach (var c in arg)
            {
                if (c == '\\')
                {
                    slashes++;
                    continue;
                }
                tail.Append('\\', c == '"' ? 2 * slashes + 1 : slashes);
                tail.Append(c);
                slashes = 0;
            }
            tail.Append('\\', 2 * slashes);
            tail.Append('"');
        }
        return tail.ToString();
    }

    public static bool ValidateLocaleEmulatorPath(string? path) =>
        string.IsNullOrWhiteSpace(path)
        || (Path.IsPathFullyQualified(path)
            && string.Equals(Path.GetFileName(path), "LEProc.exe", StringComparison.OrdinalIgnoreCase)
            && File.Exists(path));

    public static bool IsMacAppBundle(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var trimmed = Path.TrimEndingDirectorySeparator(path.Trim());
        return trimmed.EndsWith(".app", StringComparison.OrdinalIgnoreCase)
            && Directory.Exists(trimmed)
            && File.Exists(Path.Combine(trimmed, "Contents", "Info.plist"));
    }

    public static bool ValidateExternalAppPath(string? path, Func<string, bool>? isExecutable = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return true;
        var trimmed = path.Trim();
        if (trimmed.IndexOfAny(['\0', '\r', '\n']) >= 0
            || !Path.IsPathFullyQualified(trimmed)) return false;
        if (OperatingSystem.IsMacOS() && IsMacAppBundle(trimmed))
            return true;
        if (!File.Exists(trimmed)) return false;
        if (OperatingSystem.IsWindows()
            && Path.GetExtension(trimmed).ToLowerInvariant() is not (".exe" or ".com"))
            return false;
        if (isExecutable is not null) return isExecutable(trimmed);
        if (OperatingSystem.IsLinux()) return HasLinuxExecuteAccess(trimmed);
        if (OperatingSystem.IsMacOS()) return HasMacExecuteAccess(trimmed);
        return true;
    }

    public static bool HasLinuxExecuteAccess(string path)
    {
        const int currentDirectory = -100; // AT_FDCWD
        const int execute = 1; // X_OK
        const int effectiveIds = 0x200; // AT_EACCESS
        return OperatingSystem.IsLinux() && File.Exists(path)
            && CheckAccess(currentDirectory, path, execute, effectiveIds) == 0;
    }

    public static bool HasMacExecuteAccess(string path)
    {
        const int currentDirectory = -2; // AT_FDCWD on Darwin
        const int execute = 1; // X_OK
        const int effectiveIds = 0x10; // AT_EACCESS on Darwin
        return OperatingSystem.IsMacOS() && File.Exists(path)
            && CheckAccessMac(currentDirectory, path, execute, effectiveIds) == 0;
    }

    [DllImport("libc", EntryPoint = "faccessat")]
    private static extern int CheckAccess(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int mode, int flags);

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "faccessat")]
    private static extern int CheckAccessMac(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int mode, int flags);

    public static void ApplyEnvironment(ProcessStartInfo process, GameLaunchOptions options)
    {
        if (options.JapanLocale)
        {
            process.Environment["LANG"] = "ja_JP.UTF-8";
            process.Environment["LC_ALL"] = "ja_JP.UTF-8";
            process.Environment["LANGUAGE"] = "ja_JP:ja";
        }
        foreach (var (key, value) in options.EnvOverrides)
            process.Environment[key] = value;
    }
}
