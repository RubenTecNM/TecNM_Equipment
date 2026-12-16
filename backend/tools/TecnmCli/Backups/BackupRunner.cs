using System.Diagnostics;
using System.Text.RegularExpressions;

namespace TecnmCli.Backups;

/// <summary>Estado para Due más los ids que la retención no puede borrar (último verificado completo y último probado).</summary>
internal sealed record RunState(BackupState State, string? VerifiedId, string? TestedId);

/// <summary>
/// Una corrida: la tarea horaria (RunScheduled, hace lo que toque según el plan) o un respaldo pedido (RunManual).
/// Orden: Punto → Sync → Collect → Verify → TestRestore. Cada trabajo falla solo: queda en el historial y sigue el resto.
/// El historial solo se escribe en destinos con marcador de este repositorio.
/// </summary>
internal sealed partial class BackupRunner(Deployment d, BackupPlan p)
{
    public static readonly TimeSpan ManualLockWait = TimeSpan.FromMinutes(10);

    [GeneratedRegex(@"^\d{8}-\d{6}$")]
    private static partial Regex PointIdFormat();

    // Costuras para pruebas: lo real por omisión.
    internal Func<string, bool, (PointResult Result, BackupDestination Dest)> TakePoint { get; set; } =
        (tipo, force) => d.TakePoint(p, tipo, apiRunning: null, force);
    internal Func<bool> HasChanges { get; set; } = () => d.PointHasChanges(p);
    internal Func<double?> SampleCpu { get; set; } = CpuGate.SampleCpuPercent;
    internal Action<TimeSpan> Sleep { get; set; } = Thread.Sleep;
    internal Func<BackupDestination, string, TestRestoreResult> TestRestore { get; set; } = TestRestorer.Run;

    internal Func<(bool Ok, string Detail)?> TestContinuous { get; set; } = () => p.Continuo.Activo ? d.TestContinuous(p) : null;

    /// <summary>Candado de proceso (database/.respaldo.candado): una sola corrida o comando de respaldo a la vez.</summary>
    /// <exception cref="BackupBusyException">Otro proceso lo tiene tras la espera.</exception>
    public static IDisposable ProcessLock(string root, TimeSpan wait)
    {
        var path = Path.Combine(root, "database", ".respaldo.candado");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var deadline = DateTime.UtcNow + wait;
        while (true)
        {
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (DateTime.UtcNow < deadline) { Thread.Sleep(TimeSpan.FromSeconds(2)); }
            catch (IOException) { throw new BackupBusyException("Otro respaldo está en curso."); }
        }
    }

    /// <summary>0 bien (también "omitido" porque ya corre otro); 1 si algún trabajo falló o halló daño.</summary>
    public int RunScheduled(DateTimeOffset now) => Run(now, scheduled: true, force: false);

    /// <summary>Punto ahora (force: aunque no haya cambios), sincronización y limpieza. 1 si no quedó punto.</summary>
    public int RunManual(bool force) => Run(DateTimeOffset.Now, scheduled: false, force);

    /// <summary>
    /// Nada sale de aquí como excepción: lo inesperado (un recurso de red que se cae a media lectura, permisos) se anota
    /// como "corrida error" donde haya un destino con marcador y devuelve 1.
    /// </summary>
    private int Run(DateTimeOffset now, bool scheduled, bool force)
    {
        try { return RunLocked(now, scheduled, force); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            BackupDestination? h = null;
            try { h = Destinations().FirstOrDefault(); } catch (Exception x) when (x is not OperationCanceledException) { }
            Record(h, new HistoryEntry(DateTimeOffset.Now, "corrida", "error", null, HistoryEntry.Why(e), null, null));
            Ui.Error($"La corrida de respaldo falló: {e.Message}");
            return ExitCodes.Failed;
        }
    }

