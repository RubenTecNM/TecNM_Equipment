using System.Globalization;
using System.Text.RegularExpressions;

namespace TecnmCli.Backups;

internal sealed record PointInfo(string Id, DateTimeOffset Created, string Tipo, bool Pinned);

/// <summary>Failed: carpetas que no se pudieron borrar (quedan para la próxima corrida).</summary>
internal sealed record GcReport(int PointsRemoved, int BlobsRemoved, long BytesFreed, string? SkippedReason, int Failed = 0);

/// <summary>Retención abuelo-padre-hijo con protecciones y limpieza por marcar y barrer. Lo único que borra respaldos.</summary>
internal static partial class Retention
{
    private const string Rebuilt = "reconstruido";
    private static readonly TimeSpan PrevioProtection = TimeSpan.FromDays(30);
    private static readonly TimeSpan Quarantine = TimeSpan.FromDays(30);
    private static readonly TimeSpan DefaultLockWait = TimeSpan.FromMinutes(10);

    [GeneratedRegex(@"^\d{8}-\d{6}$")]
    private static partial Regex PointIdFormat();

    [GeneratedRegex(@"^[0-9a-f]{64}$")]
    private static partial Regex ShaFormat();

    public static IReadOnlySet<string> Keep(IReadOnlyList<PointInfo> points, RetentionPolicy p, DateTimeOffset now,
        string? lastFullyVerified, string? lastTestRestored, string? beingRestored)
    {
        var keep = new HashSet<string>(StringComparer.Ordinal);
        foreach (var x in points)
        {
            if (x.Pinned || x.Id == lastFullyVerified || x.Id == lastTestRestored || x.Id == beingRestored
                || ((x.Tipo == Rebuilt || x.Tipo.StartsWith("previo-a-", StringComparison.Ordinal)) && now - x.Created <= PrevioProtection)
                || now - x.Created <= TimeSpan.FromHours(p.HorasTodo))
                keep.Add(x.Id);
        }

        // El más reciente de cada uno de los últimos N días / semanas ISO / meses que tienen puntos.
        void LastOfBuckets<TKey>(Func<DateTime, TKey> bucket, int n)
        {
            // Un reconstruido trae datos viejos con fecha de hoy: no puede ser "el último del día".
            foreach (var g in points.Where(x => x.Tipo != Rebuilt).GroupBy(x => bucket(x.Created.ToLocalTime().DateTime))
                         .Select(g => g.MaxBy(x => x.Created)!)
                         .OrderByDescending(x => x.Created).Take(n))
                keep.Add(g.Id);
        }
        LastOfBuckets(d => d.Date, p.Diarios);
        LastOfBuckets(d => (ISOWeek.GetYear(d), ISOWeek.GetWeekOfYear(d)), p.Semanales);
        LastOfBuckets(d => (d.Year, d.Month), p.Mensuales);
        return keep;
    }


    /// <summary>Nombre en cuarentena: la fecha va en el nombre porque copiar o mover un archivo cambia su fecha.</summary>
    public static string QuarantineName(DateTimeOffset now, string originalName) =>
        now.ToLocalTime().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + originalName;

    private sealed record Folder(DirectoryInfo Dir, Manifest Manifest, bool Pinned);

