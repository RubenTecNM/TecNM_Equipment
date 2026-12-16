using System.Globalization;
using TecnmCli.Backups;

namespace TecnmCli.Tui;

/// <summary>Bytes que ocupan los puntos de un destino y espacio libre de su unidad (-1 si no se pudo leer).</summary>
internal sealed record SpaceInfo(long Used, long Free);

/// <summary>
/// Estado de los destinos para el resumen. SecondAvailable null = no se consultó (tablero de estado) o no hay segundo.
/// Principal/Second null = no se midió.
/// </summary>
internal sealed record DestinationsStatus(bool PrincipalAvailable, bool? SecondAvailable, IReadOnlyList<string> DamagedPoints,
    SpaceInfo? Principal, SpaceInfo? Second);

/// <summary>
/// Panel de respaldos (opción P del menú): resumen con avisos arriba y el plan editable con listas de selección.
/// Cada cambio pasa por Deployment.SaveBackupPlan, la misma validación que "tecnm backup plan set".
/// </summary>
internal static class BackupPanel
{
    private static readonly string[] DayShort = ["lun", "mar", "mié", "jue", "vie", "sáb", "dom"];
    private static readonly string[] DayLong = ["lunes", "martes", "miércoles", "jueves", "viernes", "sábado", "domingo"];

    // ---------------------------------------------------------------- resumen

    /// <summary>Último punto, segundo destino, última prueba, próximos, semana y espacio; después, los avisos (Tone.Warning).</summary>
    public static IReadOnlyList<Note> Summary(BackupPlan p, IReadOnlyList<HistoryEntry> h, DestinationsStatus s, DateTimeOffset now)
    {
        var notes = new List<Note>();
        var warnings = new List<Note>();
        void Warn(string text) => warnings.Add(new Note(text, Tone.Warning));
        HistoryEntry? Last(Func<HistoryEntry, bool> f) => h.Where(f).OrderBy(e => e.At).LastOrDefault();

        var point = Last(e => e.Job == "punto" && e.Outcome == "hecho");
        var checkedAt = Last(e => e.Job == "punto" && e.Outcome is "hecho" or "sin-cambios");
        var lastAttempt = Last(e => e.Job is "punto" or "corrida" && e.Outcome is "hecho" or "sin-cambios" or "error");
        var test = Last(e => e.Job == "test-restore" && e.Outcome is "hecho" or "error");
        var sync = Last(e => e.Job == "sync" && e.Outcome is "hecho" or "sin-cambios");
        var gc = Last(e => e.Job == "gc");
        var verify = Last(e => e.Job is "verify" or "verify-completa" && e.Outcome is "hecho" or "dañado");

        notes.Add(point is null ? new Note("Último punto: ninguno")
            : new Note($"Último punto: {When(point.At, now)} ✓" + (point.Bytes is { } b ? $" · +{BackupDashboard.Size(b)}" : "")));

        if (p.Destinos.Segundo is { } segundo)
        {
            var pendingSince = h.Where(e => e.Job == "punto" && e.Outcome == "hecho" && (sync is null || e.At > sync.At)).OrderBy(e => e.At).FirstOrDefault();
            var state = pendingSince is null ? "al día" : $"copia pendiente desde {When(pendingSince.At, now)}";
            notes.Add(s.SecondAvailable == false
                ? new Note($"Segundo destino: {segundo} desconectado · {state}", Tone.Warning)
                : new Note($"Segundo destino: {segundo} · {state}"));
            // Desconectado o no, lo que importa es cuánto lleva sin copiarse lo nuevo.
            if (pendingSince is not null && now - pendingSince.At > TimeSpan.FromDays(p.Destinos.AvisarCopiaAtrasadaDias))
                Warn($"Copia atrasada al segundo destino: hay puntos sin copiar desde {When(pendingSince.At, now)} (aviso a los {p.Destinos.AvisarCopiaAtrasadaDias} días).");
        }
        else notes.Add(new Note("Segundo destino: ninguno · copia los respaldos también fuera del servidor (opción 4)", Tone.Muted));

        notes.Add(test is null ? new Note("Última prueba: nunca")
            : new Note($"Última prueba: {When(test.At, now)} {(test.Outcome == "hecho" ? "✓" : "✗")}"));

        notes.Add(p.Activo ? new Note($"Próximo: {Next(p, now)}") : new Note("Próximo: respaldos en pausa (opción D para reanudar)", Tone.Warning));

        var week = h.Where(e => e.At > now - TimeSpan.FromDays(7)).ToList();
        var weekPoints = week.Where(e => e.Job == "punto" && e.Outcome == "hecho").ToList();
        notes.Add(new Note(string.Create(CultureInfo.InvariantCulture,
            $"Esta semana: {weekPoints.Count} puntos · {week.Count(e => e.Job == "punto" && e.Outcome == "sin-cambios")} sin cambios"
            + $" · CPU {week.Sum(e => e.CpuSeconds ?? 0):0} s · +{BackupDashboard.Size(weekPoints.Sum(e => e.Bytes ?? 0))}")));

        if (s.Principal is not null || s.Second is not null || s.SecondAvailable == false)
        {
            static string Space(SpaceInfo x) => $"{BackupDashboard.Size(x.Used)} (libre {(x.Free < 0 ? "?" : BackupDashboard.Size(x.Free))})";
            var parts = new List<string> { s.Principal is { } pr ? $"principal {Space(pr)}" : "principal no disponible" };
            if (p.Destinos.Segundo is not null) parts.Add(s.Second is { } se ? $"segundo {Space(se)}" : "segundo desconectado");
            notes.Add(new Note($"Espacio: {string.Join(" · ", parts)}"));
        }

        if (p.Activo && (checkedAt is null || now - checkedAt.At > BackupSchedule.MaxAge))
            Warn($"Sin punto en más de 26 h{(checkedAt is null ? "" : $" (último: {When(checkedAt.At, now)})")}: revisa que Docker y la tarea horaria estén encendidos, o respalda ahora.");
        if (lastAttempt is { Outcome: "error" })
            Warn($"El último respaldo falló ({When(lastAttempt.At, now)}): {lastAttempt.Detail ?? "sin detalle"}");
        if (test is { Outcome: "error" })
            Warn($"Prueba de restauración fallida ({When(test.At, now)}): {test.Detail ?? "sin detalle"}");
        else if (test is not null && now - test.At > TimeSpan.FromDays(14))
            Warn($"Prueba de restauración vieja: la última fue {When(test.At, now)} (más de 14 días).");
        else if (test is null && h.Any(e => e.Job == "punto" && e.Outcome == "hecho" && now - e.At > TimeSpan.FromDays(14)))
            Warn("Prueba de restauración: nunca se ha hecho.");
        if (s.DamagedPoints.Count > 0) Warn($"Puntos dañados: {string.Join(", ", s.DamagedPoints)}. Verifica para repararlos desde el otro destino.");
        if (verify is { Outcome: "dañado" }) Warn($"La verificación de {When(verify.At, now)} halló daño: {verify.Detail ?? "sin detalle"}");
        if (gc is { Outcome: "error" }) Warn($"Limpieza sin terminar ({When(gc.At, now)}): {gc.Detail ?? "sin detalle"}");

        return [.. notes, .. warnings];
    }

