using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TecnmCli.Backups;

internal record Schedule(TimeOnly Hora, IReadOnlySet<DayOfWeek> Dias);
internal record WeeklySlot(DayOfWeek Dia, TimeOnly Hora);
internal record RetentionPolicy(int HorasTodo, int Diarios, int Semanales, int Mensuales);
internal record Destinations(string Principal, string? Segundo, int AvisarCopiaAtrasadaDias);
internal record ResourcePolicy(string Prioridad, int CpuUmbralPct, int PosponerMaxMin);

/// <summary>
/// Respaldo continuo: Dias = a cuánto atrás se puede volver a cualquier minuto; TopeMb = máximo en espera junto a la base;
/// Minutos = cada cuánto se guardan los cambios; Completo = día del completo; Diferencial = noches con diferencial
/// (vacío: ninguna; se avanza más WAL al restaurar). La hora de ambos es la del punto nocturno.
/// </summary>
internal record ContinuousPolicy(bool Activo, int Dias, int TopeMb, int Minutos, DayOfWeek Completo, IReadOnlySet<DayOfWeek> Diferencial)
{
    /// <summary>Divisores de una hora: son los que crontab y el Programador de tareas repiten sin desfase.</summary>
    public static readonly int[] MinutosValidos = [1, 2, 5, 10, 15, 30, 60];
}

internal enum BackupJob { Point, Sync, Verify, TestRestore, Collect }

internal record BackupState(DateTimeOffset? LastPointAttempt, DateTimeOffset? LastVerify, DateTimeOffset? LastTestRestore, bool SyncPending);

