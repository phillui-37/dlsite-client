using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using DlsiteClient.Platform;

namespace DlsiteClient.Platform.MacOS;

public sealed class MacPathConfig : IPathConfig
{
    private readonly string _home;

    public MacPathConfig(string? homeOverride = null)
    {
        _home = string.IsNullOrWhiteSpace(homeOverride)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : homeOverride;
        AppDataRoot = Path.Combine(_home, "Library", "Application Support", "DlsiteClient");
    }

    public string AppDataRoot { get; }
    public string DefaultLibraryDirectory => Path.Combine(AppDataRoot, "Library");
    public string DefaultCacheDirectory => Path.Combine(_home, "Library", "Caches", "DlsiteClient");
    public string DefaultLogDirectory => Path.Combine(_home, "Library", "Logs", "DlsiteClient");
}

/// <summary>macOS Keychain via /usr/bin/security. Delivers secrets via stdin (-i -X), never argv.</summary>
public sealed class MacCredentialStore(string? keychainPath = null, string securityTool = "/usr/bin/security") : ICredentialStore
{
    public const string ServiceName = "dlsite-client";
    public const string UnavailableErrorCode = "keychain-unavailable";
    private const int ErrSecItemNotFound = 44;
    private static readonly SearchValues<char> InvalidKeyChars = SearchValues.Create("\r\n\0\"\\");
    private static readonly SearchValues<char> InvalidKeychainChars = SearchValues.Create("\r\n\0\"");

    public static void ValidateKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key) || key.AsSpan().IndexOfAny(InvalidKeyChars) >= 0)
            throw new ArgumentException("Invalid Keychain account key.", nameof(key));
    }

    public static string BuildSaveInteractiveCommand(string key, string value, string? keychain = null)
    {
        ValidateKey(key);
        var hex = Convert.ToHexString(Encoding.UTF8.GetBytes(value));
        var sb = new StringBuilder();
        sb.Append("add-generic-password -U -s \"");
        sb.Append(ServiceName);
        sb.Append("\" -a \"");
        sb.Append(key);
        sb.Append("\" -X \"");
        sb.Append(hex);
        sb.Append('"');
        if (!string.IsNullOrWhiteSpace(keychain))
        {
            if (keychain.AsSpan().IndexOfAny(InvalidKeychainChars) >= 0)
                throw new ArgumentException("Invalid Keychain path.", nameof(keychain));
            sb.Append(" \"");
            sb.Append(keychain.Replace("\\", "\\\\"));
            sb.Append('"');
        }
        return sb.ToString();
    }

    public async Task SaveAsync(string key, string value, CancellationToken ct = default)
    {
        var command = BuildSaveInteractiveCommand(key, value, keychainPath);
        var result = await RunAsync(["-i"], command + "\n", ct).ConfigureAwait(false);
        // `security -i` can exit 0 on EOF even after printing a command error to stderr.
        if (result.ExitCode != 0 || !string.IsNullOrWhiteSpace(result.Error))
            throw new InvalidOperationException(UnavailableErrorCode);
    }

    public async Task<string?> GetAsync(string key, CancellationToken ct = default)
    {
        ValidateKey(key);
        var args = new List<string> { "find-generic-password", "-s", ServiceName, "-a", key, "-w" };
        if (!string.IsNullOrWhiteSpace(keychainPath)) args.Add(keychainPath);
        var result = await RunAsync(args, null, ct).ConfigureAwait(false);
        if (result.ExitCode != 0) return null;
        var text = result.Output.TrimEnd('\r', '\n');
        return text.Length > 0 ? text : null;
    }

    public async Task DeleteAsync(string key, CancellationToken ct = default)
    {
        ValidateKey(key);
        var args = new List<string> { "delete-generic-password", "-s", ServiceName, "-a", key };
        if (!string.IsNullOrWhiteSpace(keychainPath)) args.Add(keychainPath);
        var result = await RunAsync(args, null, ct).ConfigureAwait(false);
        if (result.ExitCode != 0 && result.ExitCode != ErrSecItemNotFound)
            throw new InvalidOperationException(UnavailableErrorCode);
    }

    private async Task<(int ExitCode, string Output, string Error)> RunAsync(
        IReadOnlyList<string> args, string? stdinPayload, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var psi = new ProcessStartInfo(securityTool)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdinPayload is not null,
            CreateNoWindow = true
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        Process? process;
        try { process = Process.Start(psi); }
        catch (System.ComponentModel.Win32Exception) { return (-1, "", UnavailableErrorCode); }
        if (process is null) return (-1, "", UnavailableErrorCode);
        using (process)
        {
            var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var error = process.StandardError.ReadToEndAsync(deadline.Token);
            try
            {
                if (stdinPayload is not null)
                {
                    await process.StandardInput.WriteAsync(stdinPayload.AsMemory(), deadline.Token).ConfigureAwait(false);
                    process.StandardInput.Close();
                }
                await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
                return (process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
            }
            catch (IOException)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return (-1, "", UnavailableErrorCode);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                if (ct.IsCancellationRequested) throw;
                if (stdinPayload is null) return (-1, "", UnavailableErrorCode);
                throw new InvalidOperationException(UnavailableErrorCode);
            }
        }
    }
}

