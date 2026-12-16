using System.Runtime.InteropServices;
using System.Text;

namespace TecnmCli.Backups;

/// <summary>Un motivo para no usar un destino. Access: puede ser falta de permiso o de credenciales (ofrecer cmdkey en UNC).</summary>
internal readonly record struct DestinationProblem(string Text, bool Access)
{
    public override string ToString() => Text;
}

/// <summary>
/// Validación de un destino antes de guardarlo en el plan y ayudas del panel para encontrarlo. No deja nada: la prueba
/// de escritura es una subcarpeta temporal que se borra en seguida.
/// </summary>
internal static class DestinationCheck
{
    /// <summary>
    /// Lo que impide usar la carpeta: que no exista ni se pueda crear, que no se pueda escribir o que no tenga espacio
    /// para 7 veces el promedio semanal (sin historial no se exige espacio). Vacío = se puede guardar.
    /// </summary>
    public static IReadOnlyList<DestinationProblem> Problems(string path, long? weeklyBytes, Func<string, long>? freeBytes = null)
    {
        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return [new($"«{path}» no es una ruta válida.", false)]; }

        // La carpeta o, si todavía no existe, la primera que exista hacia arriba (ahí se crearía).
        var existing = full;
        try
        {
            while (existing is not null && !Directory.Exists(existing))
            {
                if (File.Exists(existing)) return [new($"{existing} es un archivo: {full} no se puede crear.", false)];
                existing = Path.GetDirectoryName(existing);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return [new($"No se puede leer {full}: {e.Message}", true)]; }
        // Un recurso de red sin credenciales también se ve como "no existe".
        if (existing is null) return [new($"{full} no existe y no se puede crear (¿disco o recurso de red desconectado, o pide usuario?).", true)];

        // Subcarpeta, no archivo: en la raíz de C:\ un usuario normal puede crear carpetas pero no archivos.
        var probe = Path.Combine(existing, $".tecnm-prueba-{Guid.NewGuid():N}");
        try { Directory.CreateDirectory(probe); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return [new($"No se puede escribir en {existing}: {e.Message}", true)]; }
        try { Directory.Delete(probe); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Ui.Warn($"No se pudo borrar la carpeta de prueba {probe}: bórrala a mano ({e.Message})."); }

        if (weeklyBytes is > 0 and var weekly)
        {
            long free;
            try { free = (freeBytes ?? BackupDestination.FreeBytesAt)(existing); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return [new($"No se pudo leer el espacio libre de {existing}: {e.Message}", true)]; }
            if (free < 7 * weekly)
                return [new($"{existing} tiene {Tui.BackupDashboard.Size(free)} libres; se necesitan al menos {Tui.BackupDashboard.Size(7 * weekly)} (7 × {Tui.BackupDashboard.Size(weekly)} por semana).", false)];
        }
        return [];
    }

    /// <summary>Misma carpeta: rutas completas sin distinguir mayúsculas ni la barra final.</summary>
    public static bool SamePath(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);

    /// <summary>Bytes escritos por semana: puntos hechos de las últimas 4 semanas (o del tiempo que haya historial). null sin puntos.</summary>
    public static long? WeeklyBytes(IReadOnlyList<HistoryEntry> history, DateTimeOffset now)
    {
        var from = now - TimeSpan.FromDays(28);
        var points = history.Where(e => e.Job == "punto" && e.Outcome == "hecho" && e.Bytes is > 0 && e.At >= from).ToList();
        if (points.Count == 0) return null;
        var since = history.Min(e => e.At) is var first && first > from ? first : from;
        var weeks = Math.Max((now - since).TotalDays / 7, 1);
        return (long)Math.Ceiling(points.Sum(e => e.Bytes!.Value) / weeks);
    }

    /// <summary>
    /// Destino que ya no responde (USB con otra letra): busca su marcador en las otras unidades, en la misma ruta, en la
    /// raíz o en tecnm-respaldos/. Solo propone; no cambia el plan.
    /// </summary>
    /// <param name="otherDestination">El otro destino del plan: tiene el mismo marcador y nunca se propone en su lugar.</param>
    public static string? FindMarker(string path, string repoId, string? otherDestination, IEnumerable<string>? roots = null)
    {
        var full = Path.GetFullPath(path);
        var rel = Path.GetRelativePath(Path.GetPathRoot(full)!, full);
        roots ??= DriveInfo.GetDrives().Where(d => d.DriveType is DriveType.Removable or DriveType.Fixed or DriveType.Network && Ready(d))
            .Select(d => d.RootDirectory.FullName);
        foreach (var root in roots)
            foreach (var candidate in new[] { Path.Combine(root, rel), root, Path.Combine(root, "tecnm-respaldos") })
                if (!SamePath(candidate, full) && (otherDestination is null || !SamePath(candidate, otherDestination))
                    && BackupDestination.ReadRepoId(candidate) == repoId)
                    return Path.GetFullPath(candidate);
        return null;
    }

    private static bool Ready(DriveInfo d)
    {
        try { return d.IsReady; }
        catch (IOException) { return false; }
    }

    /// <summary>Ruta UNC equivalente de una unidad de red mapeada (Z:\respaldos → \\srv\recurso\respaldos); null si no lo es.</summary>
    public static string? MappedUnc(string path)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var full = Path.GetFullPath(path);
        if (full.Length < 2 || full[1] != ':') return null;
        var buffer = new StringBuilder(512);
        var length = buffer.Capacity;
        return WNetGetConnection(full[..2], buffer, ref length) == 0 ? buffer + full[2..] : null;
    }

    /// <summary>Servidor de una ruta UNC (\\srv\recurso → srv), para guardar su usuario con cmdkey; null si no es UNC.</summary>
    public static string? UncServer(string path) =>
        path.StartsWith(@"\\", StringComparison.Ordinal) && path[2..].Split('\\')[0] is { Length: > 0 } server ? server : null;

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetGetConnection(string localName, StringBuilder remoteName, ref int length);
}