    /// <summary>Línea y avisos del respaldo continuo; vacío si está apagado. Solo usa el último estado guardado, no lee las cadenas.</summary>
    public static IReadOnlyList<Note> ContinuousNotes(BackupPlan p, ContinuousState? s, IReadOnlyList<HistoryEntry> h, DateTimeOffset now)
    {
        if (!p.Continuo.Activo) return [];
        var notes = new List<Note>();
        if (s?.Hasta is { } until) notes.Add(new Note($"Continuo: guardado hasta {When(until, now)}" + (s.SegundoPendiente is { } why ? $" · segundo pendiente: {why}" : "")));
        if (ContinuousLate(p, s, now))
            notes.Add(new Note($"Respaldo continuo atrasado: {(s?.Hasta is { } last ? $"lo último guardado es de {When(last, now)}" : "todavía no guarda nada")}"
                + (s is { Ok: false, Detalle: { } detail } ? $" ({detail})" : "") + ".", Tone.Warning));
        else if (s is { Ok: false }) notes.Add(new Note($"Respaldo continuo con problema: {s.Detalle}", Tone.Warning));
        var log = h.Where(e => e.Job == "continuo").OrderBy(e => e.At).ToList();
        if (log.LastOrDefault(e => e.Outcome == "error" && e.Detail?.StartsWith("cadena ", StringComparison.Ordinal) == true) is { } cut && now - cut.At < TimeSpan.FromDays(1))
            notes.Add(new Note($"Hubo un hueco en el respaldo continuo ({When(cut.At, now)}): {cut.Detail}", Tone.Warning));
        if (log.LastOrDefault(e => e.Detail?.StartsWith("prueba ", StringComparison.Ordinal) == true) is { Outcome: "error" } test)
            notes.Add(new Note($"Falló la {test.Detail}", Tone.Warning));
        return notes;
    }

    // Dos ciclos perdidos y un margen: un reinicio o un completo largo no alarman.
    private static bool ContinuousLate(BackupPlan p, ContinuousState? s, DateTimeOffset now) =>
        s?.Hasta is not { } until || now - until > TimeSpan.FromMinutes(Math.Max(15, 2 * p.Continuo.Minutos + 5));

    /// <summary>"todos los días 03:00 · próximo: mañana 03:00" para el tablero y "tecnm status".</summary>
    public static BackupLine PlanLine(BackupPlan p, DateTimeOffset now)
    {
        if (!p.Activo) return new(false, true, "en pausa (opción P)");
        var extra = p.PuntosExtra.Count == 0 ? "" : $" y a diario {string.Join(", ", p.PuntosExtra.Select(Hour))}";
        return new(true, false, $"{Days(p.Nocturno.Dias)} {Hour(p.Nocturno.Hora)}{extra} · próximo: {NextPoint(p, now)}");
    }

    /// <summary>"cada 10 min · último: hoy 18:40"; el porqué de un atraso va en los avisos (ContinuousNotes).</summary>
    public static BackupLine ContinuousLine(BackupPlan p, ContinuousState? s, DateTimeOffset now)
    {
        if (!p.Continuo.Activo) return new(false, false, "apagado (opción P)");
        var late = ContinuousLate(p, s, now);
        return new(true, late || s is { Ok: false }, $"cada {p.Continuo.Minutos} min · último: {(s?.Hasta is { } until ? When(until, now) : "ninguno")}"
            + (late ? " · atrasado" : s is { Ok: false } ? " · con error" : ""));
    }

