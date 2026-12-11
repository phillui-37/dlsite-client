using System.Diagnostics;
using DlsiteClient.Platform;

namespace DlsiteClient.Platform.Linux;

/// <summary>
/// Pure sysfs/os-release detector for Linux hybrid/discrete GPU offload and distro-specific missing-driver guidance.
/// </summary>
public static class LinuxGpuOffload
{
    private static readonly string[] DefaultVulkanIcdDirs =
    [
        "/usr/share/vulkan/icd.d",
        "/etc/vulkan/icd.d",
        "/usr/local/share/vulkan/icd.d"
    ];

    private static readonly string[] DefaultGlvndEglDirs =
    [
        "/usr/share/glvnd/egl_vendor.d",
        "/etc/glvnd/egl_vendor.d"
    ];

    private static readonly string[] DefaultLibDirs =
    [
        "/usr/lib",
        "/usr/lib64",
        "/usr/lib/x86_64-linux-gnu"
    ];

    private sealed record PciDisplayDevice(
        string Slot,
        string ClassHex,
        GpuVendor Vendor,
        string VendorHex,
        string DeviceHex,
        bool IsBootVga,
        string? DriverName);

    public sealed record DistroInfo(string? Id, IReadOnlyList<string> IdLike, string? PrettyName);

    public static DiscreteGpuInfo Detect(
        string? pciDevicesDirOverride = null,
        IEnumerable<string>? vulkanIcdDirsOverride = null,
        IEnumerable<string>? glvndEglDirsOverride = null,
        IEnumerable<string>? libDirsOverride = null,
        string? osReleasePathOverride = null,
        Func<string, string?>? readDriverNameOverride = null)
    {
        if (pciDevicesDirOverride is null && !OperatingSystem.IsLinux())
            return DiscreteGpuInfo.None;

        var pciDir = pciDevicesDirOverride ?? "/sys/bus/pci/devices";
        if (!Directory.Exists(pciDir))
            return DiscreteGpuInfo.None;

        var vulkanDirs = (vulkanIcdDirsOverride ?? DefaultVulkanIcdDirs).ToArray();
        var glvndDirs = (glvndEglDirsOverride ?? DefaultGlvndEglDirs).ToArray();
        var libDirs = (libDirsOverride ?? DefaultLibDirs).ToArray();
        var readDriver = readDriverNameOverride ?? ReadSysfsDriverName;

        var displays = EnumerateDisplayDevices(pciDir, readDriver);
        if (displays.Count == 0)
            return DiscreteGpuInfo.None;

        var activeDisplays = displays
            .Where(d => !string.Equals(d.DriverName, "vfio-pci", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (activeDisplays.Count == 0)
            return DiscreteGpuInfo.None;

        // Hybrid / multi-GPU system: pick a non-boot display controller (prefer NVIDIA > AMD > Intel).
        PciDisplayDevice? target = null;
        if (activeDisplays.Count >= 2)
        {
            target = activeDisplays
                .Where(d => !d.IsBootVga)
                .OrderBy(d => VendorPriority(d.Vendor))
                .ThenBy(d => d.Slot, StringComparer.Ordinal)
                .FirstOrDefault();
        }
        else
        {
            // Single-GPU machine: only surface missing driver guidance when a discrete NVIDIA card lacks working driver.
            var single = activeDisplays[0];
            if (single.Vendor == GpuVendor.Nvidia && !HasWorkingNvidiaDriver(single.DriverName, vulkanDirs, glvndDirs, libDirs))
                target = single;
            else
                return DiscreteGpuInfo.None;
        }

        if (target is null)
            return DiscreteGpuInfo.None;

        var distro = ParseOsRelease(osReleasePathOverride ?? "/etc/os-release");
        var distroLabel = !string.IsNullOrWhiteSpace(distro.PrettyName) ? distro.PrettyName : distro.Id;

        switch (target.Vendor)
        {
            case GpuVendor.Nvidia:
                if (HasWorkingNvidiaDriver(target.DriverName, vulkanDirs, glvndDirs, libDirs))
                {
                    return new DiscreteGpuInfo(
                        DiscreteGpuStatus.ReadyNvidia,
                        GpuVendor.Nvidia,
                        target.Slot,
                        target.VendorHex,
                        target.DeviceHex,
                        target.DriverName,
                        distro.Id,
                        distroLabel,
                        null);
                }
                return BuildMissingDriverInfo(target, distro, distroLabel);

            case GpuVendor.Amd:
                if (HasWorkingAmdDriver(target.DriverName, vulkanDirs))
                {
                    return new DiscreteGpuInfo(
                        DiscreteGpuStatus.ReadyMesaPrime,
                        GpuVendor.Amd,
                        target.Slot,
                        target.VendorHex,
                        target.DeviceHex,
                        target.DriverName,
                        distro.Id,
                        distroLabel,
                        null);
                }
                return BuildMissingDriverInfo(target, distro, distroLabel);

            case GpuVendor.Intel:
                if (HasWorkingIntelDriver(target.DriverName, vulkanDirs))
                {
                    return new DiscreteGpuInfo(
                        DiscreteGpuStatus.ReadyMesaPrime,
                        GpuVendor.Intel,
                        target.Slot,
                        target.VendorHex,
                        target.DeviceHex,
                        target.DriverName,
                        distro.Id,
                        distroLabel,
                        null);
                }
                return BuildMissingDriverInfo(target, distro, distroLabel);

            default:
                return DiscreteGpuInfo.None;
        }
    }

    public static void ApplyOffloadEnvironment(ProcessStartInfo psi, DiscreteGpuInfo gpu)
    {
        if (gpu.Status == DiscreteGpuStatus.ReadyNvidia)
        {
            psi.Environment["__NV_PRIME_RENDER_OFFLOAD"] = "1";
            psi.Environment["__GLX_VENDOR_LIBRARY_NAME"] = "nvidia";
            psi.Environment["__VK_LAYER_NV_optimus"] = "NVIDIA_only";
            if (!string.IsNullOrEmpty(gpu.VendorHex) && !string.IsNullOrEmpty(gpu.DeviceHex))
                psi.Environment["MESA_VK_DEVICE_SELECT"] = $"{gpu.VendorHex}:{gpu.DeviceHex}!";
        }
        else if (gpu.Status == DiscreteGpuStatus.ReadyMesaPrime)
        {
            psi.Environment["DRI_PRIME"] = !string.IsNullOrEmpty(gpu.PciSlot)
                ? "pci-" + gpu.PciSlot.Replace(':', '_').Replace('.', '_')
                : "1";
            if (!string.IsNullOrEmpty(gpu.VendorHex) && !string.IsNullOrEmpty(gpu.DeviceHex))
                psi.Environment["MESA_VK_DEVICE_SELECT"] = $"{gpu.VendorHex}:{gpu.DeviceHex}!";
        }
    }

    public static DistroInfo ParseOsRelease(string path)
    {
        if (!File.Exists(path))
            return new DistroInfo(null, [], null);

        string? id = null;
        string? pretty = null;
        var idLike = new List<string>();
        try
        {
            foreach (var rawLine in File.ReadLines(path))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;
                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                var key = line[..eq].Trim();
                var value = UnquoteOsReleaseValue(line[(eq + 1)..].Trim());
                if (key == "ID")
                    id = value.ToLowerInvariant();
                else if (key == "PRETTY_NAME")
                    pretty = value;
                else if (key == "ID_LIKE")
                {
                    foreach (var token in value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        idLike.Add(token.ToLowerInvariant());
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        return new DistroInfo(id, idLike, pretty);
    }

    public static (string? Command, bool IsImmutableOs) RecommendDriverInstall(GpuVendor vendor, DistroInfo distro)
    {
        var id = distro.Id ?? "";
        var likes = distro.IdLike;
        bool Matches(string key) =>
            id.Equals(key, StringComparison.OrdinalIgnoreCase)
            || likes.Contains(key, StringComparer.OrdinalIgnoreCase);

        if (id is "steamos" or "bazzite" or "silverblue" or "kinoite" or "bluefin" or "aurora")
            return (null, true);

        if (id == "endeavouros")
        {
            return vendor switch
            {
                GpuVendor.Nvidia => ("nvidia-inst  (or: sudo pacman -S nvidia-open nvidia-utils lib32-nvidia-utils)", false),
                GpuVendor.Amd => ("sudo pacman -S mesa lib32-mesa vulkan-radeon lib32-vulkan-radeon", false),
                GpuVendor.Intel => ("sudo pacman -S mesa lib32-mesa vulkan-intel lib32-vulkan-intel", false),
                _ => (null, false)
            };
        }

        if (id == "manjaro")
        {
            return vendor switch
            {
                GpuVendor.Nvidia => ("sudo mhwd -a pci nonfree 0300", false),
                GpuVendor.Amd => ("sudo pacman -S mesa lib32-mesa vulkan-radeon lib32-vulkan-radeon", false),
                GpuVendor.Intel => ("sudo pacman -S mesa lib32-mesa vulkan-intel lib32-vulkan-intel", false),
                _ => (null, false)
            };
        }

        if (Matches("arch") || id is "cachyos" or "garuda")
        {
            return vendor switch
            {
                GpuVendor.Nvidia => ("sudo pacman -S nvidia-open nvidia-utils lib32-nvidia-utils", false),
                GpuVendor.Amd => ("sudo pacman -S mesa lib32-mesa vulkan-radeon lib32-vulkan-radeon", false),
                GpuVendor.Intel => ("sudo pacman -S mesa lib32-mesa vulkan-intel lib32-vulkan-intel", false),
                _ => (null, false)
            };
        }

        if (Matches("ubuntu") || id is "pop" or "linuxmint" or "zorin" or "elementary")
        {
            return vendor switch
            {
                GpuVendor.Nvidia => ("sudo ubuntu-drivers install", false),
                GpuVendor.Amd => ("sudo apt install mesa-vulkan-drivers libgl1-mesa-dri", false),
                GpuVendor.Intel => ("sudo apt install mesa-vulkan-drivers libgl1-mesa-dri", false),
                _ => (null, false)
            };
        }

        if (Matches("debian"))
        {
            return vendor switch
            {
                GpuVendor.Nvidia => ("sudo apt install nvidia-driver firmware-misc-nonfree", false),
                GpuVendor.Amd => ("sudo apt install firmware-amd-graphics mesa-vulkan-drivers", false),
                GpuVendor.Intel => ("sudo apt install mesa-vulkan-drivers", false),
                _ => (null, false)
            };
        }

        if (Matches("fedora") || Matches("rhel") || id is "nobara" or "rocky" or "almalinux")
        {
            return vendor switch
            {
                GpuVendor.Nvidia => ("sudo dnf install akmod-nvidia xorg-x11-drv-nvidia-cuda", false),
                GpuVendor.Amd => ("sudo dnf install mesa-vulkan-drivers mesa-dri-drivers", false),
                GpuVendor.Intel => ("sudo dnf install mesa-vulkan-drivers mesa-dri-drivers", false),
                _ => (null, false)
            };
        }

        if (id.StartsWith("opensuse", StringComparison.OrdinalIgnoreCase) || Matches("suse") || Matches("opensuse"))
        {
            return vendor switch
            {
                GpuVendor.Nvidia => ("sudo zypper install-new-recommends", false),
                GpuVendor.Amd => ("sudo zypper install Mesa-dri libvulkan_radeon", false),
                GpuVendor.Intel => ("sudo zypper install Mesa-dri libvulkan_intel", false),
                _ => (null, false)
            };
        }

        return (null, false);
    }

    private static DiscreteGpuInfo BuildMissingDriverInfo(PciDisplayDevice target, DistroInfo distro, string? distroLabel)
    {
        var (command, immutable) = RecommendDriverInstall(target.Vendor, distro);
        return new DiscreteGpuInfo(
            DiscreteGpuStatus.DriverMissing,
            target.Vendor,
            target.Slot,
            target.VendorHex,
            target.DeviceHex,
            target.DriverName,
            distro.Id,
            distroLabel,
            command,
            immutable);
    }

    private static List<PciDisplayDevice> EnumerateDisplayDevices(string pciDir, Func<string, string?> readDriver)
    {
        var list = new List<PciDisplayDevice>();
        IEnumerable<string> slots;
        try { slots = Directory.GetDirectories(pciDir).OrderBy(p => p, StringComparer.Ordinal); }
        catch (IOException) { return list; }
        catch (UnauthorizedAccessException) { return list; }

        foreach (var devDir in slots)
        {
            var cls = ReadTrimmed(Path.Combine(devDir, "class"));
            if (cls is null) continue;
            if (!cls.StartsWith("0x0300", StringComparison.OrdinalIgnoreCase)
                && !cls.StartsWith("0x0302", StringComparison.OrdinalIgnoreCase)
                && !cls.StartsWith("0x0380", StringComparison.OrdinalIgnoreCase))
                continue;

            var vendorRaw = ReadTrimmed(Path.Combine(devDir, "vendor"));
            var deviceRaw = ReadTrimmed(Path.Combine(devDir, "device"));
            if (vendorRaw is null || deviceRaw is null) continue;

            var vendorHex = NormalizeHex4(vendorRaw);
            var deviceHex = NormalizeHex4(deviceRaw);
            var vendor = vendorHex switch
            {
                "10de" => GpuVendor.Nvidia,
                "1002" => GpuVendor.Amd,
                "8086" => GpuVendor.Intel,
                _ => GpuVendor.Unknown
            };
            var bootVga = string.Equals(ReadTrimmed(Path.Combine(devDir, "boot_vga")), "1", StringComparison.Ordinal);
            var driver = readDriver(devDir);
            list.Add(new PciDisplayDevice(
                Path.GetFileName(devDir),
                cls,
                vendor,
                vendorHex,
                deviceHex,
                bootVga,
                string.IsNullOrWhiteSpace(driver) ? null : driver.Trim()));
        }
        return list;
    }

    private static bool HasWorkingNvidiaDriver(string? driverName, string[] vulkanDirs, string[] glvndDirs, string[] libDirs) =>
        string.Equals(driverName, "nvidia", StringComparison.OrdinalIgnoreCase)
        && (HasMatchingFile(vulkanDirs, "*nvidia*.json")
            || HasMatchingFile(glvndDirs, "*nvidia*.json")
            || HasMatchingFile(libDirs, "libGLX_nvidia.so*"));

    private static bool HasWorkingAmdDriver(string? driverName, string[] vulkanDirs) =>
        (string.Equals(driverName, "amdgpu", StringComparison.OrdinalIgnoreCase)
            || string.Equals(driverName, "radeon", StringComparison.OrdinalIgnoreCase))
        && (HasMatchingFile(vulkanDirs, "*radeon*.json") || HasMatchingFile(vulkanDirs, "*amd*.json"));

    private static bool HasWorkingIntelDriver(string? driverName, string[] vulkanDirs) =>
        (string.Equals(driverName, "xe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(driverName, "i915", StringComparison.OrdinalIgnoreCase))
        && HasMatchingFile(vulkanDirs, "*intel*.json");

    private static bool HasMatchingFile(string[] dirs, string pattern)
    {
        foreach (var dir in dirs)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;
            try
            {
                if (Directory.EnumerateFiles(dir, pattern).Any()) return true;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return false;
    }

    private static string? ReadSysfsDriverName(string devDir)
    {
        var driverLink = Path.Combine(devDir, "driver");
        try
        {
            var info = new DirectoryInfo(driverLink);
            if (!info.Exists) return null;
            if (!string.IsNullOrWhiteSpace(info.LinkTarget))
                return Path.GetFileName(Path.TrimEndingDirectorySeparator(info.LinkTarget));
            var resolved = info.ResolveLinkTarget(returnFinalTarget: false);
            return resolved?.Name;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static string? ReadTrimmed(string path)
    {
        if (!File.Exists(path)) return null;
        try { return File.ReadAllText(path).Trim(); }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static string NormalizeHex4(string raw)
    {
        var hex = raw.Trim();
        if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            hex = hex[2..];
        return hex.ToLowerInvariant();
    }

    private static string UnquoteOsReleaseValue(string value)
    {
        if (value.Length >= 2 && ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
            return value[1..^1];
        return value;
    }

    private static int VendorPriority(GpuVendor vendor) => vendor switch
    {
        GpuVendor.Nvidia => 0,
        GpuVendor.Amd => 1,
        GpuVendor.Intel => 2,
        _ => 3
    };
}
