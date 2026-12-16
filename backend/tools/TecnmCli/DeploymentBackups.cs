using System.Globalization;
using TecnmCli.Backups;
using TecnmCli.Tui;

namespace TecnmCli;

/// <summary>Plan de respaldos (ver, cambiar, validar), estado para el panel y "tecnm status", y comandos sueltos (init, pin, prueba).</summary>
internal sealed partial class Deployment
{
    /// <summary>El plan tal como está guardado (rutas relativas sin resolver), para editarlo. Plan inválido: CliException.</summary>
    internal BackupPlan LoadSavedPlan() => BackupPlan.Load(PlanFile);

    internal string PlanPath => PlanFile;

    private static HashSet<DayOfWeek> ParseDays(string option, string text)
    {
        var letters = text.Split(',').Select(x => x.Trim().ToUpperInvariant()).ToList();
        if (letters.Any(l => l.Length != 1 || !BackupPlan.Letters.Contains(l[0])))
            throw CliException.Usage($"--{option}: «{text}»: usa letras L M X J V S D separadas por comas (L,M,X).");
        return letters.Select(l => BackupPlan.DayOrder[BackupPlan.Letters.IndexOf(l[0])]).ToHashSet();
    }

    /// <summary>Opciones de "backup continuo on|set"; solo cambia lo que se indica. Los límites los revisa BackupPlan.Validate.</summary>
    internal static ContinuousPolicy ApplyContinuousArgs(ContinuousPolicy b, CliArgs a)
    {
        int Int(string option, int current) => a.Get(option) is not { } v ? current
            : int.TryParse(v.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : throw CliException.Usage($"--{option}: «{v}» no es un número entero.");
        var full = a.Get("completo") is { } c ? ParseDays("completo", c) : [b.Completo];
        if (full.Count != 1) throw CliException.Usage("--completo: un solo día (D).");
        return b with
        {
            Minutos = Int("cada", b.Minutos), Dias = Int("dias", b.Dias), TopeMb = Int("tope", b.TopeMb), Completo = full.Single(),
            Diferencial = a.Get("diferencial") is not { } x ? b.Diferencial : x.Trim() is "" or "off" ? new HashSet<DayOfWeek>() : ParseDays("diferencial", x),
        };
    }

    /// <summary>
    /// Opciones de "backup plan set" sobre el plan base. Solo cambia lo que se indica. Un valor mal escrito es
    /// CliException de uso (nunca FormatException); los límites (retención ≥ 1, CPU 10-100…) los revisa SaveBackupPlan.
    /// </summary>
    internal static BackupPlan ApplyPlanArgs(BackupPlan b, CliArgs a)
    {
        static CliException Bad(string option, string why) => CliException.Usage($"--{option}: {why}");
        static TimeOnly Time(string option, string v) =>
            TimeOnly.TryParseExact(v.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)
                ? t : throw Bad(option, $"«{v}» no es una hora HH:MM (de 00:00 a 23:59).");
        static int Int(CliArgs a, string option, int current) => a.Get(option) is not { } v ? current
            : int.TryParse(v.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : throw Bad(option, $"«{v}» no es un número entero.");

        var dias = a.Get("dias") is { } d ? ParseDays("dias", d) : b.Nocturno.Dias;
        var extra = a.Get("extra") is not { } e ? b.PuntosExtra
            : e.Trim() is "" or "off" ? []
            : e.Split(',').Select(t => Time("extra", t)).Distinct().Order().ToList();
        var principal = a.Get("principal") is not { } p ? b.Destinos.Principal
            : string.IsNullOrWhiteSpace(p) ? throw Bad("principal", "no puede quedar vacío.") : p.Trim();
        // Vacío, espacios u "off": sin segundo destino (nunca una ruta "").
        var segundo = a.Get("segundo") is not { } s ? b.Destinos.Segundo
            : string.IsNullOrWhiteSpace(s) || s.Trim() == "off" ? null : s.Trim();

        return b with
        {
            Nocturno = new Schedule(a.Get("hora") is { } h ? Time("hora", h) : b.Nocturno.Hora, dias),
            PuntosExtra = extra,
            Retencion = b.Retencion with
            {
                Diarios = Int(a, "diarios", b.Retencion.Diarios),
                Semanales = Int(a, "semanales", b.Retencion.Semanales),
                Mensuales = Int(a, "mensuales", b.Retencion.Mensuales),
            },
            Destinos = b.Destinos with { Principal = principal, Segundo = segundo },
            Recursos = new ResourcePolicy(a.Get("prioridad")?.Trim() ?? b.Recursos.Prioridad,
                Int(a, "cpu", b.Recursos.CpuUmbralPct), Int(a, "posponer", b.Recursos.PosponerMaxMin)),
        };
    }

    /// <summary>
    /// Valida el plan y los destinos que cambiaron (existe o se puede crear, se puede escribir, espacio para 7 veces el
    /// promedio semanal; la misma regla que Init: una carpeta con otros archivos y sin marcador, o con el marcador de
    /// otro repositorio, no se adopta) y solo entonces escribe database/respaldos.json. Inválido: CliException y el
    /// archivo no se toca.
    /// </summary>
    internal void SaveBackupPlan(BackupPlan plan)
    {
        if (plan.Validate() is { Count: > 0 } errors)
            throw new CliException(ExitCodes.Usage, "BACKUP_PLAN_INVALID", string.Join(" ", errors), "Corrige el valor y repite; no se guardó nada.");
        var principalFull = Path.GetFullPath(plan.Destinos.Principal, Root);
        var segundoFull = plan.Destinos.Segundo is { } sg ? Path.GetFullPath(sg, Root) : null;
        if (segundoFull is not null && DestinationCheck.SamePath(principalFull, segundoFull))
            throw new CliException(ExitCodes.Usage, "BACKUP_PLAN_INVALID", $"El segundo destino es la misma carpeta que el principal ({principalFull}).",
                "Elige un disco externo o una carpeta de red; no se guardó nada.");

        BackupPlan? saved = null;
        try { saved = LoadSavedPlan(); }
        catch (CliException) { } // el guardado era inválido: se validan los dos destinos
        // El repositorio que ya existe: el de los destinos guardados (solo el principal y el segundo de antes).
        var repo = saved is null ? null : BackupDestination.ReadRepoId(Path.GetFullPath(saved.Destinos.Principal, Root))
            ?? (saved.Destinos.Segundo is { } ss ? BackupDestination.ReadRepoId(Path.GetFullPath(ss, Root)) : null);
        var weekly = DestinationCheck.WeeklyBytes(BackupHistoryEntries(touchSecond: false), DateTimeOffset.Now);
        foreach (var (name, path, full, before) in new[]
                 {
                     ("principal", plan.Destinos.Principal, principalFull, saved?.Destinos.Principal),
                     ("segundo", plan.Destinos.Segundo, segundoFull, saved?.Destinos.Segundo),
                 })
        {
            if (path is null || full is null || (saved is not null && before is not null && DestinationCheck.SamePath(full, Path.GetFullPath(before, Root)))) continue;
            if (DestinationCheck.Problems(full, weekly) is { Count: > 0 } problems)
                throw new CliException(ExitCodes.Usage, "BACKUP_DEST_INVALID", $"Destino {name}: {string.Join(" ", problems)}",
                    "Conecta el disco o elige otra carpeta; no se guardó nada.");
            var marker = BackupDestination.ReadRepoId(full);
            if (marker is not null && repo is not null && marker != repo)
                throw new CliException(ExitCodes.Usage, "BACKUP_DEST_OTHER_REPO", $"Destino {name}: {full} pertenece a otro repositorio de respaldos.",
                    "Elige otra carpeta; no se guardó nada.");
            if (marker is null && BackupDestination.HasForeignFiles(full))
                throw new CliException(ExitCodes.Usage, "BACKUP_DEST_NOT_EMPTY", $"Destino {name}: {full} tiene otros archivos y no es un destino de respaldos.",
                    $"Usa la subcarpeta {Path.Combine(path, "tecnm-respaldos")}; no se guardó nada.");
            if (DestinationCheck.MappedUnc(full) is { } unc)
                Ui.Warn($"{full} es una unidad de red mapeada: la tarea programada puede no verla. Usa la ruta UNC: {unc}");
        }
        plan.Save(PlanFile);
    }

    /// <summary>
    /// Destinos con marcador. Sin touchSecond solo el principal, con su propio marcador: ni siquiera se lee el del
    /// segundo (una carpeta de red caída tarda en responder y el estado se consulta cada 8 s).
    /// </summary>
    private static IEnumerable<(string Name, BackupDestination Dest)> BackupDestinations(BackupPlan p, bool touchSecond)
    {
        if (touchSecond) return OpenDestinations(p);
        var principal = p.Destinos.Principal;
        return BackupDestination.ReadRepoId(principal) is { } repo && BackupDestination.TryOpen(principal, repo) is { } d ? [("principal", d)] : [];
    }

    /// <summary>Historial de los destinos con marcador (el segundo solo si touchSecond: puede ser una carpeta de red lenta).</summary>
    internal IReadOnlyList<HistoryEntry> BackupHistoryEntries(bool touchSecond, BackupPlan? plan = null) =>
        BackupDestinations(plan ?? ReadBackupPlan(), touchSecond)
            .SelectMany(x =>
            {
                try { return new BackupHistory(Path.Combine(x.Dest.Root, "historial.jsonl")).Read(); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
            })
            .OrderBy(e => e.At).ToList();

    /// <summary>
    /// Disponibilidad, puntos dañados y espacio de cada destino. Con full=false (tablero de estado, cada pocos
    /// segundos) no toca el segundo destino ni lee manifiestos: los daños salen del historial de la última verificación.
    /// </summary>
    internal DestinationsStatus BackupDestinationsStatus(BackupPlan plan, bool full)
    {
        var open = BackupDestinations(plan, full).ToList();
        var damaged = new List<string>();
        SpaceInfo? Space(string name)
        {
            if (!full || open.FirstOrDefault(x => x.Name == name).Dest is not { } dest) return null;
            var manifests = dest.PointIds().Select(id => (Id: id, M: dest.ReadManifest(id))).ToList();
            damaged.AddRange(manifests.Where(x => x.M is null).Select(x => $"{x.Id} ({name})"));
            var used = manifests.Where(x => x.M is not null).Sum(x => x.M!.Base.Bytes)
                + manifests.Where(x => x.M is not null).SelectMany(x => x.M!.Documentos).DistinctBy(x => x.Sha256).Sum(x => x.Bytes);
            long free;
            try { free = dest.FreeBytes(); }
            catch (IOException) { free = -1; }
            return new SpaceInfo(used + new ChainStore(dest).Bytes(), free);
        }
        return new DestinationsStatus(open.Any(x => x.Name == "principal"),
            plan.Destinos.Segundo is null || !full ? null : open.Any(x => x.Name == "segundo"),
            damaged, Space("principal"), Space("segundo"));
    }

    /// <summary>Avisos de respaldos para "tecnm status" y el tablero: los del panel, solo con el principal (nunca el segundo).</summary>
    internal IReadOnlyList<string> BackupWarnings() => BackupWarnings(ReadBackupPlan());

    internal IReadOnlyList<string> BackupWarnings(BackupPlan plan) =>
        WarningsOf(plan, BackupHistoryEntries(touchSecond: false, plan));

    private List<string> WarningsOf(BackupPlan plan, IReadOnlyList<HistoryEntry> h) =>
        BackupPanel.Summary(plan, h, BackupDestinationsStatus(plan, full: false), DateTimeOffset.Now)
            .Concat(BackupPanel.ContinuousNotes(plan, plan.Continuo.Activo ? ContinuousLast(plan) : null, h, DateTimeOffset.Now))
            .Where(n => n.Tone == Tone.Warning).Select(n => n.Text).ToList();

    /// <summary>
    /// Crea el marcador en los destinos del plan que no lo tienen (con el repoId del que ya lo tenga, o uno nuevo). Es
    /// el paso explícito para un principal reemplazado a propósito: el respaldo nunca escribe en una carpeta sin marcador
    /// si el repositorio ya existe en otro destino. Si un destino del plan no responde no hace nada: con el segundo
    /// desconectado no se sabría su repositorio y se partiría en dos.
    /// </summary>
    public bool InitBackups()
    {
        Ui.Title("Preparar los destinos de respaldo");
        var plan = LoadBackupPlan();
        foreach (var (name, path) in new[] { ("principal", plan.Destinos.Principal), ("segundo", plan.Destinos.Segundo) })
            if (path is not null && BackupDestination.ReadRepoId(path) is null && DestinationCheck.Problems(path, null) is { Count: > 0 } problems)
                throw new CliException(ExitCodes.NotReady, "BACKUP_DEST_UNAVAILABLE",
                    $"El destino {name} no responde ({string.Join(" ", problems)}): no se preparó ninguno, para no crear dos repositorios distintos.",
                    "Conecta el disco o la carpeta de red y repite, o quítalo del plan (tecnm backup plan set --segundo off).");
        var repo = RepoId(plan) ?? Guid.NewGuid().ToString();
        var ok = true;
        foreach (var (name, path) in new[] { ("principal", plan.Destinos.Principal), ("segundo", plan.Destinos.Segundo) })
        {
            if (path is null) continue;
            if (BackupDestination.ReadRepoId(path) == repo) { Ui.Ok($"{name}: {path} ya es un destino de este sistema."); continue; }
            try
            {
                BackupDestination.Init(path, repo);
                Ui.Ok($"{name}: {path} listo.");
            }
            catch (CliException e)
            {
                ok = false;
                Ui.Error($"{name}: {e.Message}");
                if (e.Hint is not null) Ui.Info($"  → {e.Hint}");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                ok = false;
                Ui.Error($"{name}: no se pudo preparar {path}: {e.Message}");
            }
        }
        return ok;
    }

    /// <summary>
    /// Fija o suelta un punto en cada destino donde esté, con el candado de cada uno (la retención no borra los
    /// fijados). La sincronización lleva el FIJADO al segundo.
    /// </summary>
    public bool PinPoint(string id, bool pinned)
    {
        var plan = LoadBackupPlan();
        var where = OpenDestinations(plan).Where(x => x.Dest.PointIds().Contains(id)).ToList();
        if (where.Count == 0)
            throw new CliException(ExitCodes.Usage, "BACKUP_NOT_FOUND", $"No existe el punto «{id}».", "tecnm backup list");
        foreach (var (name, dest) in where)
        {
            try
            {
                using var _ = dest.Lock(TimeSpan.FromSeconds(30));
                dest.Pin(id, pinned);
            }
            catch (BackupBusyException e)
            {
                throw new CliException(ExitCodes.NotReady, "BACKUP_BUSY", $"{e.Message} No se cambió el punto en {name}.", "Espera a que termine el otro respaldo y repite.");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new CliException(ExitCodes.Failed, "OPERATION_FAILED", $"No se pudo {(pinned ? "fijar" : "soltar")} el punto en {name}: {e.Message}");
            }
        }
        Ui.Ok($"Punto {id} {(pinned ? "fijado" : "suelto")} en {string.Join(" y ", where.Select(x => x.Name))}.");
        if (plan.Destinos.Segundo is not null && where.All(x => x.Name != "segundo"))
            Ui.Info("El segundo destino todavía no tiene este punto (o no responde): se copiará al segundo en la próxima sincronización.");
        return true;
    }

    /// <summary>¿Fijado en algún destino?</summary>
    internal bool IsPinned(string id) => OpenDestinations(ReadBackupPlan()).Any(x => x.Dest.PointIds().Contains(id) && x.Dest.IsPinned(id));

    /// <summary>Restauración de prueba del punto más reciente, ahora (contenedor temporal; producción no se toca).</summary>
    public bool TestRestore()
    {
        Ui.Title("Prueba de restauración");
        Ready();
        return new BackupRunner(this, LoadBackupPlan()).RunTestRestore(DateTimeOffset.Now) == ExitCodes.Ok;
    }
}
