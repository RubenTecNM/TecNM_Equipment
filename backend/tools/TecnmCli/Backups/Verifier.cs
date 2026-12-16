using System.Text;
using System.Text.RegularExpressions;

namespace TecnmCli.Backups;

/// <summary>Repaired: puntos que quedaron sanos tras reponer algo desde el otro destino.</summary>
internal sealed record VerifyReport(int FilesChecked, int Repaired, IReadOnlyList<string> DamagedPoints);

/// <summary>
/// Verificación de integridad (spec "Verificación de integridad"): relee un destino y repone lo dañado o faltante
/// solo desde una copia verificada del otro. Sin copia sana no cambia nada: el archivo dañado se queda donde está.
/// </summary>
internal static partial class Verifier
{
    [GeneratedRegex(@"^\d{8}-\d{6}$")]
    private static partial Regex PointIdFormat();

    [GeneratedRegex(@"^[0-9a-f]{64}$")]
    private static partial Regex ShaFormat();

    // Corto a propósito: Sync toma principal→segundo; si aquí esperamos al otro mucho, dos procesos se bloquean.
    private static readonly TimeSpan OtherLockWait = TimeSpan.FromSeconds(5);

    private sealed record Item(string Path, string Sha, long Bytes);

    private static string ManifestPath(BackupDestination d, string id) => Path.Combine(d.PointDir(id), "manifiesto.json");

    /// <summary>Manifiesto que cuenta como punto: id con formato, sellado, del mismo punto y con hashes válidos.</summary>
    private static Manifest? ValidManifest(BackupDestination d, string id)
    {
        var m = PointIdFormat().IsMatch(id) ? d.ReadManifest(id) : null;
        return m is not null && m.Punto == id && ShaFormat().IsMatch(m.Base.Sha256)
            && m.Documentos.All(x => ShaFormat().IsMatch(x.Sha256)) ? m : null;
    }

    private static List<Item> Items(BackupDestination d, Manifest m) =>
        [new(Path.Combine(d.PointDir(m.Punto), Path.GetFileName(m.Base.Archivo)), m.Base.Sha256, m.Base.Bytes),
         .. m.Documentos.Select(x => new Item(d.BlobPath(x.Sha256), x.Sha256, x.Bytes))];