    /// <summary>Plan inválido con --scheduled: se anota en el principal que diga el archivo (o el de omisión) si abre con marcador.</summary>
    public static void RecordInvalidPlan(string root, string message, DateTimeOffset now)
    {
        var principal = BackupPlan.Default.Destinos.Principal;
        try
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(root, "database", "respaldos.json")));
            if (node?["destinos"]?["principal"] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0) principal = s;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException) { }
        try
        {
            var path = Path.GetFullPath(principal, root);
            if (BackupDestination.ReadRepoId(path) is { } repo)
                Record(BackupDestination.TryOpen(path, repo), new HistoryEntry(now, "corrida", "error", null, $"plan inválido: {message}", null, null));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException) { }
    }

    private int RunLocked(DateTimeOffset now, bool scheduled, bool force)
    {
        IDisposable procLock;
        try { procLock = ProcessLock(d.Root, scheduled ? TimeSpan.Zero : ManualLockWait); }
        catch (BackupBusyException)
        {
            Record(Destinations().FirstOrDefault(), new HistoryEntry(now, "punto", "omitido", null, "otro respaldo en curso", null, null));
            Ui.Warn("Otro respaldo está en curso: esta corrida se omite.");
            return scheduled ? ExitCodes.Ok : ExitCodes.Failed;
        }

        using (procLock)
        {
            var dests = Destinations();
            var st = BuildState(dests.SelectMany(x => History(x).Read()), p.Destinos.Segundo is not null);
            var failed = CheckRecentManifests(dests, now);

            IReadOnlyList<BackupJob> jobs = scheduled ? BackupPlan.Due(p, st.State, now)
                : st.State.SyncPending ? [BackupJob.Point, BackupJob.Collect, BackupJob.Sync] : [BackupJob.Point, BackupJob.Collect];
            if (jobs.Count == 0) { Ui.Info("Nada que hacer en esta hora."); return failed ? ExitCodes.Failed : ExitCodes.Ok; }

            // Punto
            BackupDestination? pointDest = null;
            var pointDone = false;
            if (jobs.Contains(BackupJob.Point) && scheduled && !HasChanges())
            {
                // Primero cambios, luego CPU: sin nada nuevo no se espera ni se toma el punto.
                Record(dests.FirstOrDefault(), new HistoryEntry(now, "punto", "sin-cambios", null, null, 0, 0));
                Ui.Ok("Sin cambios desde el último punto.");
            }
            else if (jobs.Contains(BackupJob.Point))
            {
                if (scheduled) Gate("punto", dests.FirstOrDefault(), now);
                try
                {
                    var (r, dest) = TakePoint(scheduled ? "programado" : "manual", force);
                    pointDest = dest;
                    pointDone = r.Outcome == PointOutcome.Done;
                    if (r.Outcome == PointOutcome.Failed) { failed = true; Ui.Error($"No se tomó el punto: {r.Detail}"); }
                    else Ui.Ok(pointDone ? $"Punto {r.PointId} en {dest.Root}" : "Sin cambios desde el último punto.");
                }
                catch (BackupBusyException)
                {
                    Record(dests.FirstOrDefault(), new HistoryEntry(now, "punto", "omitido", null, "omitido: destino ocupado", null, null));
                    Ui.Warn("El destino está ocupado: no se tomó el punto.");
                    failed |= !scheduled;
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    failed = true;
                    // Sin repositorio todavía no hay dónde anotar: nunca se escribe en una carpeta sin marcador.
                    Record(Destinations().FirstOrDefault(), new HistoryEntry(now, "punto", "error", null, HistoryEntry.Why(e), null, null));
                    Ui.Error($"No se tomó el punto: {e.Message}");
                }
                dests = Destinations(); // el primer punto pudo crear el repositorio
            }

            // Sincronización: la pendiente y, siempre, la del punto recién tomado.
            if (p.Destinos.Segundo is { } segundo && (jobs.Contains(BackupJob.Sync) || pointDone))
                failed |= !Sync(dests, segundo, st, now);

            // Limpieza: solo después de un punto hecho (ruling: Due la pide junto con el punto).
            if (pointDone && pointDest is not null)
                failed |= !Job(pointDest, "gc", now, () =>
                {
                    var r = Retention.Collect(pointDest, p.Retencion, now, TimeSpan.FromHours(24), st.VerifiedId, st.TestedId);
                    var detail = r.SkippedReason ?? $"{r.PointsRemoved} puntos y {r.BlobsRemoved} archivos borrados"
                        + (r.Failed > 0 ? $", {r.Failed} no se pudieron borrar" : "");
                    return (r.SkippedReason is null && r.Failed == 0 ? "hecho" : "error", null, detail, r.BytesFreed);
                });

            // Verificación completa de cada destino con puntos (Verifier anota su propio historial).
            if (jobs.Contains(BackupJob.Verify) && dests.Where(x => x.PointIds().Count > 0).ToList() is { Count: > 0 } toVerify)
            {
                Gate("verify-completa", toVerify[0], now);
                foreach (var x in toVerify)
                {
                    try { failed |= Verifier.Verify(x, dests.FirstOrDefault(o => o != x), full: true, now: now).DamagedPoints.Count > 0; }
                    catch (BackupBusyException) { Record(x, new HistoryEntry(now, "verify-completa", "omitido", null, "omitida: destino ocupado", null, null)); }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        failed = true;
                        Record(x, new HistoryEntry(now, "verify-completa", "error", null, HistoryEntry.Why(e), null, null));
                    }
                }
            }

            // Prueba de restauración del punto más reciente con manifiesto sano (de cualquier destino).
            if (jobs.Contains(BackupJob.TestRestore) && LatestHealthy(dests) is { Dest: { } trDest, Id: { } trId })
            {
                Gate("test-restore", trDest, now);
                failed |= !RunTest(trDest, trId, now);
            }

            return failed ? ExitCodes.Failed : ExitCodes.Ok;
        }
    }

    /// <summary>"tecnm backup test-restore": la prueba ahora, sin esperar a la CPU. 1 si falló o no hay puntos.</summary>
    public int RunTestRestore(DateTimeOffset now)
    {
        try
        {
            using var _ = ProcessLock(d.Root, ManualLockWait);
            if (LatestHealthy(Destinations()) is not { Dest: { } dest, Id: { } id })
            {
                Ui.Error("No hay un punto sano que probar: toma uno con tecnm backup.");
                return ExitCodes.Failed;
            }
            return RunTest(dest, id, now) ? ExitCodes.Ok : ExitCodes.Failed;
        }
        catch (BackupBusyException e)
        {
            Ui.Error($"{e.Message} No se hizo la prueba.");
            return ExitCodes.Failed;
        }
    }

    /// <summary>"tecnm backup sync": copia ahora y queda en el historial. 1 si no terminó (sin destino, sin espacio) o halló daño.</summary>
    public int RunSync(DateTimeOffset now)
    {
        if (p.Destinos.Segundo is not { } segundo) { Ui.Warn("Sin segundo destino configurado."); return ExitCodes.Ok; }
        try
        {
            using var _ = ProcessLock(d.Root, ManualLockWait);
            var dests = Destinations();
            return Sync(dests, segundo, BuildState(dests.SelectMany(x => History(x).Read()), hasSecond: true), now, mustFinish: true)
                ? ExitCodes.Ok : ExitCodes.Failed;
        }
        catch (Exception e) when (e is not OperationCanceledException) { Ui.Error(e.Message); return ExitCodes.Failed; }
    }

    /// <summary>"tecnm backup verify": revisa cada destino y repara desde el otro. 1 si algo quedó dañado o un destino no se revisó.</summary>
    public int RunVerify(bool full, DateTimeOffset now)
    {
        try
        {
            using var _ = ProcessLock(d.Root, ManualLockWait);
            var dests = Destinations();
            if (dests.Count == 0) { Ui.Error("Sin destinos disponibles."); return ExitCodes.Failed; }
            var failed = false;
            foreach (var x in dests)
            {
                var r = Verifier.Verify(x, dests.FirstOrDefault(o => o != x), full, now: now);
                var text = $"{x.Root}: {r.FilesChecked} archivos revisados, {r.Repaired} puntos reparados, {r.DamagedPoints.Count} dañados";
                if (r.DamagedPoints.Count == 0) Ui.Ok(text);
                else { failed = true; Ui.Error($"{text}: {string.Join(", ", r.DamagedPoints)}"); }
            }
            foreach (var path in new[] { p.Destinos.Principal, p.Destinos.Segundo }.OfType<string>().Where(x => !dests.Any(o => DestinationCheck.SamePath(o.Root, x))))
            {
                failed = true;
                Ui.Error($"{path}: no disponible, no se revisó.");
            }
            return failed ? ExitCodes.Failed : ExitCodes.Ok;
        }
        catch (Exception e) when (e is not OperationCanceledException) { Ui.Error(e.Message); return ExitCodes.Failed; }
    }

    /// <summary>Punto más reciente con manifiesto sano de cualquier destino; empate: el principal (OrderByDescending es estable).</summary>
    private static (BackupDestination? Dest, string? Id) LatestHealthy(IReadOnlyList<BackupDestination> dests) =>
        dests.Select(x => (Dest: (BackupDestination?)x, Id: x.PointIds().LastOrDefault(i => PointIdFormat().IsMatch(i) && x.ReadManifest(i)?.Punto == i)))
            .Where(t => t.Id is not null).OrderByDescending(t => t.Id, StringComparer.Ordinal).FirstOrDefault();

    private bool RunTest(BackupDestination dest, string id, DateTimeOffset now)
    {
        var ok = RunPointTest(dest, id, now);
        if (TestContinuous() is { } c) ok &= Job(dest, "continuo", now, () => (c.Ok ? "hecho" : "error", null, c.Detail, null));
        return ok;
    }

    private bool RunPointTest(BackupDestination dest, string id, DateTimeOffset now) => Job(dest, "test-restore", now, () =>
    {
        var r = TestRestore(dest, id);
        // Sin contenedor la prueba no corrió: se reintenta la hora siguiente, no la semana siguiente.
        return (r.Ok ? "hecho" : r.Detail.StartsWith(TestRestorer.NotStarted, StringComparison.Ordinal) ? "omitido" : "error", id, r.Detail, null);
    });

    /// <summary>mustFinish: pedida a mano, "pendiente" u "omitida" también son fallo.</summary>
    private bool Sync(IReadOnlyList<BackupDestination> dests, string segundo, RunState st, DateTimeOffset now, bool mustFinish = false)
    {
        var repo = dests.FirstOrDefault()?.RepoId;
        var from = repo is null ? null : BackupDestination.TryOpen(p.Destinos.Principal, repo);
        var to = repo is null ? null : BackupDestination.TryOpen(segundo, repo);
        if (from is null || to is null)
        {
            var why = from is null ? "destino principal no disponible" : Syncer.Unavailable;
            Record(dests.FirstOrDefault(), new HistoryEntry(now, "sync", "pendiente", null, why, 0, null));
            Ui.Warn($"Copia al segundo destino pendiente: {why}.");
            return !mustFinish; // pendiente no es un fallo: el panel avisa si pasa de AvisarCopiaAtrasadaDias
        }
        var finished = false;
        return Job(from, "sync", now, () =>
        {
            var r = Syncer.Sync(from, to, p.Retencion, now: now, lastFullyVerified: st.VerifiedId, lastTestRestored: st.TestedId);
            var outcome = r.SkippedReason == Syncer.Unavailable ? "pendiente"
                : r.SkippedReason is not null ? "error"
                : r.Damaged.Count > 0 ? "dañado"
                : r.PointsCopied + r.FilesCopied == 0 ? "sin-cambios" : "hecho";
            finished = outcome is "hecho" or "sin-cambios";
            var detail = r.SkippedReason ?? (r.Damaged.Count > 0 ? string.Join("; ", r.Damaged) : $"{r.PointsCopied} puntos, {r.FilesCopied} archivos");
            return (outcome, null, detail, r.Bytes);
        }) && (finished || !mustFinish);
    }

    /// <summary>Corre un trabajo y anota resultado, CPU del proceso y bytes. false si falló o halló daño.</summary>
    private static bool Job(BackupDestination h, string job, DateTimeOffset now, Func<(string Outcome, string? PointId, string? Detail, long? Bytes)> work)
    {
        var cpu0 = Process.GetCurrentProcess().TotalProcessorTime;
        double Cpu() => (Process.GetCurrentProcess().TotalProcessorTime - cpu0).TotalSeconds;
        try
        {
            var (outcome, id, detail, bytes) = work();
            // La hora real de fin: un sync anotado con la hora de arranque quedaría "antes" del punto que copió.
            Record(h, new HistoryEntry(DateTimeOffset.Now > now ? DateTimeOffset.Now : now, job, outcome, id, detail, Cpu(), bytes));
            var ok = outcome is "hecho" or "sin-cambios" or "pendiente";
            var text = $"{job}: {outcome}" + (detail is null ? "" : $" ({detail})");
            if (ok) Ui.Ok(text); else Ui.Error(text);
            return ok;
        }
        catch (BackupBusyException)
        {
            Record(h, new HistoryEntry(now, job, "omitido", null, "omitida: destino ocupado", Cpu(), null));
            Ui.Warn($"{job}: omitida, destino ocupado.");
            return true;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Record(h, new HistoryEntry(now, job, "error", null, HistoryEntry.Why(e), Cpu(), null));
            Ui.Error($"{job}: {e.Message}");
            return false;
        }
    }

    /// <summary>Espera a que baje la CPU; si esperó, lo anota como "pospuesto" con la última lectura.</summary>
    private void Gate(string job, BackupDestination? h, DateTimeOffset now)
    {
        var waits = 0;
        CpuGate.WaitForQuiet(p.Recursos, SampleCpu, t => { waits++; Sleep(t); }, out var pct);
        if (waits > 0)
            Record(h, new HistoryEntry(now, job, "pospuesto", null, $"pospuesto (CPU {pct:0} %) {waits * 10} min", null, null));
    }

    /// <summary>
    /// Al arrancar (spec, garantía 5): manifiestos de los 2 últimos puntos de cada destino (lectura y hash). Si alguno
    /// falla, verificación rápida, que lo anota y lo repara desde el otro destino si allá está sano.
    /// </summary>
    private static bool CheckRecentManifests(IReadOnlyList<BackupDestination> dests, DateTimeOffset now)
    {
        var failed = false;
        foreach (var x in dests)
        {
            var bad = x.PointIds().Where(i => PointIdFormat().IsMatch(i)).TakeLast(2).Where(i => x.ReadManifest(i)?.Punto != i).ToList();
            if (bad.Count == 0) continue;
            Ui.Warn($"Manifiesto dañado en {x.Root}: {string.Join(", ", bad)}. Se intenta reparar.");
            try { failed |= Verifier.Verify(x, dests.FirstOrDefault(o => o != x), full: false, now: now).DamagedPoints.Count > 0; }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                failed = true;
                Record(x, new HistoryEntry(now, "verify", "dañado", null, $"manifiesto dañado: {string.Join(", ", bad)} ({e.Message})", null, null));
            }
        }
        return failed;
    }

    /// <summary>Destinos que abren con el marcador del repositorio: principal primero.</summary>
    private List<BackupDestination> Destinations()
    {
        if (Deployment.RepoId(p) is not { } repo) return [];
        return new[] { p.Destinos.Principal, p.Destinos.Segundo }.OfType<string>()
            .Select(path => BackupDestination.TryOpen(path, repo)).OfType<BackupDestination>().ToList();
    }

    private static BackupHistory History(BackupDestination x) => new(Path.Combine(x.Root, "historial.jsonl"));

    /// <summary>Mejor esfuerzo y nunca sin marcador (pudo desaparecer durante la corrida).</summary>
    private static void Record(BackupDestination? h, HistoryEntry e)
    {
        if (h is null || BackupDestination.TryOpen(h.Root, h.RepoId) is null) return;
        try { History(h).Append(e); }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Para Due cuenta lo que corrió: punto hecho o sin-cambios; verificación completa hecha o dañada; prueba de
    /// restauración hecha o fallida (ruling: se reintentan en el siguiente horario, no cada hora); sync hecho o
    /// sin-cambios. Error, omitido o pospuesto se reintentan al siguiente despertar. Los ids protegidos de la retención
    /// salen solo de lo que salió bien.
    /// </summary>
    internal static RunState BuildState(IEnumerable<HistoryEntry> history, bool hasSecond)
    {
        var h = history.OrderBy(e => e.At).ToList();
        HistoryEntry? Last(string job, Func<HistoryEntry, bool> ok) => h.LastOrDefault(e => e.Job == job && ok(e));
        var point = Last("punto", e => e.Outcome is "hecho" or "sin-cambios");
        var newPoint = Last("punto", e => e.Outcome == "hecho");
        var verifyRan = Last("verify-completa", e => e.Outcome is "hecho" or "dañado");
        var verify = Last("verify-completa", e => e.Outcome == "hecho" && e.PointId is not null);
        var testRan = Last("test-restore", e => e.Outcome is "hecho" or "error");
        var test = Last("test-restore", e => e.Outcome == "hecho");
        var sync = Last("sync", e => e.Outcome is "hecho" or "sin-cambios");
        var pending = hasSecond && newPoint is not null && (sync is null || newPoint.At > sync.At);
        return new RunState(new BackupState(point?.At, verifyRan?.At, testRan?.At, pending), verify?.PointId, test?.PointId);
    }
}
