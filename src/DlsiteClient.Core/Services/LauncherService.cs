using DlsiteClient.Core.Storage;
using DlsiteClient.Platform;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace DlsiteClient.Core.Services;

public sealed class LauncherService
{
    private readonly LibraryDatabase _db;
    private readonly IProcessLocale _process;
    private readonly ILogger<LauncherService> _logger;
    private readonly IGameProcesses _games;
    private readonly SettingsService? _settings;
    private readonly object _launchGate = new();
    private readonly HashSet<Task> _ownedObservers = [];
    private readonly ConcurrentDictionary<string, GameLaunchState> _states = new();
    private readonly ConcurrentDictionary<string, LaunchProfileError> _errors = new();
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, string> _trackingErrors = new();
    public event Action? Changed;
    public event Action? PlaytimeUpdated;
    public string? GetTrackingError(string workno) => _trackingErrors.GetValueOrDefault(workno);
    public TimeSpan StartTimeout { get; init; } = TimeSpan.FromMinutes(3);
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(500);
    public string WorkLockDirectory { get; init; }
    public string LaunchLockDirectory { get; init; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify), "dlsite-client", "launch-locks");
    public GameLaunchState GetLaunchState(string workno) => _states.GetValueOrDefault(workno);
    public async Task<GameLaunchState> WaitForGameExitAsync(string workno, CancellationToken ct = default)
    {
        var completed = new TaskCompletionSource<GameLaunchState>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged()
        {
            var state = GetLaunchState(workno);
            if (state is GameLaunchState.Idle or GameLaunchState.Failed)
                completed.TrySetResult(state);
        }

        Changed += OnChanged;
        try
        {
            OnChanged();
            return await completed.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            Changed -= OnChanged;
        }
    }

    public Task WaitForActiveOwnedSessionsAsync(CancellationToken ct = default)
    {
        lock (_launchGate)
            return Task.WhenAll(_ownedObservers).WaitAsync(ct);
    }

    public string GetLaunchError(string workno) => _errors.GetValueOrDefault(workno).Key ?? "launcher.startFailed";
    public int GetLaunchErrorLine(string workno) => _errors.GetValueOrDefault(workno).Line;
    public IReadOnlyList<CompatibilityTool> DiscoverCompatibilityTools() => _process.DiscoverCompatibilityTools();
    public DiscreteGpuInfo DetectDiscreteGpu() => _process.DetectDiscreteGpu();
    public bool TryBeginPreparation(string workno)
    {
        lock (_launchGate)
        {
            if (GetLaunchState(workno) is GameLaunchState.Preparing or GameLaunchState.Starting or GameLaunchState.Running) return false;
            _errors.TryRemove(workno, out _);
            _states[workno] = GameLaunchState.Preparing;
            Changed?.Invoke();
            return true;
        }
    }

    public void CancelPreparation(string workno)
    {
        if (_states.TryUpdate(workno, GameLaunchState.Idle, GameLaunchState.Preparing)) Changed?.Invoke();
    }

    private static readonly HashSet<string> IgnoredExeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "vc_redist.x64.exe", "vc_redist.x86.exe", "vc_redist.arm64.exe",
        "vcredist_x64.exe", "vcredist_x86.exe",
        "UnityCrashHandler64.exe", "UnityCrashHandler32.exe",
        "crashpad_handler.exe", "uninstall.exe", "unins000.exe"
    };

    public LauncherService(LibraryDatabase db, IProcessLocale process, ILogger<LauncherService> logger, IGameProcesses? games = null, SettingsService? settings = null, TimeProvider? timeProvider = null, IPathConfig? paths = null)
    {
        _db = db;
        _process = process;
        _logger = logger;
        _games = games ?? new GameProcesses();
        _settings = settings;
        _timeProvider = timeProvider ?? TimeProvider.System;
        WorkLockDirectory = WorkDestinationLease.DirectoryFor(paths);
    }

    public IReadOnlyList<string> FindExecutables(string installPath)
    {
        if (!Directory.Exists(installPath)) return [];
        if (OperatingSystem.IsMacOS())
            return FindMacExecutables(installPath);
        return Directory.EnumerateFiles(installPath, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            })
            .Where(IsLaunchable)
            .Where(p => !IgnoredExeNames.Contains(Path.GetFileName(p)))
            .OrderBy(p => p.Length)
            .ToList();
    }

    internal static IReadOnlyList<string> FindMacExecutables(string installPath, Func<string, bool>? isNativeExecutable = null)
    {
        var results = new List<string>();
        var pending = new Stack<string>();
        pending.Push(installPath);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            IEnumerable<string> subdirs;
            IEnumerable<string> files;
            try
            {
                subdirs = Directory.EnumerateDirectories(dir);
                files = Directory.EnumerateFiles(dir);
            }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }

            foreach (var sub in subdirs)
            {
                try
                {
                    if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue;
                }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }

                if (string.Equals(Path.GetFileName(sub), ".dlsite-client", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (LaunchProfileParser.IsMacAppBundle(sub))
                {
                    results.Add(sub);
                    // Do not descend into internal helpers/frameworks inside an .app bundle.
                    continue;
                }
                pending.Push(sub);
            }

            foreach (var file in files)
            {
                try
                {
                    if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
                }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }

                var name = Path.GetFileName(file);
                if (IgnoredExeNames.Contains(name)) continue;
                if (file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    || (isNativeExecutable?.Invoke(file) ?? IsMacNativeExecutable(file)))
                {
                    results.Add(file);
                }
            }
        }
        return results.OrderBy(p => p.Length).ThenBy(p => p, StringComparer.Ordinal).ToList();
    }

    private static bool IsMacNativeExecutable(string path)
    {
        if (!OperatingSystem.IsMacOS()) return false;
        try
        {
            var mode = File.GetUnixFileMode(path);
            if ((mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) == 0)
                return false;
            using var stream = File.OpenRead(path);
            Span<byte> header = stackalloc byte[4];
            var count = stream.Read(header);
            if (count >= 2 && header[0] == '#' && header[1] == '!') return true;
            if (count < 4) return false;
            // Mach-O 32/64-bit (little/big endian) and universal fat binary magics.
            var magic = (uint)((header[0] << 24) | (header[1] << 16) | (header[2] << 8) | header[3]);
            return magic is 0xFEEDFACEu or 0xFEEDFACFu or 0xCEFAEDFEu or 0xCFFAEDFEu or 0xCAFEBABEu or 0xBEBAFECAu;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static bool IsLaunchable(string path)
    {
        if (path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return true;
        if (!OperatingSystem.IsLinux()) return false;
        try
        {
            var mode = File.GetUnixFileMode(path);
            if ((mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) == 0)
                return false;
            using var stream = File.OpenRead(path);
            Span<byte> header = stackalloc byte[4];
            var count = stream.Read(header);
            return (count >= 2 && header[0] == '#' && header[1] == '!') ||
                (count == 4 && header[0] == 0x7f && header[1] == 'E' && header[2] == 'L' && header[3] == 'F');
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public LaunchDecision PrepareLaunch(string workno)
    {
        var work = _db.GetWork(workno) ?? throw new LaunchConfigurationException("launcher.workNotFound");
        if (string.IsNullOrEmpty(work.InstallPath) || !Directory.Exists(work.InstallPath))
            throw new LaunchConfigurationException("launcher.installMissing");

        if (!string.IsNullOrEmpty(work.SelectedExe)
            && (File.Exists(work.SelectedExe) || (OperatingSystem.IsMacOS() && LaunchProfileParser.IsMacAppBundle(work.SelectedExe))))
            return LaunchDecision.Ready(work.SelectedExe, work.InstallPath, work.UseJapanLocale);

        var exes = FindExecutables(work.InstallPath);
        if (exes.Count == 0)
            throw new LaunchConfigurationException("launcher.noExecutable");

        if (exes.Count == 1)
            return LaunchDecision.Ready(exes[0], work.InstallPath, work.UseJapanLocale);

        return LaunchDecision.NeedsChoice(exes, work.InstallPath, work.UseJapanLocale);
    }

    public void ConfirmAndLaunch(string workno, string exePath, bool always, bool useJapanLocale)
    {
        try { ConfirmAndLaunchCore(workno, exePath, always, useJapanLocale); }
        catch (Exception ex)
        {
            _errors[workno] = ex is LaunchConfigurationException config
                ? new(config.ErrorKey, config.Line) : new("launcher.startFailed");
            _states[workno] = GameLaunchState.Failed;
            Changed?.Invoke();
            throw;
        }
    }

    private void ConfirmAndLaunchCore(string workno, string exePath, bool always, bool useJapanLocale)
    {
        lock (_launchGate)
        {
            if (GetLaunchState(workno) is GameLaunchState.Starting or GameLaunchState.Running) return;
            exePath = Path.GetFullPath(exePath);
            var work = _db.GetWork(workno) ?? throw new LaunchConfigurationException("launcher.workNotFound");
            var destination = work.InstallPath;
            if (string.IsNullOrWhiteSpace(destination))
                throw new LaunchConfigurationException("launcher.installMissing");
            FileStream destinationLease;
            try { destinationLease = WorkDestinationLease.Acquire(WorkLockDirectory, destination); }
            catch (BackupOperationException) { throw new LaunchConfigurationException("backup.workBusy"); }

            FileStream? lease = null;
            Process? nativeChild = null;
            try
            {
                var alreadyRunning = _games.IsRunning(exePath);
                var anotherLaunch = false;
                if (!alreadyRunning)
                {
                    Directory.CreateDirectory(LaunchLockDirectory);
                    var key = OperatingSystem.IsWindows() ? exePath.ToUpperInvariant() : exePath;
                    var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
                    try { lease = new FileStream(Path.Combine(LaunchLockDirectory, hash + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
                    catch (IOException) { anotherLaunch = true; }
                }
                _errors.TryRemove(workno, out _);
                _trackingErrors.TryRemove(workno, out _);
                _states[workno] = alreadyRunning ? GameLaunchState.Running : GameLaunchState.Starting;
                Changed?.Invoke();
                if (!alreadyRunning && !anotherLaunch)
                    nativeChild = StartGame(workno, exePath, always, useJapanLocale);
                var startupStamp = _timeProvider.GetTimestamp();
                DateTimeOffset? nativeStartedUtc = nativeChild is null ? null : _timeProvider.GetUtcNow();
                var nativeAlreadyExited = nativeChild is not null && nativeChild.HasExited;
                var observer = Task.Run(() => ObserveLaunchAsync(
                    workno, exePath, lease, destinationLease, nativeChild, startupStamp, nativeStartedUtc, nativeAlreadyExited));
                if (lease is not null)
                {
                    _ownedObservers.Add(observer);
                    _ = observer.ContinueWith(completed =>
                    {
                        lock (_launchGate)
                            _ownedObservers.Remove(completed);
                    }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }
            }
            catch
            {
                nativeChild?.Dispose();
                lease?.Dispose();
                destinationLease.Dispose();
                throw;
            }
        }
    }

    private Process? StartGame(string workno, string exePath, bool always, bool useJapanLocale)
    {
        var work = _db.GetWork(workno) ?? throw new LaunchConfigurationException("launcher.workNotFound");
        if (!LaunchProfileParser.TryParseArgs(work.LaunchArgs, out var args, out var argsError))
            throw new LaunchConfigurationException(argsError.Key);
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        if (!LaunchProfileParser.TryParseEnv(work.LaunchEnv, comparer, out var env, out var envError))
            throw new LaunchConfigurationException(envError.Key, envError.Line);

        var settings = _settings?.Current;
        var options = new GameLaunchOptions
        {
            WorkProtonPath = work.ProtonPath,
            GlobalProtonPath = settings?.ProtonPath,
            Args = args,
            EnvOverrides = env,
            JapanLocale = useJapanLocale,
            UseLocaleEmulator = work.UseLocaleEmulator,
            LocaleEmulatorPath = settings?.LocaleEmulatorPath,
            UseDiscreteGpu = settings?.UseDiscreteGpu ?? true
        };
        var wd = Path.GetDirectoryName(exePath) ?? work.InstallPath!;
        var gpu = _process.DetectDiscreteGpu();
        if (gpu.Status == DiscreteGpuStatus.DriverMissing)
        {
            _logger.LogWarning(
                "Discrete GPU ({Vendor}, driver={Driver}) lacks working driver support on {Distro}; launching on default GPU. Suggested install: {Command}",
                gpu.Vendor, gpu.DriverName ?? "none", gpu.DistroName ?? gpu.DistroId ?? "Linux", gpu.InstallCommand ?? "distro packages");
        }
        _logger.LogInformation(
            "Launching {Exe} for {Workno} (useDiscreteGpu={UseDiscreteGpu}, gpuStatus={GpuStatus}, gpuVendor={GpuVendor})",
            exePath, workno, options.UseDiscreteGpu, gpu.Status, gpu.Vendor);
        if (always)
            _db.SetSelectedExe(workno, exePath, useJapanLocale);
        var wrapped = (OperatingSystem.IsWindows()
                ? options.UseLocaleEmulator
                : exePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) ||
            exePath.EndsWith(".bat", StringComparison.OrdinalIgnoreCase) ||
            exePath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase);
        var process = _process.StartWithLocale(exePath, wd, options);
        if (!wrapped) return process;
        process?.Dispose();
        return null;
    }

    private async Task ObserveLaunchAsync(string workno, string exePath, FileStream? lease, FileStream destinationLease,
        Process? nativeChild, long startupStamp, DateTimeOffset? nativeStartedUtc, bool nativeAlreadyExited)
    {
        var ownsAccounting = lease is not null;
        bool IsRunning() => _games.IsRunning(exePath) || (nativeChild is not null && !nativeChild.HasExited);
        var finalState = GameLaunchState.Failed;
        try
        {
            while (nativeChild is null && !IsRunning())
            {
                if (_timeProvider.GetElapsedTime(startupStamp) >= StartTimeout)
                {
                    _errors[workno] = new("launcher.startTimeout");
                    return;
                }
                await Task.Delay(PollInterval, _timeProvider).ConfigureAwait(false);
            }

            var startStamp = nativeStartedUtc.HasValue ? startupStamp : _timeProvider.GetTimestamp();
            var startedUtc = nativeStartedUtc ?? _timeProvider.GetUtcNow();
            // Persistence can wait on SQLite while the game is already running.
            var startWrite = ownsAccounting
                ? Task.Run(() => PersistPlaytime(workno, () => _db.RecordPlayStart(workno, startedUtc)))
                : Task.CompletedTask;
            _states[workno] = GameLaunchState.Running;
            Changed?.Invoke();

            if (!nativeAlreadyExited)
                while (IsRunning()) await Task.Delay(PollInterval, _timeProvider).ConfigureAwait(false);

            if (ownsAccounting)
            {
                var endStamp = _timeProvider.GetTimestamp();
                var delta = nativeAlreadyExited ? 0L :
                    Math.Max(0L, (long)_timeProvider.GetElapsedTime(startStamp, endStamp).TotalSeconds);
                await startWrite.ConfigureAwait(false);
                PersistPlaytime(workno, () => _db.AddPlayDuration(workno, delta));
            }
            finalState = GameLaunchState.Idle;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Launch monitor failed for {Workno}", workno);
            _errors[workno] = new("launcher.startFailed");
        }
        finally
        {
            nativeChild?.Dispose();
            lease?.Dispose();
            destinationLease.Dispose();
            _states[workno] = finalState;
            Changed?.Invoke();
        }
    }

    private void PersistPlaytime(string workno, Action write)
    {
        try
        {
            write();
            PlaytimeUpdated?.Invoke();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not update playtime for {Workno}", workno);
            _trackingErrors[workno] = "launcher.trackingFailed";
        }
    }

    /// <summary>
    /// Protocol / CLI entry: launch if a single exe (or saved choice) is ready;
    /// otherwise return NeedsChoice so the UI can open the picker.
    /// </summary>
    public ProtocolLaunchResult TryProtocolLaunch(string workno)
    {
        try
        {
            var d = PrepareLaunch(workno);
            if (d.NeedsUserChoice)
                return ProtocolLaunchResult.NeedsChoice(d);
            ConfirmAndLaunch(workno, d.ExePath!, always: false, d.UseJapanLocale);
            return ProtocolLaunchResult.Launched;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Protocol launch failed for {Workno}", workno);
            return ex is LaunchConfigurationException config
                ? ProtocolLaunchResult.Failed(config.ErrorKey, config.Line)
                : ProtocolLaunchResult.Failed("launcher.startFailed");
        }
    }
}

public enum ProtocolLaunchKind
{
    Launched,
    NeedsChoice,
    Failed
}

public readonly struct ProtocolLaunchResult
{
    public ProtocolLaunchKind Kind { get; init; }
    public string? ErrorKey { get; init; }
    public int ErrorLine { get; init; }
    public LaunchDecision? Decision { get; init; }

    public static ProtocolLaunchResult Launched => new() { Kind = ProtocolLaunchKind.Launched };
    public static ProtocolLaunchResult NeedsChoice(LaunchDecision decision) =>
        new() { Kind = ProtocolLaunchKind.NeedsChoice, Decision = decision };
    public static ProtocolLaunchResult Failed(string key, int line = 0) =>
        new() { Kind = ProtocolLaunchKind.Failed, ErrorKey = key, ErrorLine = line };
}

public sealed class LaunchDecision
{
    public bool NeedsUserChoice { get; init; }
    public string? ExePath { get; init; }
    public IReadOnlyList<string> Candidates { get; init; } = [];
    public string InstallPath { get; init; } = "";
    public bool UseJapanLocale { get; init; }

    public static LaunchDecision Ready(string exe, string install, bool jp) => new()
    {
        NeedsUserChoice = false,
        ExePath = exe,
        InstallPath = install,
        UseJapanLocale = jp
    };

    public static LaunchDecision NeedsChoice(IReadOnlyList<string> exes, string install, bool jp) => new()
    {
        NeedsUserChoice = true,
        Candidates = exes,
        InstallPath = install,
        UseJapanLocale = jp
    };
}
