using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using DlsiteClient.Platform;

namespace DlsiteClient.Platform.Linux;

[SupportedOSPlatform("linux")]
public sealed class LinuxPathConfig : IPathConfig
{
    public string AppDataRoot { get; } =
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify),
            "dlsite-client");

    public string DefaultLibraryDirectory => Path.Combine(AppDataRoot, "Library");
    public string DefaultCacheDirectory => Path.Combine(AppDataRoot, "Cache");
    public string DefaultLogDirectory => Path.Combine(AppDataRoot, "logs");
}

/// <summary>FreeDesktop Secret Service. Never stores session values in app files.</summary>
[SupportedOSPlatform("linux")]
public sealed class LinuxCredentialStore : ICredentialStore
{
    public const string UnavailableErrorCode = "secret-service-unavailable";
    private readonly string _tool;
    private readonly bool _bundled;

    public LinuxCredentialStore(IPathConfig paths)
    {
        var bundled = Environment.GetEnvironmentVariable("DLSITE_SECRET_TOOL");
        _bundled = !string.IsNullOrWhiteSpace(bundled) && File.Exists(bundled);
        _tool = _bundled ? bundled! : "secret-tool";
    }

    public async Task SaveAsync(string key, string value, CancellationToken ct = default)
    {
        var result = await RunAsync(["store", "--label", $"DlsiteClient/{key}", "app", "dlsite-client", "key", key], value, ct);
        if (!result.Ok) throw new InvalidOperationException(UnavailableErrorCode);
    }

    public async Task<string?> GetAsync(string key, CancellationToken ct = default)
    {
        var result = await RunAsync(["lookup", "app", "dlsite-client", "key", key], null, ct);
        return result.Ok && result.Output.Length > 0 ? result.Output.TrimEnd('\n', '\r') : null;
    }

    public async Task DeleteAsync(string key, CancellationToken ct = default)
    {
        var result = await RunAsync(["clear", "app", "dlsite-client", "key", key], null, ct);
        // Exit 1 without an error means that no matching item exists.
        if (!result.Ok && result.Error.Length > 0) throw new InvalidOperationException(UnavailableErrorCode);
    }

