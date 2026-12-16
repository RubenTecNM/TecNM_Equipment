using System.Text;
using System.Text.RegularExpressions;

namespace TecnmCli.Backups;

/// <summary>Damaged: puntos o archivos de <c>from</c> que no se copiaron por estar dañados o ilegibles.</summary>
internal sealed record SyncReport(int PointsCopied, int FilesCopied, long Bytes, IReadOnlyList<string> Damaged, string? SkippedReason);

/// <summary>
/// Copia del destino principal al segundo (spec "Segundo destino", Garantías 1 y 2): solo lo que falta, verificado
/// por hash al leer el origen, y el manifiesto al final. Nunca copia un archivo dañado ni repara el principal.
/// </summary>
internal static partial class Syncer
{
    public const string Unavailable = "segundo destino no disponible";
    private static readonly TimeSpan Grace = TimeSpan.FromHours(24);

    [GeneratedRegex(@"^\d{8}-\d{6}$")]
    private static partial Regex PointIdFormat();

    [GeneratedRegex(@"^[0-9a-f]{64}$")]
    private static partial Regex ShaFormat();

    /// <summary>Falla al leer el origen (sector dañado, CRC): es daño del principal, no del segundo destino.</summary>
    internal sealed class SourceUnreadableException(Exception inner) : Exception(inner.Message, inner);

