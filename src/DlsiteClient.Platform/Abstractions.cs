namespace DlsiteClient.Platform;

[Flags]
public enum GamepadButtons { None = 0, Up = 1 << 0, Down = 1 << 1, Left = 1 << 2, Right = 1 << 3, A = 1 << 4, B = 1 << 5, LeftShoulder = 1 << 6, RightShoulder = 1 << 7 }

public readonly record struct GamepadSnapshot(bool Connected, GamepadButtons Buttons, float LeftStickX, float LeftStickY);

public enum GamepadAction { Up, Down, Left, Right, Confirm, Cancel, PrevTab, NextTab }

public interface IGamepadSource : IDisposable
{
    bool TryPoll(out GamepadSnapshot snapshot);
}

public interface ICredentialStore
{
    Task SaveAsync(string key, string value, CancellationToken ct = default);
    Task<string?> GetAsync(string key, CancellationToken ct = default);
    Task DeleteAsync(string key, CancellationToken ct = default);
}

public interface IPathConfig
{
    string AppDataRoot { get; }
    string DefaultLibraryDirectory { get; }
    string DefaultCacheDirectory { get; }
    string DefaultLogDirectory { get; }
}

public sealed record NestPathImport(string LibraryDirectory, string CacheDirectory);

public interface INestSettingsImporter
{
    bool TryReadPaths(out NestPathImport? paths);
}

public interface IProtocolHandler
{
    void Register(string scheme, string exePath);
    bool TryParsePlayWorkno(string[] args, out string? workno);
}

public enum CompatibilityToolKind { Proton, Wine }

public sealed record CompatibilityTool(string Name, string Path, CompatibilityToolKind Kind);

public enum DiscreteGpuStatus
{
    NotApplicable,
    ReadyNvidia,
    ReadyMesaPrime,
    DriverMissing
}

public enum GpuVendor { Unknown, Nvidia, Amd, Intel }

public sealed record DiscreteGpuInfo(
    DiscreteGpuStatus Status,
    GpuVendor Vendor,
    string? PciSlot,
    string? VendorHex,
    string? DeviceHex,
    string? DriverName,
    string? DistroId,
    string? DistroName,
    string? InstallCommand,
    bool IsImmutableOs = false)
{
    public static DiscreteGpuInfo None { get; } = new(
        DiscreteGpuStatus.NotApplicable, GpuVendor.Unknown, null, null, null, null, null, null, null, false);
}

public sealed record GameLaunchOptions
{
    public string? WorkProtonPath { get; init; }
    public string? GlobalProtonPath { get; init; }
    public IReadOnlyList<string> Args { get; init; } = [];
    public IReadOnlyList<KeyValuePair<string, string>> EnvOverrides { get; init; } = [];
    public bool JapanLocale { get; init; }
    public bool UseLocaleEmulator { get; init; }
    public string? LocaleEmulatorPath { get; init; }
    public bool UseDiscreteGpu { get; init; } = true;
}

public interface IProcessLocale
{
    System.Diagnostics.Process? StartWithLocale(string exePath, string workingDirectory, GameLaunchOptions options);
    IReadOnlyList<CompatibilityTool> DiscoverCompatibilityTools();
    DiscreteGpuInfo DetectDiscreteGpu() => DiscreteGpuInfo.None;
}

public interface IStartupRegistration
{
    bool IsEnabled { get; }
    void SetEnabled(bool enabled);
}

public sealed record ShellOpenResult(bool ConfirmedExited, Task<int> ExitCodeTask)
{
    public static ShellOpenResult Confirmed { get; } = new(true, Task.FromResult(0));
}

public interface IShell
{
    void OpenFolder(string path);
    void OpenUrl(string url);
    ShellOpenResult OpenPath(string path);
    void OpenWithApp(string appPath, string targetPath);
}

/// <summary>Shared custom URL scheme.</summary>
public static class AppProtocol
{
    public const string Scheme = "dlsite-client";
    public const string SteamLaunchFlag = "--steam-launch";

    public static (bool IsSteamLaunch, string? Workno) ParseLaunchArguments(
        IProtocolHandler protocol, string[] args)
    {
        var index = Array.IndexOf(args, SteamLaunchFlag);
        var isSteamLaunch = index >= 0;
        var playArgs = isSteamLaunch
            ? index + 1 < args.Length ? new[] { args[index + 1] } : []
            : args;
        return (isSteamLaunch, protocol.TryParsePlayWorkno(playArgs, out var workno) ? workno : null);
    }
}

public interface ISteamEnvironment
{
    bool IsSteamRunning();
    IReadOnlyList<string> DiscoverUserdataRoots();
    string? ResolveClientExecutablePath();
}
