using System.Formats.Tar;

namespace TecnmCli.Backups;

/// <summary>
/// Una corrida del respaldo continuo (cada plan.Continuo.Minutos): completo y diferencial en sus días, a la hora del
/// punto nocturno, y siempre un ciclo con el WAL y los documentos nuevos. Todo se publica por .tmp/ y hash; el ciclo se
/// anota al final, así que un corte a medias solo repite trabajo.
/// </summary>
internal sealed class ContinuousRunner(BackupDestination principal, Func<BackupDestination?> openSecond, IContinuousSource src, BackupPlan plan, Func<DateTimeOffset> clock)
{
    /// <summary>La cadena ya no puede continuar: falta un segmento. Se empieza otra.</summary>
    private sealed class ChainBrokenException(string why) : Exception(why);

    private readonly ChainStore _store = new(principal);
    private bool _cleaned;

    /// <exception cref="BackupBusyException">Otro ciclo sigue corriendo.</exception>
    public ContinuousState Run()
    {
        using var _ = _store.Lock(TimeSpan.Zero);
        var before = _store.ReadState();
        ContinuousState state;
        try
        {
            var (hasta, problem) = Cycle();
            string? pending = null;
            // El segundo se abre después de guardar en el principal: una carpeta de red caída tarda minutos en responder.
            if (plan.Destinos.Segundo is not null) pending = openSecond() is { } second ? ToSecond(new ChainStore(second)) : Syncer.Unavailable;
            state = new ContinuousState(clock(), problem is null, problem, hasta, pending);
            if (problem is not null && before?.Detalle != problem) Record("error", problem, null);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            var why = HistoryEntry.Why(e);
            state = new ContinuousState(clock(), false, why, before?.Hasta, before?.SegundoPendiente);
            if (before?.Detalle != why) Record("error", why, null); // corre a cada rato: solo cuando cambia
        }
        _store.WriteState(state);
        return state;
    }

