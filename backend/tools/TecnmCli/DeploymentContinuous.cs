using System.Globalization;
using System.Text;
using TecnmCli.Backups;
using TecnmCli.Tui;

namespace TecnmCli;

internal sealed record ContinuousWindow(DateTimeOffset Desde, DateTimeOffset Hasta);

/// <summary>Estado del respaldo continuo para "tecnm backup continuo" y el panel. Ventanas: periodos a los que se puede volver.</summary>
internal sealed record ContinuousInfo(bool Activo, bool Programado, int Dias, int Minutos, string Completo, string Diferencial, ContinuousState? Ultimo, IReadOnlyList<ContinuousWindow> Ventanas, long Bytes);

/// <summary>Respaldo continuo (specs/respaldos-continuos.design.md): encender, apagar, un ciclo, y volver a una fecha y hora.</summary>
internal sealed partial class Deployment
{
    private string ContinuousTaskName => BackupSchedule.ContinuousTaskName(Root);

    /// <summary>"AAAA-MM-DD HH:MM[:SS]" en la hora local de este equipo.</summary>
    internal static DateTimeOffset ParseMoment(string text, DateTimeOffset now)
    {
        if (!DateTime.TryParseExact(text.Trim(), ["yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
            throw CliException.Usage($"--hasta: «{text}» no es una fecha y hora AAAA-MM-DD HH:MM (hora de este equipo).", null);
        var at = new DateTimeOffset(t, TimeZoneInfo.Local.GetUtcOffset(t));
        return at <= now ? at : throw CliException.Usage($"--hasta: «{text}» todavía no llega.", null);
    }

    internal ContinuousInfo Continuous()
    {
        var plan = ReadBackupPlan();
        // El principal manda; con él ausente se ve lo que tenga el segundo.
        var store = BackupDestinations(plan, touchSecond: true).Select(x => new ChainStore(x.Dest)).FirstOrDefault();
        return new ContinuousInfo(plan.Continuo.Activo, ContinuousScheduled(), plan.Continuo.Dias, plan.Continuo.Minutos,
            DayLetters([plan.Continuo.Completo]), DayLetters(plan.Continuo.Diferencial), store?.ReadState(),
            store is null ? [] : [.. store.Windows().Select(w => new ContinuousWindow(w.Desde, w.Hasta))], store?.Bytes() ?? 0);
    }

    /// <summary>Última corrida según el principal (barato: lo consulta el estado cada pocos segundos).</summary>
    internal ContinuousState? ContinuousLast(BackupPlan plan) =>
        BackupDestinations(plan, touchSecond: false).Select(x => new ChainStore(x.Dest).ReadState()).FirstOrDefault();

    private static string DayLetters(IEnumerable<DayOfWeek> days) =>
        string.Join(',', BackupPlan.DayOrder.Where(days.Contains).Select(d => BackupPlan.Letters[Array.IndexOf(BackupPlan.DayOrder, d)]));

    /// <summary>Plan guardado con esa política, o CliException si algún valor no es válido (no se guardó nada).</summary>
    private BackupPlan WithContinuous(ContinuousPolicy policy)
    {
        var wanted = LoadSavedPlan() with { Continuo = policy };
        return wanted.Validate() is { Count: > 0 } errors
            ? throw new CliException(ExitCodes.Usage, "BACKUP_PLAN_INVALID", string.Join(" ", errors), "Corrige el valor y repite; no se guardó nada.")
            : wanted;
    }

    /// <summary>Cambia las opciones sin encender ni apagar. Encendido, la tarea se reprograma con la frecuencia nueva.</summary>
    public bool ContinuousSet(ContinuousPolicy policy)
    {
        var wanted = WithContinuous(policy with { Activo = LoadSavedPlan().Continuo.Activo });
        if (wanted.Continuo.Activo && !ScheduleContinuous(wanted.Continuo.Minutos)) return false;
        SaveBackupPlan(wanted);
        Ui.Ok("Opciones del respaldo continuo guardadas." + (wanted.Continuo.Activo ? " Valen desde el siguiente ciclo." : " Valen cuando lo enciendas."));
        return true;
    }

    public bool ContinuousOn(ContinuousPolicy policy)
    {
        Ui.Title("Encender el respaldo continuo");
        Ready();
        var wanted = WithContinuous(policy with { Activo = true });
        var plan = LoadBackupPlan() with { Continuo = wanted.Continuo };
        if (!new DockerContinuousSource(this, plan, ApiRunning).ArchivingEnabled()) throw DockerContinuousSource.NotReady();
        var dest = OpenForPoint(plan, RepoId(plan));
        if (!DestinationCheck.SamePath(dest.Root, plan.Destinos.Principal))
            throw new CliException(ExitCodes.NotReady, "BACKUP_DEST_UNAVAILABLE", "El respaldo continuo necesita el destino principal, y no está disponible.",
                "Conecta el disco o corrige el plan (tecnm backup plan).");
        ProtectBackupDir(dest);
        if (!ScheduleContinuous(plan.Continuo.Minutos)) return false;
        SaveBackupPlan(wanted);
        Ui.Ok($"Encendido: un ciclo cada {plan.Continuo.Minutos} min; se podrá volver a cualquier minuto de los últimos {plan.Continuo.Dias} días.");
        if (plan.Destinos.Segundo is null) Ui.Warn("Sin segundo destino, lo continuo protege de errores, no de perder el disco: agrega uno (panel de respaldos, opción 4).");
        return ContinuousCycle();
    }

    public bool ContinuousOff()
    {
        Ui.Title("Apagar el respaldo continuo");
        var saved = LoadSavedPlan();
        SaveBackupPlan(saved with { Continuo = saved.Continuo with { Activo = false } });
        UnscheduleContinuous();
        var plan = LoadBackupPlan();
        var principal = RepoId(plan) is { } repo ? BackupDestination.TryOpen(plan.Destinos.Principal, repo) : null;
        try
        {
            Ready();
            // Un ciclo en curso termina antes de quitarle la carpeta.
            using var _ = principal is null ? null : new ChainStore(principal).Lock(TimeSpan.FromMinutes(2));
            new DockerContinuousSource(this, plan, ApiRunning).Remove();
        }
        catch (Exception e) when (e is BackupBusyException or IOException or CliException)
        {
            Ui.Error($"El plan quedó apagado, pero la base sigue juntando cambios hasta su tope ({e.Message}). Repite tecnm backup continuo off.");
            return false;
        }
        Ui.Ok("Apagado. Lo ya guardado se conserva y todavía sirve para restaurar.");
        return true;
    }

    /// <summary>Un ciclo ahora. Apagado: no hace nada (la tarea pudo quedar).</summary>
    public bool ContinuousCycle()
    {
        var plan = LoadBackupPlan();
        if (!plan.Continuo.Activo) { Ui.Info("El respaldo continuo está apagado (tecnm backup continuo on)."); return true; }
        Ready();
        if (RepoId(plan) is not { } repo || BackupDestination.TryOpen(plan.Destinos.Principal, repo) is not { } principal)
            throw new CliException(ExitCodes.NotReady, "BACKUP_DEST_UNAVAILABLE", "El destino principal no está disponible: los cambios esperan junto a la base.",
                "Conecta el disco; el siguiente ciclo los copia.");
        ContinuousState state;
        try
        {
            state = ProgressDisplay.Busy("Guardando los cambios…", () =>
                new ContinuousRunner(principal, () => plan.Destinos.Segundo is { } s ? BackupDestination.TryOpen(s, repo) : null,
                    new DockerContinuousSource(this, plan, ApiRunning), plan, () => DateTimeOffset.Now).Run());
        }
        catch (BackupBusyException) { Ui.Info("Otro ciclo sigue en curso: este se omite."); return true; }
        if (!state.Ok) { Ui.Error($"Ciclo con error: {state.Detalle}"); return false; }
        Ui.Ok($"Ciclo guardado: se puede volver hasta {state.Hasta?.ToLocalTime():yyyy-MM-dd HH:mm:ss}.");
        if (state.SegundoPendiente is { } why) Ui.Warn($"Copia al segundo destino pendiente: {why}.");
        return true;
    }

    // ---------------------------------------------------- volver a una hora

    /// <summary>Punto "reconstruido" con los datos de esa hora. Producción no se toca. null si no se pudo (ya se dijo por qué).</summary>
    public string? Rebuild(DateTimeOffset target)
    {
        Ui.Title($"Reconstruir {target.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
        Ready();
        var plan = LoadBackupPlan();
        try
        {
            using var _ = BackupRunner.ProcessLock(Root, BackupRunner.ManualLockWait);
            using var src = OpenRebuilt(plan, target);
            var dest = OpenForPoint(plan, RepoId(plan));
            // Índice de un solo uso: los documentos que el destino ya tiene no se vuelven a copiar.
            var index = Path.Combine(dest.TmpDir, Guid.NewGuid().ToString("N"));
            var r = ProgressDisplay.Busy("Guardando el punto reconstruido…", () => new PointWriter(dest, src, new DocumentIndex(index),
                new BackupHistory(Path.Combine(dest.Root, "historial.jsonl")), () => DateTimeOffset.Now).TakePoint("reconstruido", force: true));
            File.Delete(index);
            if (r.Outcome != PointOutcome.Done) { Ui.Error($"No se pudo guardar el punto: {r.Detail}"); return null; }
            if (src.Missing.Count > 0)
                Ui.Warn($"{src.Missing.Count} documentos que la base nombra ya faltaban en disco cuando se respaldó: {string.Join(", ", src.Missing.Take(3))}");
            Ui.Ok($"Punto {r.PointId} con los datos de esa hora.");
            return r.PointId;
        }
        catch (Exception e) when (e is BackupBusyException or IOException)
        {
            Ui.Error($"No se pudo reconstruir: {e.Message}");
            return null;
        }
    }

    /// <summary>Reemplaza todos los datos por los que había a esa hora. Quien llama ya confirmó.</summary>
    public bool RestoreTo(DateTimeOffset target)
    {
        if (Rebuild(target) is not { } id) return false;
        OperationScope.Token.ThrowIfCancellationRequested();
        return Restore(id);
    }

    private RebuiltSource OpenRebuilt(BackupPlan plan, DateTimeOffset target)
    {
        var dests = OpenDestinations(plan).Select(x => x.Dest).ToList();
        var found = ProgressDisplay.Busy("Verificando la cadena…", () => Rebuilder.Find(dests, target));
        if (found is null)
        {
            static string Local(DateTimeOffset t) => t.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            var windows = dests.SelectMany(d => new ChainStore(d).Windows()).Distinct().OrderBy(w => w.Desde).ToList();
            throw new CliException(ExitCodes.NotReady, "MOMENT_NOT_AVAILABLE", "No hay respaldo continuo sano que cubra esa hora: no se cambió nada.",
                windows.Count == 0 ? "Usa un punto: tecnm backup list"
                    : "Se puede volver a: " + string.Join("; ", windows.Select(w => $"{Local(w.Desde)} a {Local(w.Hasta)}")));
        }
        var env = Env;
        return ProgressDisplay.Busy("Avanzando la base hasta esa hora en un contenedor temporal…",
            () => new RebuiltSource(found, target, env["POSTGRES_USER"], env["POSTGRES_DB"]));
    }

    /// <summary>Prueba semanal: levantar la base a una hora al azar de lo recuperable. null si todavía no hay nada que probar.</summary>
    internal (bool Ok, string Detail)? TestContinuous(BackupPlan plan)
    {
        var windows = OpenDestinations(plan).Take(1).SelectMany(x => new ChainStore(x.Dest).Windows()).ToList();
        if (windows.Count == 0) return null;
        var (from, to) = windows[^1];
        var at = from + (to - from) * Random.Shared.NextDouble();
        var what = $"prueba de volver a {at.ToLocalTime():yyyy-MM-dd HH:mm:ss}";
        try
        {
            using var src = OpenRebuilt(plan, at);
            return (true, $"{what}: audit_log hasta {src.ReadChangeMarker().LastAuditLogId}");
        }
        catch (Exception e) when (e is IOException or CliException) { return (false, $"{what}: {e.Message}"); }
    }

    // ---------------------------------------------------------------- tarea

    internal bool ContinuousScheduled() => OperatingSystem.IsWindows()
        ? Shell.Capture("schtasks", ["/Query", "/TN", ContinuousTaskName]).Code == 0
        : BackupSchedule.HasContinuousCron(Shell.Capture("crontab", ["-l"]).Output, Root);

    private bool ScheduleContinuous(int minutes)
    {
        var exe = PublishedExe();
        if (OperatingSystem.IsWindows())
        {
            if (!CreateTask(ContinuousTaskName, BackupSchedule.WindowsContinuousTaskXml(exe, Root, DateTime.Today, minutes))) return false;
        }
        else if (!WriteCrontab(c => BackupSchedule.ContinuousCrontab(c, exe, Root, Path.Combine(BackupDir, "respaldo.log"), minutes))) return false;
        Ui.Ok($"Tarea de cada {minutes} min programada.");
        return true;
    }

    private void UnscheduleContinuous()
    {
        if (!ContinuousScheduled()) return;
        var ok = OperatingSystem.IsWindows()
            ? Shell.Capture("schtasks", ["/Delete", "/F", "/TN", ContinuousTaskName]).Code == 0
            : WriteCrontab(c => BackupSchedule.ContinuousCrontab(c, null, Root, "", 5));
        if (!ok) Ui.Warn("No se pudo quitar la tarea del respaldo continuo; con el plan apagado no hace nada.");
    }

    private static string PublishedExe() =>
        Environment.ProcessPath is { } exe && Path.GetFileNameWithoutExtension(exe) == "tecnm" ? exe
            : throw new CliException(ExitCodes.NotReady, "CLI_NOT_PUBLISHED",
                "Con 'dotnet run' no se puede programar: usa el tecnm publicado.", "database/instalar.ps1 o database/instalar.sh");

    private static bool CreateTask(string name, string content)
    {
        var xml = Path.Combine(Path.GetTempPath(), $"tecnm-{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(xml, content, Encoding.Unicode);
            if (Shell.Stream("schtasks", ["/Create", "/F", "/TN", name, "/XML", xml]) == 0) return true;
        }
        finally { File.Delete(xml); }
        Ui.Error("schtasks no pudo crear la tarea.");
        return false;
    }

    private static bool WriteCrontab(Func<string, string> change)
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(change(Shell.Capture("crontab", ["-l"]).Output)));
        if (Shell.PipeIn("crontab", ["-"], input) == 0) return true;
        Ui.Error("No se pudo escribir el crontab.");
        return false;
    }
}