    private async Task<(bool Ok, string Output, string Error)> RunAsync(string[] args, string? value, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var psi = new ProcessStartInfo(_tool)
        {
            UseShellExecute = false, RedirectStandardOutput = true,
            RedirectStandardError = true, RedirectStandardInput = value is not null,
            CreateNoWindow = true
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        if (!_bundled) LinuxHostEnvironment.Restore(psi);
        Process? process;
        try { process = Process.Start(psi); }
        catch (System.ComponentModel.Win32Exception) { return (false, "", UnavailableErrorCode); }
        if (process is null) return (false, "", UnavailableErrorCode);
        using (process)
        {
            var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var error = process.StandardError.ReadToEndAsync(deadline.Token);
            try
            {
                if (value is not null)
                {
                    await process.StandardInput.WriteAsync(value.AsMemory(), deadline.Token);
                    process.StandardInput.Close();
                }
                await process.WaitForExitAsync(deadline.Token);
                return (process.ExitCode == 0, await output, await error);
            }
            catch (IOException)
            {
                // A failed helper can close stdin before the session value is written.
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return (false, "", UnavailableErrorCode);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                if (ct.IsCancellationRequested) throw;
                if (value is null) return (false, "", UnavailableErrorCode);
                throw new InvalidOperationException(UnavailableErrorCode);
            }
        }
    }
}

[SupportedOSPlatform("linux")]
public sealed class LinuxProtocolHandler : IProtocolHandler
{
    public void Register(string scheme, string exePath)
    {
        exePath = LinuxDesktopEntry.ResolveExecutable(exePath);
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return;
        var apps = Path.Combine(LinuxDesktopEntry.DataHome, "applications");
        Directory.CreateDirectory(apps);
        var desktop = Path.Combine(apps, "dlsite-client.desktop");
        var content =
            $"""
            [Desktop Entry]
            Type=Application
            Name=DLsite Client
            Exec={LinuxDesktopEntry.QuoteExecutable(exePath)} %u
            StartupNotify=false
            MimeType=x-scheme-handler/{scheme};
            NoDisplay=true
            """;
        File.WriteAllText(desktop, content);
        Directory.CreateDirectory(LinuxDesktopEntry.ConfigHome);
        try
        {
            LinuxHostEnvironment.Start(new ProcessStartInfo
            {
                FileName = "xdg-mime",
                Arguments = $"default dlsite-client.desktop x-scheme-handler/{scheme}",
                UseShellExecute = false,
                CreateNoWindow = true
            })?.WaitForExit(3000);
            LinuxHostEnvironment.Start(new ProcessStartInfo
            {
                FileName = "update-desktop-database",
                Arguments = $"\"{apps}\"",
                UseShellExecute = false,
                CreateNoWindow = true
            })?.WaitForExit(3000);
        }
        catch
        {
            /* optional helpers */
        }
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

/// <summary>Native process, or Proton/Wine for Windows EXEs, with optional discrete GPU offload.</summary>
public sealed class LinuxProcessLocale : IProcessLocale
{
    public Process? StartWithLocale(string exePath, string workingDirectory, GameLaunchOptions options) =>
        Process.Start(BuildStartInfo(exePath, workingDirectory, options));

    public DiscreteGpuInfo DetectDiscreteGpu() => LinuxGpuOffload.Detect();

    public ProcessStartInfo BuildStartInfo(string exePath, string workingDirectory, GameLaunchOptions options,
        IEnumerable<string>? steamRootsOverride = null, string? pathEnvOverride = null, string? dataHomeOverride = null,
        Func<string, bool>? isExecutable = null, IEnumerable<string>? extraCompatDirsOverride = null,
        DiscreteGpuInfo? gpuOverride = null)
    {
        var psi = new ProcessStartInfo(exePath) { WorkingDirectory = workingDirectory, UseShellExecute = false };
        LinuxHostEnvironment.Restore(psi);
        if (options.UseDiscreteGpu)
            LinuxGpuOffload.ApplyOffloadEnvironment(psi, gpuOverride ?? LinuxGpuOffload.Detect());
        if (exePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            var extraCompatDirs = extraCompatDirsOverride
                ?? (steamRootsOverride is null ? SystemCompatToolDirs() : []);
            ConfigureWindowsRunner(psi, exePath, options, steamRootsOverride ?? SteamRoots(),
                extraCompatDirs, pathEnvOverride ?? HostPath(), dataHomeOverride ?? LinuxDesktopEntry.DataHome,
                isExecutable ?? IsExecutableFile);
        }
        foreach (var arg in options.Args) psi.ArgumentList.Add(arg);
        LaunchProfileParser.ApplyEnvironment(psi, options);
        return psi;
    }

    private static void ConfigureWindowsRunner(ProcessStartInfo psi, string exePath, GameLaunchOptions options,
        IEnumerable<string> steamRoots, IEnumerable<string> extraCompatDirs, string path, string dataHome,
        Func<string, bool> isExecutable)
    {
        var roots = steamRoots.ToArray();
        var libraries = SteamLibraries(roots);
        var explicitPath = !string.IsNullOrWhiteSpace(options.WorkProtonPath)
            ? options.WorkProtonPath : options.GlobalProtonPath;
        string? proton = null;
        string? wine = null;
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            if (Directory.Exists(explicitPath)) explicitPath = Path.Combine(explicitPath, "proton");
            if (!isExecutable(explicitPath))
                throw new LaunchConfigurationException("launcher.runnerInvalid");
            explicitPath = Path.GetFullPath(explicitPath);
            if (Path.GetFileName(explicitPath) is "wine" or "wine64")
                wine = explicitPath;
            else
                proton = explicitPath;
        }
        else
        {
            proton = ProtonCandidates(libraries, extraCompatDirs, isExecutable).FirstOrDefault();
        }

        var installKey = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes(Path.GetFullPath(psi.WorkingDirectory))));
        var prefix = Path.Combine(dataHome, "dlsite-client", "compatdata", installKey);
        Directory.CreateDirectory(prefix);
        var umu = wine is null ? FindOnPath("umu-run", path, isExecutable) : null;
        if (umu is not null)
        {
            psi.FileName = umu;
            Directory.CreateDirectory(Path.Combine(prefix, "pfx"));
            // umu maps WINEPREFIX to STEAM_COMPAT_DATA_PATH; Proton adds /pfx.
            psi.Environment["WINEPREFIX"] = prefix;
            psi.Environment["GAMEID"] = "umu-default";
            if (proton is not null) psi.Environment["PROTONPATH"] = Path.GetDirectoryName(proton)!;
        }
        else if (proton is not null)
        {
            var runtime = TryResolveSteamRuntime(proton, libraries, isExecutable);
            psi.FileName = runtime ?? proton;
            psi.Environment["STEAM_COMPAT_DATA_PATH"] = prefix;
            psi.Environment["STEAM_COMPAT_INSTALL_PATH"] = psi.WorkingDirectory;
            if (runtime is not null)
            {
                psi.Environment["STEAM_COMPAT_MOUNTS"] = string.Join(':', new[]
                {
                    psi.Environment.TryGetValue("STEAM_COMPAT_MOUNTS", out var mounts) ? mounts ?? "" : "",
                    psi.WorkingDirectory, prefix, Path.GetDirectoryName(proton)!, Path.GetDirectoryName(runtime)!
                }.Where(p => p.Length > 0));
                psi.ArgumentList.Add("--verb=waitforexitandrun");
                psi.ArgumentList.Add("--");
                psi.ArgumentList.Add(proton);
            }
            var steam = roots.FirstOrDefault(Directory.Exists);
            psi.Environment["STEAM_COMPAT_CLIENT_INSTALL_PATH"] = steam ?? prefix;
            psi.ArgumentList.Add(runtime is null ? "run" : "waitforexitandrun");
        }
        else
        {
            wine ??= FindOnPath("wine64", path, isExecutable) ?? FindOnPath("wine", path, isExecutable);
            psi.FileName = wine ?? throw new LaunchConfigurationException("launcher.runnerMissing");
            psi.Environment["WINEPREFIX"] = Path.Combine(prefix, "wine");
        }

