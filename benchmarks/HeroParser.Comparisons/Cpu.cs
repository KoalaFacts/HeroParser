using System.Diagnostics;

namespace HeroParser.Comparisons;

/// <summary>The processor's name, because hosted runners differ from run to run.</summary>
internal static class Cpu
{
    public static string Name()
    {
        try
        {
            string? name = OperatingSystem.IsWindows() ? Ask("powershell", "-NoProfile", "-Command", "(Get-CimInstance Win32_Processor | Select-Object -First 1).Name")
                : OperatingSystem.IsMacOS() ? Ask("sysctl", "-n", "machdep.cpu.brand_string")
                : Ask("sh", "-c", "lscpu | sed -n 's/^Model name: *//p' | head -1");
            return string.IsNullOrWhiteSpace(name) ? "Unknown CPU" : name;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return "Unknown CPU";
        }
    }

    private static string? Ask(string program, params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true });
        return process?.StandardOutput.ReadToEnd().Trim();
    }
}