    /// <summary>Origen cuyas fallas de lectura o permiso salen como <see cref="SourceUnreadableException"/>, para no confundirlas con las de escritura.</summary>
    private sealed class SourceStream(string path) : FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            try
            {
                AtomicFiles.Fault?.Invoke("sync:read-source:" + path);
                return base.Read(buffer, offset, count);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new SourceUnreadableException(e); }
        }
    }

    /// <summary>
    /// false si lo leído del origen no tiene el hash esperado (no publica nada). Si el destino ya tiene otro contenido
    /// en <paramref name="finalPath"/>, lo mueve a cuarentena/ y publica la copia buena.
    /// </summary>
    /// <exception cref="SourceUnreadableException">No se pudo leer el origen.</exception>
    /// <exception cref="InvalidDataException">El temporal escrito en el destino no coincide al releerlo.</exception>
    /// <exception cref="IOException">No se pudo mover a cuarentena el archivo distinto del destino (el temporal se borra).</exception>
    public static bool CopyVerified(string sourcePath, string expectedSha256, BackupDestination to, string finalPath, DateTimeOffset? now = null)
    {
        var n = now ?? DateTimeOffset.Now;
        SourceStream src;
        try { src = new SourceStream(sourcePath); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new SourceUnreadableException(e); }
        AtomicFiles.Staged staged;
        using (src) staged = AtomicFiles.Stage(to.TmpDir, src);
        if (staged.Sha256 != expectedSha256)
        {
            File.Delete(staged.TmpPath);
            return false;
        }
        if (File.Exists(finalPath))
        {
            string? have;
            try
            {
                AtomicFiles.Fault?.Invoke("sync:read-dest:" + finalPath);
                using var f = new FileStream(finalPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                have = AtomicFiles.Sha256Hex(f);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { have = null; } // ilegible (sector dañado): se reemplaza
            if (have == expectedSha256)
            {
                File.Delete(staged.TmpPath);
                return true;
            }
            try { ToQuarantine(to, finalPath, n); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                File.Delete(staged.TmpPath);
                throw; // falla de escritura del destino: quien llama la clasifica
            }
        }
        AtomicFiles.Publish(staged, finalPath);
        // La limpieza respeta la gracia por fecha: una copia debe verse nueva aunque el original sea viejo.
        File.SetLastWriteTimeUtc(finalPath, n.UtcDateTime);
        return true;
    }

    private static void ToQuarantine(BackupDestination to, string path, DateTimeOffset now)
    {
        var qdir = Path.Combine(to.Root, "cuarentena");
        Directory.CreateDirectory(qdir);
        var q = Path.Combine(qdir, Retention.QuarantineName(now, Path.GetFileName(path)));
        File.Move(path, q);
        File.SetLastWriteTimeUtc(q, now.UtcDateTime);
    }

    private sealed record Copy(string Src, string Dst, string Sha, long Bytes);

    /// <summary>
    /// Una excepción que no sea de E/S (p. ej. el corte simulado de un gancho de pruebas) sale tal cual, como si el
    /// proceso muriera: no queda punto visible a medias y la siguiente corrida reanuda.
    /// </summary>
    /// <exception cref="BackupBusyException">Uno de los dos destinos sigue ocupado tras la espera.</exception>
    public static SyncReport Sync(BackupDestination from, BackupDestination to, RetentionPolicy policy, int marginPct = 10,
        TimeSpan? lockWait = null, DateTimeOffset? now = null, string? lastFullyVerified = null, string? lastTestRestored = null)
    {
        var t = now ?? DateTimeOffset.Now;
        var wait = lockWait ?? TimeSpan.FromMinutes(10);
        int points = 0, files = 0;
        long bytes = 0;
        var damaged = new List<string>();
        SyncReport Report(string? why) => new(points, files, bytes, damaged, why);
        static string Rel(BackupDestination d, string p) => Path.GetRelativePath(d.Root, p).Replace('\\', '/');
        string? writing = null;
        IReadOnlySet<string> pinnedInFrom = new HashSet<string>();

        // false (y queda en Damaged) si el origen está dañado o no se puede leer.
        bool Put(string id, string src, string sha, string dst)
        {
            writing = Rel(to, dst);
            try
            {
                if (CopyVerified(src, sha, to, dst, t)) return true;
                damaged.Add($"{id}: {Rel(from, src)} dañado en el principal");
            }
            catch (SourceUnreadableException) { damaged.Add($"{id}: {Rel(from, src)} ilegible en el principal"); }
            return false;
        }

        // Antes del candado: tomarlo crearía la carpeta y .candado en una USB ausente o una carpeta ajena.
        if (BackupDestination.TryOpen(to.Root, to.RepoId) is null) return Report(Unavailable);
        try
        {
            using (from.Lock(wait))
            using (to.Lock(wait))
            {
                if (BackupDestination.TryOpen(to.Root, to.RepoId) is null) return Report(Unavailable);

                var pending = new List<(Manifest M, List<Copy> Files)>();
                foreach (var id in from.PointIds())
                {
                    var m = PointIdFormat().IsMatch(id) ? from.ReadManifest(id) : null;
                    if (m is null || m.Punto != id || m.Documentos.Any(d => !ShaFormat().IsMatch(d.Sha256)))
                    {
                        damaged.Add("puntos/" + id);
                        continue;
                    }
                    if (to.ReadManifest(id) is not null) continue;
                    var dump = Path.GetFileName(m.Base.Archivo);
                    pending.Add((m, [
                        new Copy(Path.Combine(from.PointDir(id), dump), Path.Combine(to.PointDir(id), dump), m.Base.Sha256, m.Base.Bytes),
                        .. m.Documentos.Select(d => new Copy(from.BlobPath(d.Sha256), to.BlobPath(d.Sha256), d.Sha256, d.Bytes))]));
                }

                // Contenido por hash o por punto: nunca cambia, así que "falta" es no existir o tener otro tamaño.
                static bool Missing(Copy c) { var f = new FileInfo(c.Dst); return !f.Exists || f.Length != c.Bytes; }
                var required = pending.SelectMany(p => p.Files).Where(Missing).DistinctBy(c => c.Dst).Sum(c => c.Bytes)
                    + pending.Sum(p => new FileInfo(ManifestPath(from, p.M.Punto)).Length);
                if (required > 0)
                {
                    var shortfall = required * (100 + marginPct) / 100.0 - to.FreeBytes();
                    if (shortfall > 0) return Report($"sin espacio: faltan {(long)Math.Ceiling(shortfall / (1 << 20))} MB");
                }

                var bad = new HashSet<string>(StringComparer.Ordinal); // orígenes ya vistos dañados en esta corrida
                foreach (var (m, copies) in pending)
                {
                    var ok = true;
                    foreach (var c in copies)
                    {
                        if (bad.Contains(c.Src))
                        {
                            damaged.Add($"{m.Punto}: {Rel(from, c.Src)} dañado en el principal");
                            ok = false;
                            continue;
                        }
                        if (!Missing(c)) continue;
                        if (!File.Exists(c.Src) || new FileInfo(c.Src).Length != c.Bytes)
                        {
                            damaged.Add($"{m.Punto}: {Rel(from, c.Src)} falta o tiene otro tamaño en el principal");
                            bad.Add(c.Src);
                            ok = false;
                            continue;
                        }
                        if (!Put(m.Punto, c.Src, c.Sha, c.Dst))
                        {
                            bad.Add(c.Src);
                            ok = false;
                            continue;
                        }
                        files++;
                        bytes += c.Bytes;
                        AtomicFiles.Fault?.Invoke("sync:after-blob");
                    }
                    if (!ok) continue; // el punto no aparece en el segundo destino

                    AtomicFiles.Fault?.Invoke("sync:before-manifest");
                    var src = ManifestPath(from, m.Punto);
                    // Mejor esfuerzo: sin LEEME el punto se restaura igual con el CLI.
                    try { AtomicFiles.WriteTextAtomic(Path.Combine(to.PointDir(m.Punto), "LEEME.txt"), File.ReadAllText(Path.Combine(from.PointDir(m.Punto), "LEEME.txt"))); }
                    catch (IOException) { }
                    // El hash esperado sale de los mismos bytes que aquí se validan como manifiesto sellado de este punto.
                    byte[] raw;
                    try { raw = File.ReadAllBytes(src); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        damaged.Add($"{m.Punto}: {Rel(from, src)} ilegible en el principal");
                        continue;
                    }
                    var parsed = Manifest.TryParse(Encoding.UTF8.GetString(raw));
                    if (parsed is null || !parsed.IsSealed() || parsed.Punto != m.Punto)
                    {
                        damaged.Add("puntos/" + m.Punto);
                        continue;
                    }
                    var dst = ManifestPath(to, m.Punto);
                    if (!Put(m.Punto, src, AtomicFiles.Sha256Hex(new MemoryStream(raw)), dst)) continue;
                    if (to.ReadManifest(m.Punto) is null)
                    {
                        ToQuarantine(to, dst, t);
                        damaged.Add($"{m.Punto}: {Rel(to, dst)} ilegible en el segundo destino tras copiarlo");
                        continue;
                    }
                    points++;
                }

                // FIJADO sigue al principal (fijar o soltar) en cada punto que ya está en el segundo, y la limpieza del
                // segundo recibe además los fijados del principal. Ante la duda (no se pudo listar) cuenta como fijado y
                // el FIJADO del segundo no se toca.
                var pinned = new HashSet<string>(StringComparer.Ordinal);
                foreach (var id in from.PointIds())
                {
                    var inFrom = PinnedIn(from, id);
                    if (inFrom != false) pinned.Add(id);
                    if (inFrom is null || !PointIdFormat().IsMatch(id) || to.ReadManifest(id) is null) continue;
                    try { if (inFrom.Value != to.IsPinned(id)) to.Pin(id, inFrom.Value); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                }
                pinnedInFrom = pinned;
            }
            // La limpieza del segundo solo corre tras una sincronización completa (spec "Segundo destino").
            if (damaged.Count > 0) return Report(null);
            try { Retention.Collect(to, policy, t, Grace, lastFullyVerified, lastTestRestored, wait, pinnedInFrom); }
            catch (Exception e) when (e is BackupBusyException or CliException) { } // la próxima corrida
            return Report(null);
        }
        catch (InvalidDataException)
        {
            return Report("error de escritura en el segundo destino: " + writing);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Lo que falla es el principal: que decida quien llama.
            if (BackupDestination.TryOpen(from.Root, from.RepoId) is null) throw;
            return Report(Unavailable);
        }
    }

    /// <summary>true/false si la carpeta del punto se listó; null si no se pudo (IsPinned diría false ante un error).</summary>
    private static bool? PinnedIn(BackupDestination d, string id)
    {
        try
        {
            AtomicFiles.Fault?.Invoke("sync:read-pin:" + id);
            return new DirectoryInfo(d.PointDir(id)).EnumerateFiles().Any(f => string.Equals(f.Name, "FIJADO", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string ManifestPath(BackupDestination d, string id) => Path.Combine(d.PointDir(id), "manifiesto.json");
}
