using System.Diagnostics;
using System.Formats.Tar;

namespace TecnmCli.Backups;

internal enum PointOutcome { Done, NoChanges, Failed }

internal sealed record PointResult(PointOutcome Outcome, string? PointId, string? Detail);

/// <summary>
/// Toma un punto de recuperación (spec "Cómo se toma un punto", Garantías 2 y 3): base primero, luego los documentos
/// que la base nombra; todo pasa por .tmp/ y se verifica; el manifiesto es lo último en publicarse.
/// </summary>
internal sealed class PointWriter(BackupDestination dest, IBackupSource src, DocumentIndex index, BackupHistory history,
    Func<DateTimeOffset> clock, TimeSpan? lockWait = null)
{
    /// <summary>Falla esperada de la corrida: el mensaje va tal cual al historial.</summary>
    private sealed class PointFailedException(string message) : Exception(message);

    internal static readonly string CliVersion = typeof(PointWriter).Assembly.GetName().Version?.ToString(3) ?? "";

    /// <exception cref="BackupBusyException">Otro proceso tiene el destino; quien llama lo anota como omitido.</exception>
    public PointResult TakePoint(string tipo, bool force = false)
    {
        if (!Manifest.TiposValidos.Contains(tipo)) throw new ArgumentException($"Tipo de punto no válido: {tipo}", nameof(tipo));
        var cpu0 = Process.GetCurrentProcess().TotalProcessorTime;
        using var _ = dest.Lock(lockWait ?? TimeSpan.FromMinutes(10));
        var now = clock();
        double Cpu() => (Process.GetCurrentProcess().TotalProcessorTime - cpu0).TotalSeconds;
        var staged = new List<AtomicFiles.Staged>();
        string? id = null;
        var published = false;
        try
        {
            var marker = src.ReadChangeMarker();
            var last = dest.PointIds().Reverse().Select(dest.ReadManifest).FirstOrDefault(m => m is not null);
            if (!force && Unchanged(last, marker))
            {
                TryAppend(new HistoryEntry(now, "punto", "sin-cambios", null, null, Cpu(), 0));
                return new PointResult(PointOutcome.NoChanges, null, null);
            }

            id = BackupFiles.Stamp(now.DateTime);
            if (dest.PointIds().Contains(id)) throw new PointFailedException($"Ya existe el punto {id}.");

            var dump = StageDump();
            staged.Add(dump);
            if (!IsPgDump(dump.TmpPath)) throw new PointFailedException("el volcado de la base salió vacío o no es válido");
            AtomicFiles.Fault?.Invoke("point:after-dump");

            // Después del dump: todo documento que la base nombra ya está en disco (se escribe antes del COMMIT).
            var rows = src.ListDocumentRows().DistinctBy(r => r.StorageKey).ToList();
            var files = src.ListDocumentFiles().DistinctBy(f => f.StorageKey).ToDictionary(f => f.StorageKey, StringComparer.Ordinal);
            var docs = new Dictionary<string, (DocFile File, string Sha, long Bytes)>(StringComparer.Ordinal);
            var toRead = new List<DocRow>();
            foreach (var row in rows)
            {
                if (!SafeKey(row.StorageKey)) throw new PointFailedException($"nombre de documento no válido: {row.StorageKey}");
                if (!files.TryGetValue(row.StorageKey, out var f)) throw new PointFailedException($"falta el archivo de {row.StorageKey}");
                if (f.Bytes == row.SizeBytes && index.TryGet(f, out var sha) && dest.HasBlob(sha)) docs[row.StorageKey] = (f, sha, f.Bytes);
                else toRead.Add(row);
            }

            var read = new Dictionary<string, (DocFile File, AtomicFiles.Staged Staged)>(StringComparer.Ordinal);
            var (bad, _) = ReadDocuments(toRead, files, read, staged);
            if (bad.Count > 0)
            {
                // Reintento una vez con un listado nuevo; si sigue distinto, el archivo está cambiando.
                var fresh = src.ListDocumentFiles().DistinctBy(f => f.StorageKey).ToDictionary(f => f.StorageKey, StringComparer.Ordinal);
                (bad, var tarError) = ReadDocuments(bad, fresh, read, staged);
                if (tarError is not null) throw new PointFailedException($"no se pudieron leer los documentos: {tarError}");
                if (bad.Count > 0)
                    throw new PointFailedException($"el documento {bad[0].StorageKey} cambió durante la lectura; no se publicó el punto");
            }

            long written = 0;
            foreach (var (key, (file, s)) in read)
            {
                var path = dest.BlobPath(s.Sha256);
                if (!File.Exists(path)) written += s.Bytes;
                AtomicFiles.Publish(s, path);
                docs[key] = (file, s.Sha256, s.Bytes);
            }
            AtomicFiles.Fault?.Invoke("point:after-blobs");

            AtomicFiles.Publish(dump, Path.Combine(dest.PointDir(id), "base.dump"));
            written += dump.Bytes;

            foreach (var (key, d) in docs)
                if (new FileInfo(dest.BlobPath(d.Sha)) is not { Exists: true } fi || fi.Length != d.Bytes)
                    throw new PointFailedException($"el almacén no tiene completo el documento {key}");

            var m = Manifest.Seal(new Manifest(1, id, tipo, now, CliVersion, CliVersion,
                new ManifestDb("base.dump", dump.Bytes, dump.Sha256, marker.LastAuditLogId, marker.DocumentCount),
                [.. docs.Select(kv => new ManifestDoc(kv.Key, kv.Value.Sha, kv.Value.Bytes))], ""));
            AtomicFiles.Fault?.Invoke("point:before-manifest");
            dest.PublishManifest(m);
            // Desde aquí el punto existe: nada de lo que sigue puede convertirlo en fallo.
            published = true;

            foreach (var d in docs.Values) index.Set(d.File, d.Sha);
            try { index.Save(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // caché: la siguiente corrida relee

            var lastDocs = last?.Documentos.ToDictionary(d => d.StorageKey, d => d.Sha256, StringComparer.Ordinal) ?? [];
            var modified = read.Where(kv => lastDocs.TryGetValue(kv.Key, out var old) && old != kv.Value.Staged.Sha256)
                .Select(kv => kv.Key).Order(StringComparer.Ordinal).ToList();
            var detail = modified.Count > 0 ? "documento modificado fuera del sistema: " + string.Join(", ", modified) : null;
            TryAppend(new HistoryEntry(now, "punto", "hecho", id, detail, Cpu(), written));
            return new PointResult(PointOutcome.Done, id, detail);
        }
        catch (Exception e) when (!published)
        {
            var detail = e is PointFailedException ? e.Message : $"{e.GetType().Name}: {e.Message}";
            TryAppend(new HistoryEntry(now, "punto", "error", id, detail, Cpu(), null));
            return new PointResult(PointOutcome.Failed, id, detail);
        }
        finally
        {
            // Lo publicado ya se movió; aquí solo quedan temporales de una corrida fallida.
            foreach (var s in staged)
                try { File.Delete(s.TmpPath); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    // Con el disco lleno el historial tampoco se puede escribir; el resultado se devuelve igual.
    /// <summary>Mismo marcador que el último punto: no hay nada nuevo que respaldar.</summary>
    internal static bool Unchanged(Manifest? last, ChangeMarker marker) =>
        last is not null && last.Base.UltimoAuditLogId == marker.LastAuditLogId && last.Base.DocumentosVigentes == marker.DocumentCount;

    private void TryAppend(HistoryEntry e)
    {
        try { history.Append(e); } catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>pg_dump -Fc empieza con "PGDMP"; vacío o cualquier otra cosa no es un volcado.</summary>
    private static bool IsPgDump(string path)
    {
        using var f = File.OpenRead(path);
        var head = new byte[5];
        return f.ReadAtLeast(head, 5, throwOnEndOfStream: false) == 5 && head.AsSpan().SequenceEqual("PGDMP"u8);
    }

    /// <summary>La clave va por stdin a tar -T: nada que tar lea como opción, ruta absoluta, salida de la raíz u otra línea.</summary>
    internal static bool SafeKey(string key) =>
        key.Length > 0 && key[0] is not ('/' or '-') && key.IndexOfAny(['\n', '\r', '\0']) < 0 && !key.Split('/').Contains("..");

    private AtomicFiles.Staged StageDump()
    {
        Directory.CreateDirectory(dest.TmpDir);
        var tmp = Path.Combine(dest.TmpDir, Guid.NewGuid().ToString("N"));
        long bytes;
        using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            src.DumpDatabase(fs);
            fs.Flush(true);
            bytes = fs.Length;
        }
        using var r = File.OpenRead(tmp);
        return new AtomicFiles.Staged(tmp, AtomicFiles.Sha256Hex(r), bytes);
    }

    /// <summary>Lee en un solo tar los documentos pedidos; devuelve los que no coinciden con el listado o con la base.</summary>
    private (List<DocRow> Bad, string? TarError) ReadDocuments(List<DocRow> rows, Dictionary<string, DocFile> files,
        Dictionary<string, (DocFile, AtomicFiles.Staged)> read, List<AtomicFiles.Staged> staged)
    {
        if (rows.Count == 0) return ([], null);
        var pending = rows.ToDictionary(r => r.StorageKey, StringComparer.Ordinal);
        var bad = new List<DocRow>();
        var firstStaged = staged.Count;
        try
        {
            using var tar = src.OpenDocumentsTar([.. pending.Keys]);
            var reader = new TarReader(tar);
            while (reader.GetNextEntry() is { } e)
            {
                var key = e.Name.StartsWith("./", StringComparison.Ordinal) ? e.Name[2..] : e.Name;
                if (e.DataStream is null || !pending.Remove(key, out var row)) continue;
                var s = AtomicFiles.Stage(dest.TmpDir, e.DataStream);
                staged.Add(s);
                // tar guarda segundos enteros; el listado puede traer fracción.
                if (!files.TryGetValue(key, out var f) || e.Length != f.Bytes || s.Bytes != f.Bytes || f.Bytes != row.SizeBytes
                    || e.ModificationTime.ToUnixTimeSeconds() != f.Modified.ToUnixTimeSeconds())
                {
                    File.Delete(s.TmpPath);
                    bad.Add(row);
                }
                else read[key] = (f, s);
            }
        }
        catch (SourceReadException e)
        {
            // tar falló (p. ej. un archivo cambió al leerlo): nada de esta pasada vale; todos van al reintento.
            foreach (var s in staged.Skip(firstStaged)) File.Delete(s.TmpPath);
            foreach (var r in rows) read.Remove(r.StorageKey);
            return (rows, e.Message);
        }
        bad.AddRange(pending.Values); // pedidos que el tar no trajo
        return (bad, null);
    }
}