public sealed class MacProtocolHandler : IProtocolHandler
{
    public void Register(string scheme, string exePath)
    {
        // macOS registers dlsite-client:// declaratively via DLsite Client.app/Contents/Info.plist (CFBundleURLTypes).
    }

    public bool TryParsePlayWorkno(string[] args, out string? workno)
    {
        workno = null;
        foreach (var a in args)
        {
            if (!a.StartsWith($"{AppProtocol.Scheme}://", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!Uri.TryCreate(a, UriKind.Absolute, out var uri)) continue;
            if (!string.Equals(uri.Host, "play", StringComparison.OrdinalIgnoreCase))
                continue;
            workno = uri.AbsolutePath.Trim('/');
            return !string.IsNullOrWhiteSpace(workno);
        }
        return false;
    }
}

public sealed class MacStartupRegistration(
    string? plistPathOverride = null,
    Func<string?>? exePathProvider = null) : IStartupRegistration
{
    public const string LaunchAgentLabel = "com.phillui.dlsite-client";

    private string PlistPath =>
        !string.IsNullOrWhiteSpace(plistPathOverride)
            ? plistPathOverride
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Library", "LaunchAgents", $"{LaunchAgentLabel}.plist");

    public bool IsEnabled => File.Exists(PlistPath);

    public void SetEnabled(bool enabled)
    {
        var path = PlistPath;
        if (!enabled)
        {
            if (File.Exists(path)) File.Delete(path);
            return;
        }

        var exe = exePathProvider is not null
            ? exePathProvider()
            : SteamPaths.PersistentExecutable(Environment.ProcessPath);
        if (string.IsNullOrWhiteSpace(exe))
            throw new InvalidOperationException("Cannot register login startup without a persistent executable path.");

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var doc = new XDocument(
            new XDeclaration("1.0", "UTF-8", null),
            new XDocumentType("plist", "-//Apple//DTD PLIST 1.0//EN", "http://www.apple.com/DTDs/PropertyList-1.0.dtd", null),
            new XElement("plist",
                new XAttribute("version", "1.0"),
                new XElement("dict",
                    new XElement("key", "Label"),
                    new XElement("string", LaunchAgentLabel),
                    new XElement("key", "ProgramArguments"),
                    new XElement("array", new XElement("string", Path.GetFullPath(exe))),
                    new XElement("key", "RunAtLoad"),
                    new XElement("true"))));
        File.WriteAllText(path, doc.ToString() + "\n", new UTF8Encoding(false));
    }
}

public sealed class MacShell(Func<string, ProcessStartInfo> openHelper, int openExitWaitMs = 5000) : IShell
{
    public MacShell() : this(BuildOpenPathStartInfo) { }

    public static ProcessStartInfo BuildOpenPathStartInfo(string target)
    {
        var info = new ProcessStartInfo
        {
            FileName = "/usr/bin/open",
            UseShellExecute = false,
            CreateNoWindow = true
        };
        info.ArgumentList.Add(target);
        return info;
    }