        psi.ArgumentList.Add(exePath);
    }

    public IReadOnlyList<CompatibilityTool> DiscoverCompatibilityTools() => DiscoverCompatibilityTools(null, null);

    public IReadOnlyList<CompatibilityTool> DiscoverCompatibilityTools(
        IEnumerable<string>? steamRootsOverride = null, string? pathEnvOverride = null,
        Func<string, bool>? isExecutable = null, IEnumerable<string>? extraCompatDirsOverride = null)
    {
        isExecutable ??= IsExecutableFile;
        var libraries = SteamLibraries(steamRootsOverride ?? SteamRoots());
        var extraCompatDirs = extraCompatDirsOverride
            ?? (steamRootsOverride is null ? SystemCompatToolDirs() : []);
        var tools = new Dictionary<string, CompatibilityTool>(StringComparer.Ordinal);
        foreach (var proton in ProtonCandidates(libraries, extraCompatDirs, isExecutable))
            AddTool(Path.GetFileName(Path.GetDirectoryName(proton))!, proton, CompatibilityToolKind.Proton);
        var path = pathEnvOverride ?? HostPath();
        foreach (var name in new[] { "wine64", "wine" })
            foreach (var wine in PathCandidates(name, path, isExecutable))
                AddTool(name, wine, CompatibilityToolKind.Wine);

        return tools.Values
            .OrderBy(tool => tool.Kind == CompatibilityToolKind.Proton ? 0 : 1)
            .ThenBy(tool => tool.Name, StringComparer.Ordinal)
            .ThenBy(tool => tool.Path, StringComparer.Ordinal)
            .ToArray();

        void AddTool(string name, string executable, CompatibilityToolKind kind)
        {
            try
            {
                var canonical = CanonicalPath(executable);
                tools.TryAdd(canonical, new(name, Path.GetFullPath(executable), kind));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static string CanonicalPath(string path)
    {
        var file = new FileInfo(Path.GetFullPath(path));
        if ((file.Attributes & FileAttributes.ReparsePoint) != 0 &&
            file.ResolveLinkTarget(returnFinalTarget: true) is { } target)
            return CanonicalPath(target.FullName);
        var directories = new Stack<DirectoryInfo>();
        for (var current = file.Directory; current is not null; current = current.Parent)
            directories.Push(current);
        var canonical = directories.Pop().FullName;
        while (directories.TryPop(out var directory))
        {
            var next = new DirectoryInfo(Path.Combine(canonical, directory.Name));
            canonical = (next.Attributes & FileAttributes.ReparsePoint) != 0
                ? next.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? next.FullName
                : next.FullName;
        }
        return Path.Combine(canonical, file.Name);
    }

    private static string? ReadVdfField(string file, string key)
    {
        if (!File.Exists(file)) return null;
        foreach (var line in File.ReadLines(file))
        {
            var fields = line.Split('"');
            if (fields.Length >= 4 && fields[1] == key) return fields[3].Replace("\\\\", "\\");
        }
        return null;
    }

    private static string? TryResolveSteamRuntime(string proton, IEnumerable<string> libraries, Func<string, bool> isExecutable)
    {
        var required = ReadVdfField(Path.Combine(Path.GetDirectoryName(proton)!, "toolmanifest.vdf"), "require_tool_appid");
        if (string.IsNullOrEmpty(required)) return null; // Stand-alone Proton build.
        if (required.All(char.IsAsciiDigit))
            foreach (var library in libraries)
            {
                var directory = ReadVdfField(Path.Combine(library, "steamapps", "appmanifest_" + required + ".acf"), "installdir");
                if (string.IsNullOrWhiteSpace(directory)) continue;
                var entry = Path.Combine(library, "steamapps", "common", directory, "_v2-entry-point");
                if (isExecutable(entry)) return entry;
            }
        // ADR-037: if Steam Linux Runtime is not installed, fall back to direct host Proton execution
        // (supports system/AUR builds like /usr/share/steam/compatibilitytools.d/proton-ge-bin).
        return null;
    }

    private static IEnumerable<string> ProtonCandidates(
        IEnumerable<string> libraries, IEnumerable<string> extraCompatDirs, Func<string, bool> isExecutable)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        bool TryYield(string candidate)
        {
            if (!isExecutable(candidate)) return false;
            try { return seen.Add(CanonicalPath(candidate)); }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        // Prefer custom/GE Proton builds across Steam libraries and system compatibilitytools.d first.
        foreach (var root in libraries)
        {
            foreach (var dir in ReadDirectories(Path.Combine(root, "compatibilitytools.d"), "*"))
            {
                var proton = Path.Combine(dir, "proton");
                if (TryYield(proton)) yield return proton;
            }
        }

        foreach (var extra in extraCompatDirs)
        {
            if (string.IsNullOrWhiteSpace(extra) || !Directory.Exists(extra)) continue;
            var direct = Path.Combine(extra, "proton");
            if (TryYield(direct)) yield return direct;
            foreach (var dir in ReadDirectories(extra, "*"))
            {
                var proton = Path.Combine(dir, "proton");
                if (TryYield(proton)) yield return proton;
            }
        }

        // Then standard Steam Proton builds in steamapps/common.
        foreach (var root in libraries)
        {
            foreach (var dir in ReadDirectories(Path.Combine(root, "steamapps", "common"), "Proton*"))
            {
                var proton = Path.Combine(dir, "proton");
                if (TryYield(proton)) yield return proton;
            }
        }
    }

    private static IEnumerable<string> SystemCompatToolDirs()
    {
        var extraEnv = Environment.GetEnvironmentVariable("STEAM_EXTRA_COMPAT_TOOLS_PATHS") ?? "";
        foreach (var entry in extraEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            yield return entry;
        yield return "/usr/share/steam/compatibilitytools.d";
        yield return "/usr/local/share/steam/compatibilitytools.d";
    }

    private static IEnumerable<string> ReadDirectories(string path, string pattern)
    {
        if (!Directory.Exists(path)) return [];
        try { return Directory.GetDirectories(path, pattern).OrderDescending(); }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }

    private static IReadOnlyList<string> SteamLibraries(IEnumerable<string> roots)
    {
        var paths = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(string path)
        {
            if (Directory.Exists(path) && seen.Add(Path.GetFullPath(path))) paths.Add(path);
        }

        foreach (var root in roots.Where(Directory.Exists))
        {
            Add(root);
            var vdf = Path.Combine(root, "steamapps", "libraryfolders.vdf");
            if (!File.Exists(vdf)) continue;
            try
            {
                foreach (var line in File.ReadAllLines(vdf))
                {
                    var parts = line.Split('"');
                    if (parts.Length < 4 || parts[1] != "path") continue;
                    var path = parts[3].Replace("\\\\", "\\");
                    if (Path.IsPathFullyQualified(path)) Add(path);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return paths;
    }

    private static IEnumerable<string> SteamRoots()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return new[]
        {
            Environment.GetEnvironmentVariable("STEAM_COMPAT_CLIENT_INSTALL_PATH") ?? "",
            Path.Combine(home, ".steam", "steam"),
            Path.Combine(home, ".steam", "root"),
            Path.Combine(home, ".local", "share", "Steam"),
            Path.Combine(home, ".var", "app", "com.valvesoftware.Steam", "data", "Steam"),
            Path.Combine(home, ".var", "app", "com.valvesoftware.Steam", ".local", "share", "Steam")
        }.Where(r => !string.IsNullOrWhiteSpace(r));
    }

    private static string HostPath() => Environment.GetEnvironmentVariable(
        Environment.GetEnvironmentVariable("DLSITE_BUNDLED_RUNTIME") == "1" ? "DLSITE_HOST_PATH" : "PATH") ?? "";

    private static bool IsExecutableFile(string path) => LaunchProfileParser.HasLinuxExecuteAccess(path);

    private static string? FindOnPath(string name, string path, Func<string, bool> isExecutable) =>
        PathCandidates(name, path, isExecutable).FirstOrDefault();

    private static IEnumerable<string> PathCandidates(string name, string path, Func<string, bool> isExecutable)
    {
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var full = Path.Combine(dir, name);
            if (isExecutable(full)) yield return Path.GetFullPath(full);
        }
    }

}

[SupportedOSPlatform("linux")]
public sealed class LinuxStartupRegistration : IStartupRegistration
{
    private static string DesktopPath =>
        Path.Combine(
            LinuxDesktopEntry.ConfigHome,
            "autostart",
            "dlsite-client.desktop");

    public bool IsEnabled => File.Exists(DesktopPath);

    public void SetEnabled(bool enabled)
    {
        var path = DesktopPath;
        if (!enabled)
        {
            if (File.Exists(path)) File.Delete(path);
            return;
        }

        var exe = LinuxDesktopEntry.ResolveExecutable(Environment.ProcessPath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path,
            $"""
            [Desktop Entry]
            Type=Application
            Name=DLsite Client
            Exec={LinuxDesktopEntry.QuoteExecutable(exe)}
            X-GNOME-Autostart-enabled=true
            """);
    }
}

[SupportedOSPlatform("linux")]
public sealed class LinuxShell(Func<string, ProcessStartInfo> openHelper, int openExitWaitMs = 5000) : IShell
{
    public LinuxShell() : this(BuildOpenPathStartInfo) { }

    public static ProcessStartInfo BuildOpenPathStartInfo(string target)
    {
        var info = new ProcessStartInfo { FileName = "xdg-open", UseShellExecute = false, CreateNoWindow = true };
        info.ArgumentList.Add(target);
        LinuxHostEnvironment.Restore(info);
        return info;
    }

    public static ProcessStartInfo BuildOpenWithAppStartInfo(string appPath, string targetPath)
    {
        var info = new ProcessStartInfo { FileName = appPath, UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(appPath)) ?? "" };
        info.ArgumentList.Add(targetPath);
        LinuxHostEnvironment.Restore(info);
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
        Start(BuildOpenWithAppStartInfo(appPath, RequireTarget(targetPath)));
    }

    private static string RequireTarget(string path) =>
        File.Exists(path) || Directory.Exists(path) ? path : throw new FileNotFoundException("Open target not found", path);

    private static void Start(ProcessStartInfo info)
    {
        using var process = StartProcess(info);
    }

    private static Process StartProcess(ProcessStartInfo info) =>
        Process.Start(info) ?? throw new InvalidOperationException("External process could not be started");

    public void OpenFolder(string path)
    {
        Directory.CreateDirectory(path);
        XdgOpen(path);
    }

    public void OpenUrl(string url) => XdgOpen(url);

    private static void XdgOpen(string target)
    {
        try
        {
            LinuxHostEnvironment.Start(BuildOpenPathStartInfo(target));
        }
        catch
        {
            /* ignore */
        }
    }
}
