using System.Diagnostics;
using Arma3Manager.Api.Domain;

namespace Arma3Manager.Api.Application;

/// <summary>Which logical cores the panel (and so the game server it starts) may run on.</summary>
public static class CpuTopology
{
    public static int[] AllowedCores()
    {
        try
        {
            if (OperatingSystem.IsLinux() || OperatingSystem.IsWindows())
            {
                var cores = CpuMask.Cores(unchecked((ulong)(long)Process.GetCurrentProcess().ProcessorAffinity));
                if (cores.Length > 0) return cores;
            }
        }
        catch (Exception exception) when (exception is PlatformNotSupportedException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        return Enumerable.Range(0, Math.Min(Environment.ProcessorCount, 64)).ToArray();
    }

    public static object Describe() => new { allowedCores = AllowedCores(), processorCount = Environment.ProcessorCount };
}

/// <summary>Checks the startup settings the game would otherwise reject or silently ignore.</summary>
public static class StartupSettingsValidator
{
    public const int MinIdleFps = 5;
    public const int MaxIdleFps = 1000;

    public static string? Validate(StartupSettings settings, IReadOnlyCollection<int>? allowedCores = null)
    {
        allowedCores ??= CpuTopology.AllowedCores();
        if (settings.IdleFpsLimit is { } idle && idle is < MinIdleFps or > MaxIdleFps)
            return $"Idle FPS limit must be between {MinIdleFps} and {MaxIdleFps}, or empty for the game default.";

        ulong affinity = 0, main = 0;
        if (settings.CpuAffinity.Length > 0 && !CpuMask.TryParse(settings.CpuAffinity, out affinity))
            return "CPU affinity must be a hex mask such as 0xff (bit N = core N), or empty to use every core.";
        if (settings.CpuMainThreadAffinity.Length > 0 && !CpuMask.TryParse(settings.CpuMainThreadAffinity, out main))
            return "Main thread affinity must be a hex mask such as 0x1 (bit N = core N), or empty.";

        foreach (var (name, mask) in new[] { ("CPU affinity", affinity), ("Main thread affinity", main) })
        {
            var missing = CpuMask.Cores(mask).Where(core => !allowedCores.Contains(core)).ToArray();
            if (missing.Length > 0)
                return $"{name} uses core {string.Join(", ", missing)}, which this server cannot run on (available: {string.Join(", ", allowedCores)}).";
        }
        if (affinity != 0 && main != 0 && (main & ~affinity) != 0)
            return "The main thread core must be one of the cores chosen for CPU affinity.";

        var extra = CommandBuilder.SplitArgs(settings.ExtraParams).ToArray();
        if (affinity != 0 && extra.Any(arg => arg.StartsWith("-cpuAffinity", StringComparison.OrdinalIgnoreCase)))
            return "Remove -cpuAffinity from Extra Startup Parameters; it is set by the CPU affinity field.";
        if (main != 0 && extra.Any(arg => arg.StartsWith("-cpuMainThreadAffinity", StringComparison.OrdinalIgnoreCase)))
            return "Remove -cpuMainThreadAffinity from Extra Startup Parameters; it is set by the main thread field.";
        return null;
    }
}