    public static IReadOnlyList<string> ContinuousLines(ContinuousInfo c, DateTimeOffset now)
    {
        List<string> lines =
        [
            $"Respaldo continuo: {(c.Activo ? $"encendido, cada {c.Minutos} min" : "apagado")}" + (c.Activo && !c.Programado ? " (falta la tarea programada: enciéndelo otra vez)" : ""),
            $"Conserva: {c.Dias} días · ocupa {BackupDashboard.Size(c.Bytes)}",
            "Se puede volver a: " + (c.Ventanas.Count == 0 ? "nada todavía" : string.Join("; ", c.Ventanas.Select(w => $"{When(w.Desde, now)} … {When(w.Hasta, now)}"))),
        ];
        lines.Insert(1, $"Completo: {c.Completo} · diferencial: {(c.Diferencial.Length == 0 ? "ninguno" : c.Diferencial)} (a la hora del punto nocturno)");
        if (c.Ultimo is { Ok: false } bad) lines.Add($"Último ciclo con error ({When(bad.At, now)}): {bad.Detalle}");
        if (c.Ultimo?.SegundoPendiente is { } why) lines.Add($"Segundo destino pendiente: {why}");
        return lines;
    }

    /// <summary>"hoy 02:00", "ayer 02:00", "mañana 02:00", "lun 02:00" (a menos de una semana) o la fecha completa.</summary>
    internal static string When(DateTimeOffset at, DateTimeOffset now)
    {
        var (local, today) = (at.ToLocalTime().DateTime, now.ToLocalTime().Date);
        var hour = local.ToString("HH:mm", CultureInfo.InvariantCulture);
        return (local.Date - today).Days switch
        {
            0 => $"hoy {hour}",
            -1 => $"ayer {hour}",
            1 => $"mañana {hour}",
            >= -6 and <= 6 => $"{DayShort[Array.IndexOf(BackupPlan.DayOrder, local.DayOfWeek)]} {hour}",
            _ => local.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
        };
    }

    private static DateTime? NextAt(TimeOnly t, IEnumerable<DayOfWeek> days, DateTimeOffset now)
    {
        var local = now.ToLocalTime().DateTime;
        return Enumerable.Range(0, 8).Select(i => local.Date.AddDays(i) + t.ToTimeSpan())
            .Where(x => days.Contains(x.DayOfWeek) && x > local).Cast<DateTime?>().FirstOrDefault();
    }

    private static string WhenOrDash(DateTime? x, DateTimeOffset now) => x is { } v ? When(new DateTimeOffset(v), now) : "—";

    private static string NextPoint(BackupPlan p, DateTimeOffset now) =>
        WhenOrDash(p.PuntosExtra.Select(t => NextAt(t, BackupPlan.DayOrder, now)).Append(NextAt(p.Nocturno.Hora, p.Nocturno.Dias, now)).Min(), now);

    private static string Next(BackupPlan p, DateTimeOffset now) =>
        $"{NextPoint(p, now)} · verificación {WhenOrDash(NextAt(p.VerificacionCompleta.Hora, [p.VerificacionCompleta.Dia], now), now)}"
            + $" · prueba {WhenOrDash(NextAt(p.PruebaRestauracion.Hora, [p.PruebaRestauracion.Dia], now), now)}";

    private static string Hour(TimeOnly t) => t.ToString("HH:mm", CultureInfo.InvariantCulture);

    private static string Days(IReadOnlySet<DayOfWeek> days) =>
        days.Count == 7 ? "todos los días" : string.Join(' ', BackupPlan.DayOrder.Where(days.Contains).Select(d => BackupPlan.Letters[Array.IndexOf(BackupPlan.DayOrder, d)]));

    private static string Slot(WeeklySlot w) => $"{DayShort[Array.IndexOf(BackupPlan.DayOrder, w.Dia)]} {Hour(w.Hora)}";

    // ---------------------------------------------------------------- panel