    /// <summary>Problema: no se pudo tomar el completo o el diferencial que tocaba; el ciclo sí se guardó y se reintenta en el siguiente.</summary>
    private (DateTimeOffset Hasta, string? Problema) Cycle()
    {
        var system = src.Prepare(plan.Continuo.TopeMb);
        var current = _store.Ids().LastOrDefault() is { } last ? _store.Read(last) : null;
        if (current?.Cortada is not null) current = null;
        if (current is not null && current.Sistema != system) current = Cut(current, "la base de datos se recreó");
        if (src.CutReason() is { } why)
        {
            if (current is not null) current = Cut(current, why);
            src.ClearTransit();
        }
        if (current is null) return (Start(system), null);

        try
        {
            var now = clock();
            bool Due(Func<DayOfWeek, bool> days, DateTimeOffset since) =>
                BackupPlan.LastSlot(plan.Nocturno.Hora, BackupPlan.DayOrder.Where(days).ToHashSet(), now, TimeZoneInfo.Local) is { } at && at > since;
            var renew = Due(d => d == plan.Continuo.Completo, current.Bases[0].Fin);
            string? problem = null;
            if (!renew && Due(plan.Continuo.Diferencial.Contains, current.Bases[^1].Fin))
            {
                try
                {
                    current = AddDifferential(current);
                    Clean();
                }
                // Sin los resúmenes de WAL desde el completo, PostgreSQL no puede hacer el diferencial: se empieza con otro completo.
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { renew = true; }
            }
            if (renew)
            {
                // shortcut: si falla se reintenta en cada ciclo; espaciarlo cuando un completo tarde más que un ciclo.
                try { return (Renew(current, TakeFull(), system), null); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { problem = $"no se pudo tomar el respaldo completo: {HistoryEntry.Why(e)}"; }
            }
            return (Collect(current), problem);
        }
        catch (ChainBrokenException e)
        {
            Cut(current, e.Message);
            src.ClearTransit();
            return (Start(system), null);
        }
    }

    private Chain? Cut(Chain c, string why)
    {
        _store.Write(c with { Cortada = why });
        Record("error", $"cadena {c.Id} cortada: {why}; se empieza otra", null);
        return null;
    }

    private DateTimeOffset Start(string system)
    {
        var chain = Publish(TakeFull(), system);
        return Collect(chain);
    }

    /// <summary>Completo nuevo sin dejar hueco: la cadena vieja recibe el WAL hasta después del completo; la nueva repite lo que necesita.</summary>
    private DateTimeOffset Renew(Chain old, (AtomicFiles.Staged File, ChainBase Base) full, string system)
    {
        Collect(old, keepFrom: full.Base.Desde);
        var chain = Publish(full, system);
        var hasta = Collect(chain);
        Clean();
        return hasta;
    }

    private void Clean()
    {
        _store.Clean(plan.Continuo.Dias, clock());
        _cleaned = true;
    }

    private string? ToSecond(ChainStore second)
    {
        if (_store.CopyTo(second, clock()) is { } why) return why;
        if (!_cleaned) return null;
        try
        {
            using var _ = second.Lock(TimeSpan.FromSeconds(20));
            second.Clean(plan.Continuo.Dias, clock());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or BackupBusyException) { } // la próxima noche
        return null;
    }

    private (AtomicFiles.Staged File, ChainBase Base) TakeFull() => TakeBase("completo", "completo.tar.zst", null);

    private (AtomicFiles.Staged File, ChainBase Base) TakeBase(string tipo, string name, Stream? full)
    {
        Directory.CreateDirectory(principal.TmpDir);
        var tmp = Path.Combine(principal.TmpDir, Guid.NewGuid().ToString("N"));
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                src.TakeBase(fs, full);
                fs.Flush(true);
            }
            var fin = src.Clock();
            string desde, sha;
            long bytes;
            using (var r = File.OpenRead(tmp)) desde = src.ReadStartSegment(r);
            using (var r = File.OpenRead(tmp)) (sha, bytes) = (AtomicFiles.Sha256Hex(r), r.Length);
            return (new AtomicFiles.Staged(tmp, sha, bytes), new ChainBase(tipo, name, bytes, sha, fin, desde));
        }
        catch
        {
            try { File.Delete(tmp); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    private Chain Publish((AtomicFiles.Staged File, ChainBase Base) full, string system)
    {
        var now = clock();
        var id = BackupFiles.Stamp(now.LocalDateTime);
        while (Directory.Exists(_store.Dir(id))) id = BackupFiles.Stamp((now += TimeSpan.FromSeconds(1)).LocalDateTime);
        AtomicFiles.Publish(full.File, _store.BasePath(id, full.Base));
        AtomicFiles.Fault?.Invoke("chain:after-base");
        var c = _store.Write(new Chain(1, id, now, system, [full.Base], null, ""));
        Record("hecho", "completo", full.Base.Bytes);
        return c;
    }

    private Chain AddDifferential(Chain c)
    {
        (AtomicFiles.Staged File, ChainBase Base) dif;
        using (var full = File.OpenRead(_store.BasePath(c.Id, c.Bases[0])))
            dif = TakeBase("diferencial", $"diferencial-{BackupFiles.Stamp(clock().LocalDateTime)}.tar.zst", full);
        AtomicFiles.Publish(dif.File, _store.BasePath(c.Id, dif.Base));
        var changed = _store.Write(c with { Bases = [.. c.Bases, dif.Base] });
        Record("hecho", "diferencial", dif.Base.Bytes);
        return changed;
    }

    /// <summary>Guarda el WAL y los documentos nuevos. keepFrom: segmentos que además necesita la cadena que sigue (no se borran del tránsito).</summary>
    private DateTimeOffset Collect(Chain c, string? keepFrom = null)
    {
        var (hasta, closed) = src.CloseSegment();
        var cycles = _store.Cycles(c.Id);
        var have = cycles.SelectMany(x => x.Wal).Select(w => w.Nombre).ToList();
        var next = have.Count == 0 ? c.Bases[0].Desde : WalName.Next(have[^1]);
        var transit = src.ListTransit();
        static bool Before(string a, string b) => string.CompareOrdinal(a, b) < 0;
        var wanted = transit.Where(s => !Before(s, next) && !Before(closed, s)).ToList();
        foreach (var s in wanted)
        {
            if (s != next) throw new ChainBrokenException($"falta el segmento de WAL {next}");
            next = WalName.Next(s);
        }
        if (next != WalName.Next(closed)) throw new ChainBrokenException($"falta el segmento de WAL {next}");

        var wal = new List<WalFile>();
        if (wanted.Count > 0)
        {
            var staged = ReadTar(src.OpenTransitTar(wanted));
            foreach (var s in wanted)
            {
                if (!staged.Remove(s + ".zst", out var f)) throw new IOException($"no se pudo leer el segmento {s}");
                AtomicFiles.Publish(f, _store.WalPath(c.Id, s));
                wal.Add(new WalFile(s, f.Sha256, f.Bytes));
            }
        }
        AtomicFiles.Fault?.Invoke("chain:after-wal");
        // Después del WAL: el archivo de un documento se escribe antes del COMMIT de su fila, así que ya está en disco.
        var (docs, missing) = Documents(cycles);
        if (missing.Count > 0) Ui.Warn($"{missing.Count} documentos que la base nombra no están en disco: {string.Join(", ", missing.Take(3))}");
        _store.AppendCycle(c.Id, new ChainCycle(hasta, wal, docs, missing));
        AtomicFiles.Fault?.Invoke("chain:after-cycle");
        src.DeleteTransit([.. transit.Where(s => !Before(closed, s) && (keepFrom is null || Before(s, keepFrom)))]);
        return hasta;
    }

    private (List<ManifestDoc> Docs, List<string> Missing) Documents(IReadOnlyList<ChainCycle> cycles)
    {
        var known = cycles.SelectMany(x => x.Documentos).Select(d => d.StorageKey).ToHashSet(StringComparer.Ordinal);
        var rows = src.ListDocumentRows().DistinctBy(r => r.StorageKey).Where(r => !known.Contains(r.StorageKey)).ToList();
        var docs = new List<ManifestDoc>();
        if (rows.Count == 0) return (docs, []);

        // Una cadena nueva nombra todos los documentos: los del último punto ya están en el almacén y no se releen.
        var point = principal.PointIds().Reverse().Select(principal.ReadManifest).FirstOrDefault(m => m is not null)?
            .Documentos.ToDictionary(d => d.StorageKey, StringComparer.Ordinal) ?? [];
        var toRead = new Dictionary<string, DocRow>(StringComparer.Ordinal);
        var missing = new List<string>();
        foreach (var r in rows)
        {
            if (point.TryGetValue(r.StorageKey, out var d) && d.Bytes == r.SizeBytes
                && new FileInfo(principal.BlobPath(d.Sha256)) is { Exists: true } f && f.Length == d.Bytes) docs.Add(d);
            else if (PointWriter.SafeKey(r.StorageKey)) toRead[r.StorageKey] = r;
            else missing.Add(r.StorageKey);
        }
        if (toRead.Count > 0)
        {
            foreach (var (name, f) in ReadTar(src.OpenDocumentsTar([.. toRead.Keys]), tolerant: true))
            {
                if (!toRead.TryGetValue(name, out var r) || r.SizeBytes != f.Bytes) { File.Delete(f.TmpPath); continue; }
                AtomicFiles.Publish(f, principal.BlobPath(f.Sha256));
                docs.Add(new ManifestDoc(name, f.Sha256, f.Bytes));
                toRead.Remove(name);
            }
            missing.AddRange(toRead.Keys); // se reintentan en el siguiente ciclo
        }
        return (docs, missing);
    }

    /// <summary>tolerant: si tar termina con error (falta un archivo), vale lo que sí entregó completo.</summary>
    private Dictionary<string, AtomicFiles.Staged> ReadTar(Stream tar, bool tolerant = false)
    {
        var all = new Dictionary<string, AtomicFiles.Staged>(StringComparer.Ordinal);
        try
        {
            using (tar)
            {
                var reader = new TarReader(tar);
                while (reader.GetNextEntry() is { } e)
                    if (e.DataStream is not null)
                        all[e.Name.StartsWith("./", StringComparison.Ordinal) ? e.Name[2..] : e.Name] = AtomicFiles.Stage(principal.TmpDir, e.DataStream);
            }
        }
        catch (SourceReadException) when (tolerant) { }
        return all;
    }

    private void Record(string outcome, string detail, long? bytes)
    {
        try { new BackupHistory(Path.Combine(principal.Root, "historial.jsonl")).Append(new HistoryEntry(clock(), "continuo", outcome, null, detail, null, bytes)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