    private static bool HashMatches(Item i)
    {
        try
        {
            if (!File.Exists(i.Path)) return false;
            AtomicFiles.Fault?.Invoke("verify:read:" + i.Path);
            using var f = new FileStream(i.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return AtomicFiles.Sha256Hex(f) == i.Sha;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Relee el dump y cada documento del punto y compara hashes; true solo si todo coincide.</summary>
    public static bool VerifyPoint(BackupDestination d, Manifest m) =>
        ShaFormat().IsMatch(m.Base.Sha256) && m.Documentos.All(x => ShaFormat().IsMatch(x.Sha256)) && Items(d, m).All(HashMatches);

    /// <summary>
    /// full=false: los 2 últimos puntos, manifiesto y existencia y tamaño de lo que nombra. full=true: todos los
    /// puntos, releyendo cada archivo (cada blob una sola vez por corrida).
    /// </summary>
    /// <exception cref="BackupBusyException">El destino sigue ocupado tras la espera.</exception>
    public static VerifyReport Verify(BackupDestination d, BackupDestination? other, bool full, TimeSpan? lockWait = null, DateTimeOffset? now = null)
    {
        var t = now ?? DateTimeOffset.Now;
        var cpu0 = System.Diagnostics.Process.GetCurrentProcess().TotalProcessorTime;
        string? newestSound = null; // con full: el punto que la retención protege como "último verificado completo"
        int filesChecked = 0, repaired = 0;
        var damaged = new List<string>();
        var notes = new List<string>();
        var seen = new Dictionary<string, bool>(StringComparer.Ordinal); // ruta → sana, por corrida
        var otherWait = lockWait is { } w && w < OtherLockWait ? w : OtherLockWait;

        // El candado del otro se toma solo mientras se repara un punto, para no frenar sus respaldos toda la corrida.
        // Devuelve por qué no se pudo reparar, o null.
        string? WithOther(Action<BackupDestination> repair)
        {
            if (other is null) return "sin segundo destino";
            if (BackupDestination.TryOpen(other.Root, other.RepoId) is null) return "otro destino no disponible";
            try
            {
                using (other.Lock(otherWait)) repair(other);
                return null;
            }
            catch (BackupBusyException) { return "reparación pendiente: destino ocupado"; }
        }

        bool Ok(Item i)
        {
            if (seen.TryGetValue(i.Path, out var ok)) return ok;
            filesChecked++;
            ok = full ? HashMatches(i) : new FileInfo(i.Path) is { Exists: true } f && f.Length == i.Bytes;
            return seen[i.Path] = ok;
        }

        bool Put(string src, string sha, string dst)
        {
            if (!File.Exists(src)) return false;
            try { return Syncer.CopyVerified(src, sha, d, dst, t); }
            catch (Exception e) when (e is Syncer.SourceUnreadableException or InvalidDataException or IOException or UnauthorizedAccessException) { return false; }
        }

        void RepairManifest(BackupDestination o, string id)
        {
            if (ValidManifest(o, id) is null) return;
            // El hash esperado sale de los mismos bytes que se validan como manifiesto sellado.
            var src = ManifestPath(o, id);
            byte[] raw;
            try { raw = File.ReadAllBytes(src); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
            var parsed = Manifest.TryParse(Encoding.UTF8.GetString(raw));
            if (parsed is not null && parsed.IsSealed() && parsed.Punto == id)
                Put(src, AtomicFiles.Sha256Hex(new MemoryStream(raw)), ManifestPath(d, id));
        }

        using (d.Lock(lockWait ?? TimeSpan.FromMinutes(10)))
        {
            var ids = d.PointIds();
            if (full) newestSound = ids.LastOrDefault(i => PointIdFormat().IsMatch(i));
            // Una carpeta ajena con manifiesto no ocupa lugar entre los dos últimos, pero se reporta igual.
            IReadOnlyList<string> todo = full ? ids : [.. ids.Where(i => PointIdFormat().IsMatch(i)).TakeLast(2), .. ids.Where(i => !PointIdFormat().IsMatch(i))];
            foreach (var id in todo)
            {
                var m = ValidManifest(d, id);
                if (m is null) filesChecked++;
                List<Item> bad = m is null ? [] : Items(d, m).Where(i => !Ok(i)).ToList();
                if (m is not null && bad.Count == 0) continue;

                var why = !PointIdFormat().IsMatch(id) ? "no es un punto" : WithOther(o =>
                {
                    if (m is null)
                    {
                        RepairManifest(o, id);
                        m = ValidManifest(d, id);
                        if (m is null) return;
                        bad = [.. Items(d, m).Where(i => !Ok(i))];
                    }
                    var mine = Items(d, m);
                    var theirs = Items(o, m);
                    foreach (var i in bad)
                        if (Put(theirs[mine.FindIndex(x => x.Path == i.Path)].Path, i.Sha, i.Path)) seen[i.Path] = true;
                });
                if (m is not null && bad.All(i => seen[i.Path]) && VerifyPoint(d, m)) { repaired++; continue; }
                damaged.Add(id);
                var what = m is null ? "manifiesto" : string.Join(", ", bad.Where(i => !seen[i.Path]).Select(i => Path.GetFileName(i.Path)));
                notes.Add($"{id}: {what}" + (why is null ? "" : $" ({why})"));
            }
        }

        var otherStore = other is not null && BackupDestination.TryOpen(other.Root, other.RepoId) is { } o2 ? new ChainStore(o2) : null;
        var chains = new ChainStore(d).Verify(otherStore, full, t);
        filesChecked += chains.Checked;
        repaired += chains.Repaired;
        damaged.AddRange(chains.Damaged);
        notes.AddRange(chains.Damaged);

        var detail = $"{filesChecked} archivos revisados, {repaired} puntos reparados, {damaged.Count} dañados"
            + (damaged.Count > 0 ? ": " + string.Join("; ", notes) : "");
        // Mejor esfuerzo: con el disco lleno el historial no se escribe, el resultado se devuelve igual.
        try { new BackupHistory(Path.Combine(d.Root, "historial.jsonl")).Append(new HistoryEntry(t, full ? "verify-completa" : "verify", damaged.Count == 0 ? "hecho" : "dañado",
            newestSound is not null && !damaged.Contains(newestSound) ? newestSound : null, detail,
            (System.Diagnostics.Process.GetCurrentProcess().TotalProcessorTime - cpu0).TotalSeconds, null)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return new VerifyReport(filesChecked, repaired, damaged);
    }
}