    public static void Run(Deployment d)
    {
        if (d.IsInstalled && !d.BackupScheduled())
        {
            Ui.Warn("La tarea horaria de respaldo no está programada: sin ella el plan no se cumple.");
            if (Ui.Confirm("¿Programarla ahora?")) Try(() => d.ScheduleBackup());
        }

        while (true)
        {
            BackupPlan plan;
            try { plan = d.LoadSavedPlan(); }
            catch (CliException e)
            {
                Ui.Error(e.Message);
                // Los destinos que se puedan leer del archivo dañado se conservan; el resto vuelve al recomendado.
                var kept = SalvageDestinations(d.PlanPath);
                var recommended = BackupPlan.Default with { Destinos = kept };
                if (!Ui.Confirm($"¿Reemplazarlo por el plan recomendado? Se conservan los destinos principal {kept.Principal} y segundo {kept.Segundo ?? "ninguno"}; "
                    + "horarios, retención y recursos vuelven a los valores por omisión, y el respaldo continuo queda apagado.", danger: true)) return;
                Save(d, recommended);
                Ui.Pause();
                continue;
            }

            var resolved = d.LoadBackupPlan();
            var summary = ProgressDisplay.Busy("Leyendo los respaldos…", () =>
            {
                var h = d.BackupHistoryEntries(touchSecond: true, resolved);
                return Summary(resolved, h, d.BackupDestinationsStatus(resolved, full: true), DateTimeOffset.Now)
                    .Concat(ContinuousNotes(resolved, d.ContinuousLast(resolved), h, DateTimeOffset.Now)).ToList();
            });
            var r = plan.Retencion;
            MenuItem[] items =
            [
                new("1", "Horario nocturno", "Plan", "backup plan set --hora HH:MM --dias L,M,X", $"{Hour(plan.Nocturno.Hora)} · {Days(plan.Nocturno.Dias)}"),
                new("2", "Puntos extra", "Plan", "backup plan set --extra HH:MM,…",
                    plan.PuntosExtra.Count == 0 ? "ninguno" : string.Join(", ", plan.PuntosExtra.Select(Hour))),
                new("3", "Retención", "Plan", "backup plan set --diarios N --semanales N --mensuales N",
                    $"{r.HorasTodo} h todo · {r.Diarios} diarios · {r.Semanales} semanales · {r.Mensuales} mensuales"),
                new("4", "Destinos", "Plan", "backup plan set --principal RUTA --segundo RUTA|off",
                    $"principal {plan.Destinos.Principal} · segundo {plan.Destinos.Segundo ?? "ninguno"}"),
                new("5", "Verificación y prueba", "Plan", null, $"{Slot(plan.VerificacionCompleta)} / {Slot(plan.PruebaRestauracion)}"),
                new("6", "Recursos", "Plan", "backup plan set --prioridad baja|normal|sin-limite --cpu N --posponer N",
                    $"prioridad {plan.Recursos.Prioridad} · CPU {plan.Recursos.CpuUmbralPct} % · posponer hasta {plan.Recursos.PosponerMaxMin} min"),
                new("C", "Respaldo continuo", "Plan", "backup continuo on|off|set",
                    plan.Continuo.Activo ? $"encendido · cada {plan.Continuo.Minutos} min · {plan.Continuo.Dias} días" : "apagado · permite volver a un minuto exacto"),
                new("R", "Respaldar ahora", "Acciones", "backup", "Punto ahora, copia al segundo destino y limpieza."),
                new("H", "Historial", "Acciones", null, "Cada corrida: hecho, sin cambios, pospuesto, copia pendiente o error."),
                new("T", "Restaurar", "Acciones", "restore --backup PUNTO --yes", "Reemplaza TODOS los datos por los de un punto. Antes saca uno de seguridad.", Danger: true),
                new("U", "Volver a una fecha y hora", "Acciones", "restore --hasta \"AAAA-MM-DD HH:MM\" --yes", "Con el respaldo continuo: los datos tal como estaban a esa hora.", Danger: true),
                new("V", "Verificar", "Acciones", "backup verify [--full]", "Revisa los hashes y repara desde el otro destino."),
                new("X", "Prueba de restauración", "Acciones", "backup test-restore", "Restaura el último punto en un contenedor temporal; producción no se toca."),
                new("F", "Fijar o soltar un punto", "Acciones", "backup pin|unpin PUNTO", "La limpieza nunca borra un punto fijado."),
                new("P", "Plan recomendado", "Acciones", null, "Vuelve a los horarios, retención y recursos por omisión (los destinos no cambian)."),
                new("D", plan.Activo ? "Pausar los respaldos" : "Reanudar los respaldos", "Acciones", null,
                    plan.Activo ? "La tarea horaria deja de tomar puntos hasta reanudar." : "La tarea horaria vuelve a seguir el plan.", Danger: plan.Activo),
                new("0", "Regresar", " "),
            ];
            var key = Ui.Choose("Respaldos", items, summary, "Respaldos");
            if (key is "0" or "") return;
            if (Option(key, d, plan)) Ui.Pause();
        }
    }

    /// <summary>true = la opción escribió algo en pantalla que hay que dejar leer.</summary>
    private static bool Option(string key, Deployment d, BackupPlan plan)
    {
        switch (key)
        {
            case "1":
                if (PickHour("Hora del respaldo nocturno", plan.Nocturno.Hora) is not { } hora) return false;
                if (PickDays(plan.Nocturno.Dias) is not { } dias) return false;
                return Save(d, plan with { Nocturno = new Schedule(hora, dias) });
            case "2": return Extras(d, plan);
            case "3": return Retention(d, plan);
            case "4": return Destinations(d, plan);
            case "5":
                var which = Ui.Choose("Verificación y prueba",
                [
                    new MenuItem("1", "Verificación completa", "Semanal", null, Slot(plan.VerificacionCompleta)),
                    new MenuItem("2", "Prueba de restauración", "Semanal", null, Slot(plan.PruebaRestauracion)),
                    new MenuItem("0", "Regresar", " "),
                ]);
                if (which is not ("1" or "2")) return false;
                var current = which == "1" ? plan.VerificacionCompleta : plan.PruebaRestauracion;
                if (PickDay(current.Dia) is not { } dia || PickHour("Hora", current.Hora) is not { } h) return false;
                return Save(d, which == "1" ? plan with { VerificacionCompleta = new WeeklySlot(dia, h) } : plan with { PruebaRestauracion = new WeeklySlot(dia, h) });
            case "6": return Resources(d, plan);
            case "C": return Continuous(d, plan);
            case "U": Try(() => RestoreMoment(d)); return true;
            case "R":
                Ui.Title("Respaldo");
                Try(() => new BackupRunner(d, d.LoadBackupPlan()).RunManual(force: true));
                return true;
            case "H": History(d); return true;
            case "T": Try(() => Menu.Restore(d)); return true;
            case "V":
                var full = Ui.Confirm("¿Verificación completa? Relee todos los archivos (tarda más); No = solo lo rápido.");
                Try(() => d.Verify(full));
                return true;
            case "X": Try(() => d.TestRestore()); return true;
            case "F": return Pin(d);
            case "P":
                var def = BackupPlan.Default;
                return Ui.Confirm($"Horario {Hour(def.Nocturno.Hora)} {Days(def.Nocturno.Dias)}, retención {def.Retencion.HorasTodo} h/{def.Retencion.Diarios}/{def.Retencion.Semanales}/{def.Retencion.Mensuales}, "
                        + $"verificación {Slot(def.VerificacionCompleta)}, prueba {Slot(def.PruebaRestauracion)}, prioridad {def.Recursos.Prioridad}, CPU {def.Recursos.CpuUmbralPct} %, "
                        + $"posponer hasta {def.Recursos.PosponerMaxMin} min. Los destinos y el respaldo continuo no cambian. ¿Aplicar?")
                    && Save(d, def with { Destinos = plan.Destinos, Activo = plan.Activo, Continuo = plan.Continuo });
            case "D":
                if (plan.Activo && !Ui.Confirm("Mientras estén en pausa no se toman puntos ni se copian (el respaldo continuo se apaga aparte, opción C). ¿Pausar?", danger: true)) return false;
                return Save(d, plan with { Activo = !plan.Activo });
            default: return false;
        }
    }

