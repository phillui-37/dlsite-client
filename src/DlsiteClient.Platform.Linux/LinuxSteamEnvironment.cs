using DlsiteClient.Platform;

namespace DlsiteClient.Platform.Linux;

public sealed class LinuxSteamEnvironment : ISteamEnvironment
{
    public bool IsSteamRunning() => SteamPaths.IsSteamRunning();

    public IReadOnlyList<string> DiscoverUserdataRoots()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(home))
            return [];
        return SteamPaths.ExistingRoots([
            Path.Combine(home, ".local/share/Steam/userdata"),
            Path.Combine(home, ".steam/steam/userdata"),
            Path.Combine(home, ".var/app/com.valvesoftware.Steam/data/Steam/userdata"),
            Path.Combine(home, ".var/app/com.valvesoftware.Steam/.local/share/Steam/userdata")
        ], StringComparer.Ordinal);
    }

    public string? ResolveClientExecutablePath() =>
        SteamPaths.PersistentExecutable(Environment.GetEnvironmentVariable("APPIMAGE"))
        ?? SteamPaths.PersistentExecutable(Environment.ProcessPath);
}