    public static ProcessStartInfo BuildOpenWithAppStartInfo(string appPath, string targetPath)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(appPath.Trim());
        if (LaunchProfileParser.IsMacAppBundle(trimmed))
        {
            var openInfo = new ProcessStartInfo
            {
                FileName = "/usr/bin/open",
                UseShellExecute = false,
                CreateNoWindow = true
            };
            openInfo.ArgumentList.Add("-a");
            openInfo.ArgumentList.Add(trimmed);
            openInfo.ArgumentList.Add(targetPath);
            return openInfo;
        }
        var info = new ProcessStartInfo
        {
            FileName = appPath,
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(appPath)) ?? ""
        };
        info.ArgumentList.Add(targetPath);
        return info;
    }

    public ShellOpenResult OpenPath(string path)
    {
        var process = StartProcess(openHelper(RequireTarget(path)));
        int code;
        try
        {
            if (!process.WaitForExit(openExitWaitMs))
                return new ShellOpenResult(false, WaitForExitAsync(process));
            code = process.ExitCode;
        }
        catch
        {
            process.Dispose();
            throw;
        }
        process.Dispose();
        if (code != 0)
            throw new InvalidOperationException($"Open helper exited with code {code}");
        return ShellOpenResult.Confirmed;
    }

    private static async Task<int> WaitForExitAsync(Process process)
    {
        using (process)
        {
            await process.WaitForExitAsync().ConfigureAwait(false);
            return process.ExitCode;
        }
    }

    public void OpenWithApp(string appPath, string targetPath)
    {
        if (!LaunchProfileParser.ValidateExternalAppPath(appPath))
            throw new FileNotFoundException("External application not found", appPath);
        using var process = StartProcess(BuildOpenWithAppStartInfo(appPath, RequireTarget(targetPath)));
    }

    private static string RequireTarget(string path) =>
        File.Exists(path) || Directory.Exists(path) ? path : throw new FileNotFoundException("Open target not found", path);

    private static Process StartProcess(ProcessStartInfo info) =>
        Process.Start(info) ?? throw new InvalidOperationException("External process could not be started");

    public void OpenFolder(string path)
    {
        Directory.CreateDirectory(path);
        RunOpenBestEffort(path);
    }

    public void OpenUrl(string url) => RunOpenBestEffort(url);

    private static void RunOpenBestEffort(string target)
    {
        try
        {
            using var _ = Process.Start(BuildOpenPathStartInfo(target));
        }
        catch
        {
            /* ignore */
        }
    }
}

/// <summary>Native macOS .app/binary launcher, or Wine/CrossOver/Whisky for Windows EXEs.</summary>
public sealed class MacProcessLocale(string? appDataRootOverride = null) : IProcessLocale
{
    public Process? StartWithLocale(string exePath, string workingDirectory, GameLaunchOptions options) =>
        Process.Start(BuildStartInfo(exePath, workingDirectory, options));