    private static bool Continuous(Deployment d, BackupPlan plan)
    {
        var c = plan.Continuo;
        bool Set(ContinuousPolicy policy) { Try(() => d.ContinuousSet(policy)); return true; }
        var notes = ProgressDisplay.Busy("Leyendo el respaldo continuo…", () => ContinuousLines(d.Continuous(), DateTimeOffset.Now)).Select(l => new Note(l)).ToList();
        switch (Ui.Choose("Respaldo continuo",
        [
            plan.Continuo.Activo
                ? new MenuItem("1", "Apagar", "Continuo", "backup continuo off", "Deja de guardar cambios; lo ya guardado se conserva.", Danger: true)
                : new MenuItem("1", "Encender", "Continuo", "backup continuo on", $"Guarda los cambios cada {plan.Continuo.Minutos} min. La base no se detiene aunque falle el respaldo."),
            new MenuItem("2", "Guardar un ciclo ahora", "Continuo", "backup continuo run"),
            new MenuItem("3", $"Guardar cada {c.Minutos} min", "Opciones", "backup continuo set --cada MIN", "Es lo más que se pierde si falla el disco de la base. Menos minutos: más archivos."),
            new MenuItem("4", $"Conservar {c.Dias} días", "Opciones", "backup continuo set --dias N", "Hasta cuántos días atrás se puede volver a cualquier minuto."),
            new MenuItem("5", $"Completo: {DayLong[Array.IndexOf(BackupPlan.DayOrder, c.Completo)]}", "Opciones", "backup continuo set --completo D", "Copia entera de la base, una vez por semana."),
            new MenuItem("6", $"Diferencial: {(c.Diferencial.Count == 0 ? "ninguno" : Days(c.Diferencial))}", "Opciones", "backup continuo set --diferencial L,M,X|off", "Solo lo que cambió desde el completo. Sin ellos se guarda menos, pero volver a una hora tarda más."),
            new MenuItem("7", $"Espera máxima junto a la base: {c.TopeMb / 1024.0:0.#} GB", "Opciones", "backup continuo set --tope MB", "Si el destino no está y se llena, se corta la cadena; la base no se detiene."),
            new MenuItem("0", "Regresar", " "),
        ], notes, "Continuo"))
        {
            case "1" when plan.Continuo.Activo:
                if (!Ui.Confirm("Sin respaldo continuo solo quedan los puntos (hasta un día de capturas perdidas). ¿Apagarlo?", danger: true)) return false;
                Try(() => d.ContinuousOff());
                return true;
            case "1": Try(() => d.ContinuousOn(c)); return true;
            case "2": Try(() => d.ContinuousCycle()); return true;
            case "3": return PickNumber("Guardar cada", c.Minutos, "min", ContinuousPolicy.MinutosValidos) is { } minutes && Set(c with { Minutos = minutes });
            case "4": return PickNumber("Días que se conservan", c.Dias, "días", 3, 7, 14, 30) is { } days && Set(c with { Dias = days });
            case "5": return PickDay(c.Completo) is { } full && Set(c with { Completo = full });
            case "6": return PickDays(c.Diferencial, "Noches con diferencial", allowNone: true) is { } nights && Set(c with { Diferencial = nights });
            case "7": return PickNumber("Espera máxima", c.TopeMb, "MB", 1024, 2048, 5120, 10240, 20480) is { } cap && Set(c with { TopeMb = cap });
            default: return false;
        }
    }

    private static void RestoreMoment(Deployment d)
    {
        foreach (var line in ContinuousLines(d.Continuous(), DateTimeOffset.Now)) Ui.Info(line);
        var text = Ui.Ask("Fecha y hora a la que quieres volver (AAAA-MM-DD HH:MM; Enter = cancelar)").Trim();
        if (text.Length == 0) return;
        var at = Deployment.ParseMoment(text, DateTimeOffset.Now);
        Ui.Warn($"Se reemplazarán TODOS los datos actuales por los que había el {at.ToLocalTime():yyyy-MM-dd HH:mm:ss}. Lo capturado después queda solo en un punto de seguridad.");
        if (Ui.Ask("Escribe RESTAURAR para confirmar") != "RESTAURAR") { Ui.Warn("Cancelado."); return; }
        d.RestoreTo(at);
    }

    private static bool Save(Deployment d, BackupPlan plan)
    {
        if (Try(() => d.SaveBackupPlan(plan))) Ui.Ok("Plan guardado. La tarea horaria lo sigue desde su próximo despertar.");
        return true;
    }

