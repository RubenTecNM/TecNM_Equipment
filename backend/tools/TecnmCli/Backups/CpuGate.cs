using System.Runtime.InteropServices;

namespace TecnmCli.Backups;

internal static class CpuGate
{
    /// <summary>Lectura puntual del uso de CPU del equipo (0-100), o null si no se pudo leer.</summary>
    public static double? SampleCpuPercent()
    {
        try
        {
            if (OperatingSystem.IsWindows()) return SampleWindows();
            if (OperatingSystem.IsLinux()) return SampleLinux();
        }
        catch { }
        return null;
    }

    public static bool WaitForQuiet(ResourcePolicy r, Func<double?> sample, Action<TimeSpan> sleep, out double? lastPct)
    {
        lastPct = null;
        if (r.Prioridad == "sin-limite") return true;

        var waited = TimeSpan.Zero;
        var step = TimeSpan.FromMinutes(10);
        var max = TimeSpan.FromMinutes(r.PosponerMaxMin);

        while (true)
        {
            var pct = sample();
            lastPct = pct;
            if (pct is null) return true;
            if (pct < r.CpuUmbralPct) return true;
            if (waited + step > max) return true; // llegó al máximo: corre de todos modos
            sleep(step);
            waited += step;
        }
    }

    // ---------- Windows: GetSystemTimes ----------
    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime { public uint Low, High; }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out FileTime idle, out FileTime kernel, out FileTime user);

    private static double? SampleWindows()
    {
        if (!GetSystemTimes(out var idle1, out var kernel1, out var user1)) return null;
        Thread.Sleep(1000);
        if (!GetSystemTimes(out var idle2, out var kernel2, out var user2)) return null;
        var idle = ToLong(idle2) - ToLong(idle1);
        var total = (ToLong(kernel2) + ToLong(user2)) - (ToLong(kernel1) + ToLong(user1));
        if (total <= 0) return null;
        return 100.0 * (total - idle) / total;
    }

    private static long ToLong(FileTime t) => ((long)t.High << 32) | t.Low;

    // ---------- Linux: /proc/stat ----------
    private static double? SampleLinux()
    {
        var a = ReadProcStat();
        if (a is null) return null;
        Thread.Sleep(1000);
        var b = ReadProcStat();
        if (b is null) return null;
        var total = b.Value.Total - a.Value.Total;
        var idle = b.Value.Idle - a.Value.Idle;
        if (total <= 0) return null;
        return 100.0 * (total - idle) / total;
    }

    private static (long Total, long Idle)? ReadProcStat()
    {
        try
        {
            var line = File.ReadLines("/proc/stat").FirstOrDefault(l => l.StartsWith("cpu ", StringComparison.Ordinal));
            if (line is null) return null;
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            // parts[0] = "cpu"; rest are jiffies
            long total = 0, idle = 0;
            for (var i = 1; i < parts.Length; i++)
            {
                if (!long.TryParse(parts[i], out var v)) return null;
                total += v;
                if (i == 4) idle += v; // idle
                if (i == 5) idle += v; // iowait
            }
            return (total, idle);
        }
        catch { return null; }
    }
}