    public ProcessStartInfo BuildStartInfo(
        string exePath,
        string workingDirectory,
        GameLaunchOptions options,
        string? appDataRoot = null,
        string? pathEnvOverride = null,
        IEnumerable<string>? extraWineCandidates = null,
        Func<string, bool>? isExecutable = null)
    {
        var trimmedExe = Path.TrimEndingDirectorySeparator(exePath);
        if (LaunchProfileParser.IsMacAppBundle(trimmedExe))
        {
            var appPsi = new ProcessStartInfo("/usr/bin/open")
            {
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            appPsi.ArgumentList.Add("-W");
            appPsi.ArgumentList.Add("-a");
            appPsi.ArgumentList.Add(Path.GetFullPath(trimmedExe));
            if (options.Args.Count > 0)
            {
                appPsi.ArgumentList.Add("--args");
                foreach (var arg in options.Args) appPsi.ArgumentList.Add(arg);
            }
            LaunchProfileParser.ApplyEnvironment(appPsi, options);
            return appPsi;
        }

        var psi = new ProcessStartInfo(exePath) { WorkingDirectory = workingDirectory, UseShellExecute = false };
        if (exePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            ConfigureWindowsRunner(
                psi,
                exePath,
                options,
                appDataRoot ?? appDataRootOverride ?? new MacPathConfig().AppDataRoot,
                pathEnvOverride ?? Environment.GetEnvironmentVariable("PATH") ?? "",
                extraWineCandidates ?? DefaultWineCandidates(),
                isExecutable ?? LaunchProfileParser.HasMacExecuteAccess);
        }
        foreach (var arg in options.Args) psi.ArgumentList.Add(arg);
        LaunchProfileParser.ApplyEnvironment(psi, options);
        return psi;
    }

    private void ConfigureWindowsRunner(
        ProcessStartInfo psi,
        string exePath,
        GameLaunchOptions options,
        string appDataRoot,
        string pathEnv,
        IEnumerable<string> extraCandidates,
        Func<string, bool> isExecutable)
    {
        var explicitPath = !string.IsNullOrWhiteSpace(options.WorkProtonPath)
            ? options.WorkProtonPath
            : options.GlobalProtonPath;
        string? wine;
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            var resolved = ResolveExplicitRunner(explicitPath.Trim(), isExecutable);
            wine = resolved ?? throw new LaunchConfigurationException("launcher.runnerInvalid");
        }
        else
        {
            wine = DiscoverCompatibilityTools(pathEnv, extraCandidates, isExecutable)
                .Select(t => t.Path)
                .FirstOrDefault()
                ?? throw new LaunchConfigurationException("launcher.runnerMissing");
        }

        var installKey = Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(Path.GetFullPath(psi.WorkingDirectory))));
        var prefix = Path.Combine(appDataRoot, "compatdata", installKey, "wine");
        Directory.CreateDirectory(prefix);
        psi.FileName = wine;
        psi.Environment["WINEPREFIX"] = prefix;
        psi.ArgumentList.Add(exePath);
    }

    private static string? ResolveExplicitRunner(string rawPath, Func<string, bool> isExecutable)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(rawPath);
        if (Directory.Exists(trimmed))
        {
            foreach (var rel in new[]
            {
                Path.Combine("Contents", "SharedSupport", "CrossOver", "bin", "wine"),
                Path.Combine("Contents", "Resources", "Libraries", "Wine", "bin", "wine64"),
                Path.Combine("Contents", "Resources", "Libraries", "Wine", "bin", "wine"),
                "wine64",
                "wine"
            })
            {
                var candidate = Path.Combine(trimmed, rel);
                if (isExecutable(candidate)) return Path.GetFullPath(candidate);
            }
            return null;
        }
        return isExecutable(trimmed) ? Path.GetFullPath(trimmed) : null;
    }

    public IReadOnlyList<CompatibilityTool> DiscoverCompatibilityTools() =>
        DiscoverCompatibilityTools(null, null, null);

    public IReadOnlyList<CompatibilityTool> DiscoverCompatibilityTools(
        string? pathEnvOverride,
        IEnumerable<string>? extraCandidates,
        Func<string, bool>? isExecutable)
    {
        isExecutable ??= LaunchProfileParser.HasMacExecuteAccess;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var tools = new List<CompatibilityTool>();

        void TryAdd(string name, string candidate)
        {
            if (!isExecutable(candidate)) return;
            var full = Path.GetFullPath(candidate);
            if (seen.Add(full))
                tools.Add(new CompatibilityTool(name, full, CompatibilityToolKind.Wine));
        }

        foreach (var candidate in extraCandidates ?? DefaultWineCandidates())
        {
            var label = candidate.Contains("CrossOver.app", StringComparison.OrdinalIgnoreCase)
                ? "CrossOver Wine"
                : candidate.Contains("Whisky", StringComparison.OrdinalIgnoreCase)
                    ? "Whisky Wine"
                    : Path.GetFileName(candidate);
            TryAdd(label, candidate);
        }

        var path = pathEnvOverride ?? Environment.GetEnvironmentVariable("PATH") ?? "";
        var dirs = path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).ToList();
        if (pathEnvOverride is null)
        {
            foreach (var fallback in new[] { "/opt/homebrew/bin", "/usr/local/bin" })
                if (!dirs.Contains(fallback, StringComparer.Ordinal))
                    dirs.Add(fallback);
        }
        foreach (var name in new[] { "wine64", "wine" })
            foreach (var dir in dirs)
                TryAdd(name, Path.Combine(dir, name));

        return tools;
    }

    private static IEnumerable<string> DefaultWineCandidates()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return
        [
            "/Applications/CrossOver.app/Contents/SharedSupport/CrossOver/bin/wine",
            "/Applications/Whisky.app/Contents/Resources/Libraries/Wine/bin/wine64",
            Path.Combine(home, "Library", "Application Support", "com.isaacmarovitz.Whisky", "Libraries", "Wine", "bin", "wine64")
        ];
    }
}

public sealed class MacSteamEnvironment : ISteamEnvironment
{
    public bool IsSteamRunning() => SteamPaths.IsSteamRunning();

    public IReadOnlyList<string> DiscoverUserdataRoots()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(home))
            return [];
        return SteamPaths.ExistingRoots([
            Path.Combine(home, "Library", "Application Support", "Steam", "userdata")
        ], StringComparer.Ordinal);
    }

    public string? ResolveClientExecutablePath() =>
        SteamPaths.PersistentExecutable(Environment.ProcessPath);
}

public sealed class MacGamepadSource : IGamepadSource
{
    public bool TryPoll(out GamepadSnapshot snapshot)
    {
        snapshot = default;
        return false;
    }

    public void Dispose() { }
}