    /// <summary>Corre una acción; un requisito que falta o un archivo ocupado se muestra sin cerrar el panel.</summary>
    private static bool Try(Action action)
    {
        try
        {
            action();
            return true;
        }
        catch (CliException e)
        {
            Ui.Error(e.Message);
            if (e.Hint is not null) Ui.Info($"  → {e.Hint}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Ui.Error(e.Message);
        }
        return false;
    }

    // ------------------------------------------------------------- selectores

    /// <summary>24 horas en punto y "otra" (HH:mm escrita, validada). null = regresar.</summary>
    private static TimeOnly? PickHour(string title, TimeOnly current)
    {
        var items = Enumerable.Range(0, 24).Select(h => new MenuItem($"{h:00}:00", $"{h:00}:00", "Horas"))
            .Append(new MenuItem("O", "Otra hora (HH:MM)", "Otra"))
            .Append(new MenuItem("0", "Regresar", " ")).ToList();
        var key = Ui.Choose(title, items, [new Note($"Ahora: {Hour(current)}")], "Hora");
        if (key == "O")
        {
            var typed = Ui.Ask("Hora (HH:MM, de 00:00 a 23:59)", Hour(current));
            if (TimeOnly.TryParseExact(typed, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) return t;
            Ui.Error($"«{typed}» no es una hora HH:MM.");
            Ui.Pause();
            return null;
        }
        return TimeOnly.TryParseExact(key, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var chosen) ? chosen : null;
    }

    /// <summary>Casillas: cada letra marca o desmarca su día; G guarda (al menos uno). null = regresar.</summary>
    private static IReadOnlySet<DayOfWeek>? PickDays(IReadOnlySet<DayOfWeek> current, string title = "Días del respaldo nocturno", bool allowNone = false)
    {
        var days = current.ToHashSet();
        while (true)
        {
            var items = BackupPlan.DayOrder.Select((d, i) => new MenuItem(BackupPlan.Letters[i].ToString(), $"[{(days.Contains(d) ? "x" : " ")}] {DayLong[i]}", "Días"))
                .Append(new MenuItem("G", "Guardar", "Listo"))
                .Append(new MenuItem("0", "Regresar", " ")).ToList();
            var key = Ui.Choose(title, items, [new Note("Marca o desmarca con la letra del día; G para guardar.")], "Días");
            if (key == "G")
            {
                if (days.Count > 0 || allowNone) return days;
                Ui.Warn("Elige al menos un día.");
                Ui.Pause();
                continue;
            }
            if (key.Length != 1 || BackupPlan.Letters.IndexOf(key[0]) is not (>= 0 and var i)) return null;
            if (!days.Remove(BackupPlan.DayOrder[i])) days.Add(BackupPlan.DayOrder[i]);
        }
    }

    private static DayOfWeek? PickDay(DayOfWeek current)
    {
        var items = BackupPlan.DayOrder.Select((d, i) => new MenuItem(BackupPlan.Letters[i].ToString(), DayLong[i], "Día"))
            .Append(new MenuItem("0", "Regresar", " ")).ToList();
        var key = Ui.Choose("Día", items, [new Note($"Ahora: {DayLong[Array.IndexOf(BackupPlan.DayOrder, current)]}")], "Día");
        return key.Length == 1 && BackupPlan.Letters.IndexOf(key[0]) is >= 0 and var i ? BackupPlan.DayOrder[i] : null;
    }

    /// <summary>Lista de valores (más el actual); null = regresar. Ningún valor de la lista es 0 (0 es Regresar).</summary>
    private static int? PickNumber(string title, int current, string unit, params int[] options)
    {
        var items = options.Append(current).Where(n => n > 0).Distinct().Order()
            .Select(n => new MenuItem(n.ToString(CultureInfo.InvariantCulture), $"{n} {unit}", title))
            .Append(new MenuItem("0", "Regresar", " ")).ToList();
        var key = Ui.Choose(title, items, [new Note($"Ahora: {current} {unit}")], title);
        return int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 && items.Any(i => i.Key == key) ? n : null;
    }

    // ----------------------------------------------------------------- opciones

    private static bool Extras(Deployment d, BackupPlan plan)
    {
        var items = plan.PuntosExtra.Select(t => new MenuItem(Hour(t), $"Quitar {Hour(t)}", "Puntos extra (todos los días)"))
            .Append(new MenuItem("A", "Agregar una hora", "Cambios"))
            .Append(new MenuItem("0", "Regresar", " ")).ToList();
        var key = Ui.Choose("Puntos extra", items, [new Note("Puntos además del nocturno, todos los días; solo se toman si hubo cambios.")], "Puntos extra");
        if (key == "A")
            return PickHour("Hora del punto extra", new TimeOnly(14, 0)) is { } t
                && Save(d, plan with { PuntosExtra = plan.PuntosExtra.Append(t).Distinct().Order().ToList() });
        var kept = plan.PuntosExtra.Where(t => Hour(t) != key).ToList();
        return kept.Count != plan.PuntosExtra.Count && Save(d, plan with { PuntosExtra = kept });
    }

    private static bool Retention(Deployment d, BackupPlan plan)
    {
        var r = plan.Retencion;
        var key = Ui.Choose("Retención",
        [
            new MenuItem("1", $"Todo lo de las últimas {r.HorasTodo} h", "Conservar"),
            new MenuItem("2", $"{r.Diarios} diarios", "Conservar"),
            new MenuItem("3", $"{r.Semanales} semanales (el último de cada semana)", "Conservar"),
            new MenuItem("4", $"{r.Mensuales} mensuales (el último de cada mes)", "Conservar"),
            new MenuItem("0", "Regresar", " "),
        ], [new Note("Nunca se borran: el último verificado, el último probado, los fijados y los previos a restaurar o actualizar de los últimos 30 días.", Tone.Muted)], "Retención");
        RetentionPolicy? changed = key switch
        {
            "1" => PickNumber("Horas con todo", r.HorasTodo, "h", 24, 48, 72, 168) is { } n ? r with { HorasTodo = n } : null,
            "2" => PickNumber("Diarios", r.Diarios, "diarios", 3, 5, 7, 14, 30) is { } n ? r with { Diarios = n } : null,
            "3" => PickNumber("Semanales", r.Semanales, "semanales", 2, 4, 8, 12) is { } n ? r with { Semanales = n } : null,
            "4" => PickNumber("Mensuales", r.Mensuales, "mensuales", 3, 6, 12, 24) is { } n ? r with { Mensuales = n } : null,
            _ => null,
        };
        return changed is not null && Save(d, plan with { Retencion = changed });
    }

    private static bool Resources(Deployment d, BackupPlan plan)
    {
        var x = plan.Recursos;
        var key = Ui.Choose("Recursos",
        [
            new MenuItem("1", $"Prioridad: {x.Prioridad}", "Recursos"),
            new MenuItem("2", $"Posponer si la CPU pasa de {x.CpuUmbralPct} %", "Recursos"),
            new MenuItem("3", $"Posponer hasta {x.PosponerMaxMin} min", "Recursos"),
            new MenuItem("0", "Regresar", " "),
        ], [new Note("El respaldo cede la CPU a los demás sistemas del servidor.", Tone.Muted)], "Recursos");
        ResourcePolicy? changed = null;
        if (key == "1")
        {
            changed = Ui.Choose("Prioridad",
            [
                new MenuItem("B", "baja (recomendada)", "Prioridad", null, "Al mínimo (nice/ionice): no frena la API ni otros sistemas."),
                new MenuItem("N", "normal", "Prioridad"),
                new MenuItem("S", "sin límite", "Prioridad", null, "Termina antes, pero compite con la API."),
                new MenuItem("0", "Regresar", " "),
            ]) switch
            {
                "B" => x with { Prioridad = "baja" },
                "N" => x with { Prioridad = "normal" },
                "S" => x with { Prioridad = "sin-limite" },
                _ => null,
            };
        }
        else if (key == "2" && PickNumber("Umbral de CPU", x.CpuUmbralPct, "%", 50, 60, 70, 80, 90) is { } cpu) changed = x with { CpuUmbralPct = cpu };
        else if (key == "3" && PickNumber("Posponer hasta", x.PosponerMaxMin, "min", 10, 30, 60, 120) is { } min) changed = x with { PosponerMaxMin = min };
        return changed is not null && Save(d, plan with { Recursos = changed });
    }

    private static bool Destinations(Deployment d, BackupPlan plan)
    {
        // Un destino que no responde (USB con otra letra): se busca su marcador en las otras unidades y se propone.
        var resolved = d.LoadBackupPlan();
        if (Deployment.RepoId(resolved) is { } repo)
            foreach (var (name, path, other) in new[] { ("principal", resolved.Destinos.Principal, resolved.Destinos.Segundo), ("segundo", resolved.Destinos.Segundo, resolved.Destinos.Principal) })
            {
                if (path is null || BackupDestination.TryOpen(path, repo) is not null) continue;
                if (ProgressDisplay.Busy($"El destino {name} no responde; buscándolo en otras unidades…", () => DestinationCheck.FindMarker(path, repo, other)) is not { } found)
                {
                    Ui.Warn($"El destino {name} ({path}) no responde y no encontré sus respaldos en otra unidad.");
                    continue;
                }
                if (Ui.Confirm($"El destino {name} ({path}) no responde, pero sus respaldos están en {found}. ¿Usar esa ruta?"))
                    return Save(d, plan with { Destinos = name == "principal" ? plan.Destinos with { Principal = found } : plan.Destinos with { Segundo = found } });
            }

        List<MenuItem> items =
        [
            new("1", $"Principal: {plan.Destinos.Principal}", "Destinos", "backup plan set --principal RUTA"),
            new("2", $"Segundo: {plan.Destinos.Segundo ?? "ninguno"}", "Destinos", "backup plan set --segundo RUTA", "Disco externo o carpeta de red: recibe una copia de todos los puntos."),
        ];
        if (plan.Destinos.Segundo is not null) items.Add(new("Q", "Quitar el segundo destino", "Destinos", "backup plan set --segundo off", Danger: true));
        items.Add(new("A", $"Avisar si la copia lleva {plan.Destinos.AvisarCopiaAtrasadaDias} días atrasada", "Avisos"));
        items.Add(new("0", "Regresar", " "));
        var key = Ui.Choose("Destinos", items,
            [new Note(@"Carpeta local, disco externo o \\servidor\recurso\carpeta. Las unidades mapeadas (Z:) no siempre existen en la tarea programada.", Tone.Muted)], "Destinos");
        switch (key)
        {
            case "1": return AskDestination(d, "principal", plan.Destinos.Principal) is { } p && Save(d, plan with { Destinos = plan.Destinos with { Principal = p } });
            case "2": return AskDestination(d, "segundo", plan.Destinos.Segundo) is { } s && Save(d, plan with { Destinos = plan.Destinos with { Segundo = s } });
            case "Q":
                return Ui.Confirm("Sin segundo destino, si muere el disco del servidor se pierden los respaldos. ¿Quitarlo? (Lo ya copiado no se borra.)", danger: true)
                    && Save(d, plan with { Destinos = plan.Destinos with { Segundo = null } });
            case "A":
                return PickNumber("Aviso de copia atrasada", plan.Destinos.AvisarCopiaAtrasadaDias, "días", 1, 2, 3, 7) is { } n
                    && Save(d, plan with { Destinos = plan.Destinos with { AvisarCopiaAtrasadaDias = n } });
            default: return false;
        }
    }

    /// <summary>
    /// Pide la carpeta y la valida antes de devolverla: unidad mapeada (propone la UNC), recurso de red que pide
    /// usuario (ofrece guardarlo con cmdkey) y carpeta con otros archivos (propone tecnm-respaldos/). null = cancelado.
    /// </summary>
    private static string? AskDestination(Deployment d, string name, string? current)
    {
        var path = Ui.Ask($"Carpeta del destino {name} (ahora: {current ?? "ninguno"}; Enter = cancelar)").Trim();
        if (path.Length == 0) return null;
        var full = Path.GetFullPath(path, d.Root);

        if (DestinationCheck.MappedUnc(full) is { } unc)
        {
            Ui.Warn($"{full} es una unidad de red mapeada: la tarea programada (sin sesión abierta) puede no verla.");
            if (Ui.Confirm($"¿Usar la ruta UNC equivalente {unc}?")) (path, full) = (unc, unc);
        }

        // Una carpeta con otros archivos y sin marcador no se adopta: los respaldos van en una subcarpeta propia.
        bool foreign;
        try { foreign = BackupDestination.ReadRepoId(full) is null && BackupDestination.HasForeignFiles(full); }
        catch (CliException e)
        {
            Ui.Error(e.Message);
            if (e.Hint is not null) Ui.Info($"  → {e.Hint}");
            return null;
        }
        if (foreign)
        {
            var sub = Path.Combine(path, "tecnm-respaldos");
            if (!Ui.Confirm($"{full} ya tiene otros archivos. ¿Guardar los respaldos en la subcarpeta {sub}?")) return null;
            (path, full) = (sub, Path.GetFullPath(sub, d.Root));
        }

        var weekly = DestinationCheck.WeeklyBytes(d.BackupHistoryEntries(touchSecond: false), DateTimeOffset.Now);
        var problems = ProgressDisplay.Busy("Revisando la carpeta…", () => DestinationCheck.Problems(full, weekly));
        // cmdkey solo si puede faltar un permiso o una credencial, no por falta de espacio.
        if (problems.Any(x => x.Access) && OperatingSystem.IsWindows() && DestinationCheck.UncServer(full) is { } server)
        {
            foreach (var problem in problems) Ui.Warn(problem.Text);
            if (Ui.Confirm($"¿El recurso de {server} pide usuario y contraseña? Se pueden guardar en el Administrador de credenciales de Windows (cmdkey), nunca en el plan."))
            {
                var user = Ui.Ask(@"Usuario (DOMINIO\usuario o servidor\usuario)");
                if (user.Length > 0)
                {
                    Ui.Info("cmdkey pide ahora la contraseña: escríbela ahí (no pasa por tecnm).");
                    if (Shell.Stream("cmdkey", [$"/add:{server}", $"/user:{user}", "/pass"]) != 0) Ui.Warn("cmdkey no pudo guardar la credencial.");
                    problems = DestinationCheck.Problems(full, weekly);
                }
            }
        }
        if (problems.Count > 0)
        {
            foreach (var problem in problems) Ui.Error(problem.Text);
            return null;
        }
        return path;
    }

    /// <summary>Destinos de un respaldos.json que no se pudo leer como plan: los que sean texto se conservan.</summary>
    internal static Destinations SalvageDestinations(string planPath)
    {
        var d = BackupPlan.Default.Destinos;
        try
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(planPath))?["destinos"];
            static string? Text(System.Text.Json.Nodes.JsonNode? n) =>
                n is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<string>(out var t) && !string.IsNullOrWhiteSpace(t) ? t.Trim() : null;
            return d with { Principal = Text(node?["principal"]) ?? d.Principal, Segundo = Text(node?["segundo"]) };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException) { return d; }
    }