/// <summary>Plan editable (database/respaldos.json) y cálculo de lo que toca ahora.</summary>
internal record BackupPlan(
    bool Activo, Schedule Nocturno, IReadOnlyList<TimeOnly> PuntosExtra, RetentionPolicy Retencion,
    Destinations Destinos, WeeklySlot VerificacionCompleta, WeeklySlot PruebaRestauracion, ResourcePolicy Recursos,
    ContinuousPolicy Continuo)
{
    internal const string Letters = "LMXJVSD";
    internal static readonly DayOfWeek[] DayOrder =
        [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday];

    public static BackupPlan Default { get; } = new(
        true,
        new Schedule(new TimeOnly(2, 0), DayOrder.ToHashSet()),
        [],
        new RetentionPolicy(48, 7, 4, 6),
        new Destinations("database/backups", null, 2),
        new WeeklySlot(DayOfWeek.Sunday, new TimeOnly(4, 0)),
        new WeeklySlot(DayOfWeek.Sunday, new TimeOnly(4, 30)),
        new ResourcePolicy("baja", 70, 60),
        new ContinuousPolicy(false, 7, 5120, 5, DayOfWeek.Sunday, DayOrder.ToHashSet()));

    // ---- JSON ----

    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };

    public string ToJson()
    {
        static string T(TimeOnly t) => t.ToString("HH:mm", CultureInfo.InvariantCulture);
        static string D(DayOfWeek d) => Letters[Array.IndexOf(DayOrder, d)].ToString();
        var node = new JsonObject
        {
            ["activo"] = Activo,
            ["nocturno"] = new JsonObject
            {
                ["hora"] = T(Nocturno.Hora),
                ["dias"] = new JsonArray(DayOrder.Where(Nocturno.Dias.Contains).Select(d => (JsonNode)D(d)).ToArray()),
            },
            ["puntosExtra"] = new JsonArray(PuntosExtra.Select(t => (JsonNode)T(t)).ToArray()),
            ["retencion"] = new JsonObject
            {
                ["horasTodo"] = Retencion.HorasTodo, ["diarios"] = Retencion.Diarios,
                ["semanales"] = Retencion.Semanales, ["mensuales"] = Retencion.Mensuales,
            },
            ["destinos"] = new JsonObject
            {
                ["principal"] = Destinos.Principal, ["segundo"] = Destinos.Segundo,
                ["avisarCopiaAtrasadaDias"] = Destinos.AvisarCopiaAtrasadaDias,
            },
            ["verificacionCompleta"] = new JsonObject { ["dia"] = D(VerificacionCompleta.Dia), ["hora"] = T(VerificacionCompleta.Hora) },
            ["pruebaRestauracion"] = new JsonObject { ["dia"] = D(PruebaRestauracion.Dia), ["hora"] = T(PruebaRestauracion.Hora) },
            ["recursos"] = new JsonObject
            {
                ["prioridad"] = Recursos.Prioridad, ["cpuUmbralPct"] = Recursos.CpuUmbralPct, ["posponerMaxMin"] = Recursos.PosponerMaxMin,
            },
            ["continuo"] = new JsonObject
            {
                ["activo"] = Continuo.Activo, ["minutos"] = Continuo.Minutos, ["dias"] = Continuo.Dias, ["topeMb"] = Continuo.TopeMb,
                ["completo"] = D(Continuo.Completo),
                ["diferencial"] = new JsonArray(DayOrder.Where(Continuo.Diferencial.Contains).Select(d => (JsonNode)D(d)).ToArray()),
            },
        };
        return node.ToJsonString(Pretty);
    }

    public void Save(string path) => AtomicFiles.WriteTextAtomic(path, ToJson());

    public static BackupPlan FromJson(string json)
    {
        JsonObject root;
        try { root = JsonNode.Parse(json) as JsonObject ?? throw Bad("(raíz)", "debe ser un objeto"); }
        catch (JsonException e) { throw Bad("(raíz)", e.Message); }

        var d = Default;
        var plan = new BackupPlan(
            Opt(root, "activo", d.Activo, n => n.GetValue<bool>()),
            Section(root, "nocturno", d.Nocturno, o => new Schedule(
                Opt(o, "hora", d.Nocturno.Hora, n => ParseTime(n, "nocturno.hora"), "nocturno.hora"),
                Opt(o, "dias", d.Nocturno.Dias, n => n.AsArray().Select(x => ParseDay(x!, "nocturno.dias")).ToHashSet(), "nocturno.dias"))),
            Opt(root, "puntosExtra", d.PuntosExtra, n => n.AsArray().Select(x => ParseTime(x!, "puntosExtra")).ToList()),
            Section(root, "retencion", d.Retencion, o => new RetentionPolicy(
                Opt(o, "horasTodo", d.Retencion.HorasTodo, n => n.GetValue<int>(), "retencion.horasTodo"),
                Opt(o, "diarios", d.Retencion.Diarios, n => n.GetValue<int>(), "retencion.diarios"),
                Opt(o, "semanales", d.Retencion.Semanales, n => n.GetValue<int>(), "retencion.semanales"),
                Opt(o, "mensuales", d.Retencion.Mensuales, n => n.GetValue<int>(), "retencion.mensuales"))),
            Section(root, "destinos", d.Destinos, o => new Destinations(
                Opt(o, "principal", d.Destinos.Principal, n => n.GetValue<string>(), "destinos.principal"),
                o.ContainsKey("segundo") ? Wrap("destinos.segundo", () => o["segundo"]?.GetValue<string>()) : null,
                Opt(o, "avisarCopiaAtrasadaDias", d.Destinos.AvisarCopiaAtrasadaDias, n => n.GetValue<int>(), "destinos.avisarCopiaAtrasadaDias"))),
            Slot(root, "verificacionCompleta", d.VerificacionCompleta),
            Slot(root, "pruebaRestauracion", d.PruebaRestauracion),
            Section(root, "recursos", d.Recursos, o => new ResourcePolicy(
                Opt(o, "prioridad", d.Recursos.Prioridad, n => n.GetValue<string>(), "recursos.prioridad"),
                Opt(o, "cpuUmbralPct", d.Recursos.CpuUmbralPct, n => n.GetValue<int>(), "recursos.cpuUmbralPct"),
                Opt(o, "posponerMaxMin", d.Recursos.PosponerMaxMin, n => n.GetValue<int>(), "recursos.posponerMaxMin"))),
            Section(root, "continuo", d.Continuo, o => new ContinuousPolicy(
                Opt(o, "activo", d.Continuo.Activo, n => n.GetValue<bool>(), "continuo.activo"),
                Opt(o, "dias", d.Continuo.Dias, n => n.GetValue<int>(), "continuo.dias"),
                Opt(o, "topeMb", d.Continuo.TopeMb, n => n.GetValue<int>(), "continuo.topeMb"),
                Opt(o, "minutos", d.Continuo.Minutos, n => n.GetValue<int>(), "continuo.minutos"),
                Opt(o, "completo", d.Continuo.Completo, n => ParseDay(n, "continuo.completo"), "continuo.completo"),
                Opt(o, "diferencial", d.Continuo.Diferencial, n => n.AsArray().Select(x => ParseDay(x!, "continuo.diferencial")).ToHashSet(), "continuo.diferencial"))));
        if (plan.Validate() is { Count: > 0 } errors) throw Bad("(validación)", string.Join(" ", errors));
        return plan;
    }

    public static BackupPlan Load(string path) => File.Exists(path) ? FromJson(File.ReadAllText(path)) : Default;

    private static CliException Bad(string field, string why) =>
        new(ExitCodes.Usage, "BACKUP_PLAN_INVALID", $"Plan de respaldos inválido en '{field}': {why}", "Corrige database/respaldos.json a mano (o bórralo para volver al plan por omisión; tecnm backup plan set y el panel vuelven a crearlo).");

    private static T Wrap<T>(string field, Func<T> f)
    {
        try { return f(); }
        catch (CliException) { throw; }
        catch (Exception e) when (e is FormatException or InvalidOperationException or JsonException or ArgumentException or OverflowException)
        { throw Bad(field, "valor no válido"); }
    }

    private static T Opt<T>(JsonObject o, string key, T fallback, Func<JsonNode, T> parse, string? field = null) =>
        o[key] is { } n ? Wrap(field ?? key, () => parse(n)) : fallback;

    private static T Section<T>(JsonObject root, string key, T fallback, Func<JsonObject, T> parse) =>
        root[key] is null ? fallback : parse(root[key] as JsonObject ?? throw Bad(key, "debe ser un objeto"));

    private static WeeklySlot Slot(JsonObject root, string key, WeeklySlot d) => Section(root, key, d, o => new WeeklySlot(
        Opt(o, "dia", d.Dia, n => ParseDay(n, key + ".dia"), key + ".dia"),
        Opt(o, "hora", d.Hora, n => ParseTime(n, key + ".hora"), key + ".hora")));

    private static TimeOnly ParseTime(JsonNode n, string field) =>
        TimeOnly.TryParseExact(n.GetValue<string>(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)
            ? t : throw Bad(field, "hora fuera de rango o con formato distinto de HH:mm");

    private static DayOfWeek ParseDay(JsonNode n, string field)
    {
        var s = n.GetValue<string>();
        return s.Length == 1 && Letters.IndexOf(s[0]) is var i and >= 0 ? DayOrder[i] : throw Bad(field, $"día '{s}' no válido (use L M X J V S D)");
    }

    public IReadOnlyList<string> Validate()
    {
        var e = new List<string>();
        if (Nocturno.Dias.Count == 0) e.Add("El respaldo nocturno necesita al menos un día.");
        if (Retencion.HorasTodo < 1 || Retencion.Diarios < 1 || Retencion.Semanales < 1 || Retencion.Mensuales < 1)
            e.Add("Cada valor de retención debe ser al menos 1.");
        if (Recursos.CpuUmbralPct is < 10 or > 100) e.Add("El umbral de CPU debe estar entre 10 y 100.");
        if (Recursos.PosponerMaxMin < 0) e.Add("El tiempo máximo de posposición no puede ser negativo.");
        if (Recursos.Prioridad is not ("baja" or "normal" or "sin-limite")) e.Add("La prioridad debe ser baja, normal o sin-limite.");
        if (string.IsNullOrWhiteSpace(Destinos.Principal)) e.Add("Falta el destino principal.");
        if (Destinos.Segundo is { } s && string.Equals(NormalizePath(s), NormalizePath(Destinos.Principal), StringComparison.OrdinalIgnoreCase))
            e.Add("El segundo destino no puede ser igual al principal.");
        if (Destinos.AvisarCopiaAtrasadaDias < 1) e.Add("El aviso de copia atrasada debe ser de al menos 1 día.");
        if (Continuo.Dias is < 1 or > 60) e.Add("El respaldo continuo debe conservar entre 1 y 60 días.");
        if (Continuo.TopeMb < 512) e.Add("El tope en espera del respaldo continuo debe ser de al menos 512 MB.");
        if (!ContinuousPolicy.MinutosValidos.Contains(Continuo.Minutos))
            e.Add($"El respaldo continuo corre cada {string.Join(", ", ContinuousPolicy.MinutosValidos)} minutos; {Continuo.Minutos} no es válido.");
        return e;
    }

    private static string NormalizePath(string p) => p.Trim().Replace('\\', '/').TrimEnd('/');

    // ---- Qué toca ahora ----

    public static IReadOnlyList<BackupJob> Due(BackupPlan p, BackupState s, DateTimeOffset now) => Due(p, s, now, TimeZoneInfo.Local);

    internal static IReadOnlyList<BackupJob> Due(BackupPlan p, BackupState s, DateTimeOffset now, TimeZoneInfo tz)
    {
        var jobs = new List<BackupJob>();
        if (!p.Activo) return jobs;

        var all = DayOrder.ToHashSet();
        var pointDue = p.PuntosExtra.Select(t => (Hora: t, Dias: (IReadOnlySet<DayOfWeek>)all)).Append((p.Nocturno.Hora, p.Nocturno.Dias))
            .Any(x => LastSlot(x.Hora, x.Dias, now, tz) is { } at && (s.LastPointAttempt is null || at > s.LastPointAttempt));
        if (pointDue) { jobs.Add(BackupJob.Point); jobs.Add(BackupJob.Collect); } // el runner omite Collect si el punto no quedó hecho
        if (p.Destinos.Segundo is not null && s.SyncPending) jobs.Add(BackupJob.Sync);
        if (WeeklyDue(p.VerificacionCompleta, s.LastVerify, now, tz)) jobs.Add(BackupJob.Verify);
        if (WeeklyDue(p.PruebaRestauracion, s.LastTestRestore, now, tz)) jobs.Add(BackupJob.TestRestore);
        return jobs;
    }

    private static bool WeeklyDue(WeeklySlot w, DateTimeOffset? last, DateTimeOffset now, TimeZoneInfo tz) =>
        LastSlot(w.Hora, new HashSet<DayOfWeek> { w.Dia }, now, tz) is { } at && (last is null || at > last);

    /// <summary>Último instante programado ≤ now (null si no hay en los últimos 8 días).</summary>
    internal static DateTimeOffset? LastSlot(TimeOnly time, IReadOnlySet<DayOfWeek> days, DateTimeOffset now, TimeZoneInfo tz)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, tz).DateTime);
        for (var back = 0; back <= 8; back++)
        {
            var date = today.AddDays(-back);
            if (!days.Contains(date.DayOfWeek)) continue;
            var at = SlotInstant(date, time, tz);
            if (at <= now) return at;
        }
        return null;
    }

    private static DateTimeOffset SlotInstant(DateOnly date, TimeOnly time, TimeZoneInfo tz)
    {
        var local = date.ToDateTime(time, DateTimeKind.Unspecified);
        TimeSpan offset;
        if (tz.IsInvalidTime(local)) offset = tz.GetUtcOffset(local.AddDays(-1)); // hora saltada: corre en el primer instante válido
        else if (tz.IsAmbiguousTime(local)) offset = tz.GetAmbiguousTimeOffsets(local).Max(); // hora repetida: la primera vez
        else offset = tz.GetUtcOffset(local);
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }
}
