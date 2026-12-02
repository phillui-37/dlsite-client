using DlsiteClient.Platform;
using Microsoft.Win32;

namespace DlsiteClient.Platform.Windows;

public sealed class WindowsSteamEnvironment : ISteamEnvironment
{
    public bool IsSteamRunning() => SteamPaths.IsSteamRunning();

    public IReadOnlyList<string> DiscoverUserdataRoots()
    {
        if (!OperatingSystem.IsWindows())
            return [];

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string?[] installations = [
            Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string,
            Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Valve\Steam", "InstallPath", null) as string,
            Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath", null) as string,
            string.IsNullOrEmpty(programFiles) ? null : Path.Combine(programFiles, "Steam")
        ];
        return SteamPaths.ExistingRoots(
            installations.Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(path => Path.Combine(path!, "userdata")),
            StringComparer.OrdinalIgnoreCase);
    }

    public string? ResolveClientExecutablePath() => SteamPaths.PersistentExecutable(Environment.ProcessPath);
}