    private static void History(Deployment d)
    {
        Ui.Title("Historial de respaldos (lo más nuevo arriba)");
        var h = d.BackupHistoryEntries(touchSecond: true);
        if (h.Count == 0) { Ui.Info("Sin corridas todavía."); return; }
        var now = DateTimeOffset.Now;
        foreach (var e in Enumerable.Reverse(h).Take(60))
        {
            var mark = e.Outcome switch { "hecho" => "✓", "sin-cambios" => "–", "pospuesto" => "‖", "pendiente" or "omitido" => "!", _ => "✗" };
            var line = $"{When(e.At, now),-16} {mark} {e.Job} {e.Outcome}" + (e.Detail is null ? "" : $": {e.Detail}")
                + (e.Bytes is > 0 and var b ? $" · {BackupDashboard.Size(b)}" : "");
            if (e.Outcome is "hecho" or "sin-cambios") Ui.Info(line); else Ui.Warn(line);
        }
    }

    private static bool Pin(Deployment d)
    {
        var points = d.Backups().Where(b => b.Destino != "formato-anterior" && b.Estado == "ok").ToList();
        if (points.Count == 0) { Ui.Warn("No hay puntos que fijar."); return true; }
        var pinned = points.Where(b => d.IsPinned(b.Stamp)).Select(b => b.Stamp).ToHashSet();
        var items = points.Select((b, i) => new MenuItem((i + 1).ToString(CultureInfo.InvariantCulture),
                $"{BackupDashboard.Date(b.Stamp)}  {BackupDashboard.Size(b.Bytes)}{(pinned.Contains(b.Stamp) ? "  FIJADO" : "")}", "Puntos",
                $"backup {(pinned.Contains(b.Stamp) ? "unpin" : "pin")} {b.Stamp}"))
            .Append(new MenuItem("0", "Regresar", " ")).ToList();
        var key = Ui.Choose("Fijar o soltar un punto", items, [new Note("La limpieza nunca borra un punto fijado; suéltalo cuando ya no lo necesites.", Tone.Muted)], "Puntos");
        if (!int.TryParse(key, out var n) || n < 1 || n > points.Count) return false;
        var id = points[n - 1].Stamp;
        Try(() => d.PinPoint(id, !pinned.Contains(id)));
        return true;
    }
}