    public static GcReport Collect(BackupDestination d, RetentionPolicy p, DateTimeOffset now, TimeSpan grace,
        string? lastFullyVerified, string? lastTestRestored, TimeSpan? lockWait = null, IReadOnlySet<string>? alsoPinned = null)
    {
        using var _ = d.Lock(lockWait ?? DefaultLockWait);
        // También el de lo continuo: un ciclo podría estar nombrando un documento que aquí parece suelto. Siempre en este orden.
        using var continuous = d.Lock(lockWait ?? DefaultLockWait, BackupDestination.ContinuousLock);
        if (BackupDestination.TryOpen(d.Root, d.RepoId) is null)
            throw new CliException(ExitCodes.Usage, "BACKUP_DEST_NO_MARKER",
                $"La carpeta {d.Root} ya no tiene el marcador de este repositorio de respaldos; no se borró nada.");
        var cutoff = now.UtcDateTime - grace;
        var failed = 0;

        // Marcar. Todo se decide por el nombre de la carpeta; cualquier duda la vuelve "dañada": no se borra y no se barre.
        var points = new List<Folder>();
        var damaged = new List<string>();
        var puntos = new DirectoryInfo(Path.Combine(d.Root, "puntos"));
        // Exists también responde false ante errores: sin puntos/ visible no se sabe qué está nombrado.
        if (!puntos.Exists) damaged.Add("");
        else
        {
            foreach (var dir in puntos.EnumerateDirectories())
            {
                var id = dir.Name;
                try
                {
                    if (!IsPlainDir(dir)) { damaged.Add(id); continue; }
                    AtomicFiles.Fault?.Invoke("gc:read-manifest:" + id);
                    // EnumerateFiles lanza ante errores de E/S o permisos; File.Exists respondería "no existe".
                    var files = dir.EnumerateFiles().ToList();
                    if (!files.Any(f => NameIs(f, "manifiesto.json")))
                    {
                        if (!IsLeftover(dir, files, cutoff)) { damaged.Add(id); continue; }
                        try { dir.Delete(recursive: true); }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { failed++; damaged.Add(id); }
                        continue;
                    }
                    var m = PointIdFormat().IsMatch(id) ? d.ReadManifest(id) : null;
                    if (m is null || m.Punto != id) { damaged.Add(id); continue; }
                    points.Add(new Folder(dir, m, files.Any(f => NameIs(f, "FIJADO")) || alsoPinned?.Contains(id) == true));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { damaged.Add(id); }
            }
        }

        var infos = points.Select(x => new PointInfo(x.Manifest.Punto, x.Manifest.Creado, x.Manifest.Tipo, x.Pinned)).ToList();
        // Restaurar toma el candado: no hay un punto "en restauración" mientras corre la limpieza.
        var keep = Keep(infos, p, now, lastFullyVerified, lastTestRestored, beingRestored: null);

        var removed = 0;
        var referenced = new List<Manifest>();
        foreach (var x in points)
        {
            if (keep.Contains(x.Manifest.Punto)) { referenced.Add(x.Manifest); continue; }
            try
            {
                // Primero el manifiesto: si lo demás falla, queda una carpeta sin manifiesto que se limpia como resto.
                File.Delete(Path.Combine(x.Dir.FullName, "manifiesto.json"));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                failed++;
                referenced.Add(x.Manifest); // sigue publicado: sus blobs siguen nombrados
                continue;
            }
            removed++;
            try
            {
                AtomicFiles.Fault?.Invoke("gc:delete-point:" + x.Manifest.Punto);
                x.Dir.Delete(recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { failed++; }
        }
        AtomicFiles.Fault?.Invoke("gc:after-manifests");

        CleanTmp(d.TmpDir, cutoff);
        CleanQuarantine(Path.Combine(d.Root, "cuarentena"), now);

        if (damaged.Count > 0)
            return new GcReport(removed, 0, 0,
                $"No se limpió el almacén: no se pudo confirmar el contenido de puntos/{string.Join(", puntos/", damaged)}.", failed);

        if (new ChainStore(d).ReferencedDocuments() is not { } inChains)
            return new GcReport(removed, 0, 0, "No se limpió el almacén: no se pudo leer completa una cadena de continuo/.", failed);

        // Barrer: solo blobs con formato del CLI, que ningún manifiesto restante nombra y más viejos que la gracia.
        var named = referenced.SelectMany(m => m.Documentos).Select(x => x.Sha256).Concat(inChains).ToHashSet(StringComparer.Ordinal);
        int blobs = 0;
        long bytes = 0;
        var store = new DirectoryInfo(Path.Combine(d.Root, "almacen"));
        if (store.Exists)
        {
            foreach (var sub in store.EnumerateDirectories().Where(IsPlainDir))
            foreach (var f in sub.EnumerateFiles())
            {
                if (!ShaFormat().IsMatch(f.Name) || !f.Name.StartsWith(sub.Name, StringComparison.Ordinal)
                    || named.Contains(f.Name) || f.LastWriteTimeUtc >= cutoff) continue;
                var len = f.Length;
                f.Delete();
                blobs++;
                bytes += len;
                AtomicFiles.Fault?.Invoke("gc:sweep");
            }
        }
        return new GcReport(removed, blobs, bytes, null, failed);
    }

    // Como File.Exists en Windows: un "Manifiesto.json" o "fijado" sigue contando para el resto del CLI.
    private static bool NameIs(FileInfo f, string name) => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase);

    private static bool IsPlainDir(FileSystemInfo i) => (i.Attributes & FileAttributes.ReparsePoint) == 0;

    /// <summary>Resto de un punto cortado: nombre de punto, sin subcarpetas, y su archivo más nuevo pasó la gracia.</summary>
    private static bool IsLeftover(DirectoryInfo dir, List<FileInfo> files, DateTime cutoff) =>
        PointIdFormat().IsMatch(dir.Name) && !dir.EnumerateDirectories().Any()
        // La fecha de la carpeta cambia al borrar el manifiesto; cuentan los archivos (o la carpeta si está vacía).
        && (files.Count == 0 ? dir.LastWriteTimeUtc : files.Max(f => f.LastWriteTimeUtc)) < cutoff;

    private static void CleanTmp(string path, DateTime cutoff)
    {
        var dir = new DirectoryInfo(path);
        if (!dir.Exists) return;
        foreach (var e in dir.EnumerateFileSystemInfos().Where(e => e.LastWriteTimeUtc < cutoff)) Delete(e);
    }

    /// <summary>La edad sale del prefijo del nombre (<see cref="QuarantineName"/>); sin prefijo válido no se borra.</summary>
    private static void CleanQuarantine(string path, DateTimeOffset now)
    {
        var dir = new DirectoryInfo(path);
        if (!dir.Exists) return;
        var cutoff = now.ToLocalTime().DateTime - Quarantine;
        foreach (var e in dir.EnumerateFileSystemInfos())
        {
            if (e.Name.Length > 16 && e.Name[15] == '-'
                && DateTime.TryParseExact(e.Name[..15], "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)
                && t < cutoff)
                Delete(e);
        }
    }

    private static void Delete(FileSystemInfo e)
    {
        if (e is DirectoryInfo sub && IsPlainDir(sub)) sub.Delete(recursive: true);
        else if (e is FileInfo) e.Delete();
    }
}
