using TecnmCli;
using TecnmCli.Backups;
using TecnmCli.Tui;

namespace TecnmInventario.Api.Tests.CliBackups;

/// <summary>Resumen y avisos del panel, "backup plan set" y la validación de destinos (solo carpetas temporales).</summary>
[Collection("AtomicFilesFault")]
public sealed class BackupPanelTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tecnm-panel-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTimeOffset Now = DateTimeOffset.Now;

    public BackupPanelTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, true);

    private string P(string name) => Path.Combine(_root, name);

    private static HistoryEntry E(TimeSpan ago, string job, string outcome, string? detail = null, long? bytes = null) =>
        new(Now - ago, job, outcome, null, detail, 1, bytes);

    private static DestinationsStatus Status(bool? second = true, params string[] damaged) =>
        new(true, second, damaged, new SpaceInfo(2_000_000, 100_000_000), second == true ? new SpaceInfo(2_000_000, 900_000_000) : null);

    private static readonly BackupPlan WithSecond = BackupPlan.Default with { Destinos = new Destinations("principal", "segundo", 2) };

    private static List<HistoryEntry> UpToDate() =>
    [
        E(TimeSpan.FromHours(3), "punto", "hecho", bytes: 300_000),
        E(TimeSpan.FromHours(2.9), "sync", "hecho"),
        E(TimeSpan.FromHours(1), "punto", "sin-cambios"),
        E(TimeSpan.FromDays(1), "test-restore", "hecho"),
    ];

    private static bool Warns(IReadOnlyList<Note> notes, string text) =>
        notes.Any(n => n.Tone == Tone.Warning && n.Text.Contains(text, StringComparison.Ordinal));

    [Fact]
    public void Summary_avisa_copia_atrasada()
    {
        List<HistoryEntry> h = [E(TimeSpan.FromDays(5), "sync", "hecho"), E(TimeSpan.FromDays(3), "punto", "hecho"),
            E(TimeSpan.FromHours(1), "punto", "sin-cambios"), E(TimeSpan.FromDays(1), "test-restore", "hecho")];
        Assert.True(Warns(BackupPanel.Summary(WithSecond, h, Status(), Now), "Copia atrasada"));
    }

    [Fact]
    public void Summary_avisa_copia_atrasada_con_el_segundo_desconectado()
    {
        List<HistoryEntry> h = [E(TimeSpan.FromDays(5), "sync", "hecho"), E(TimeSpan.FromDays(3), "punto", "hecho"),
            E(TimeSpan.FromHours(1), "punto", "sin-cambios"), E(TimeSpan.FromDays(3), "sync", "pendiente"), E(TimeSpan.FromDays(1), "test-restore", "hecho")];
        var notes = BackupPanel.Summary(WithSecond, h, Status(second: false), Now);
        Assert.True(Warns(notes, "Copia atrasada"));
        Assert.True(Warns(notes, "desconectado"));
    }

    [Fact]
    public void Summary_no_avisa_copia_si_no_hay_puntos_nuevos_que_copiar()
    {
        List<HistoryEntry> h = [E(TimeSpan.FromDays(6), "punto", "hecho"), E(TimeSpan.FromDays(5), "sync", "hecho"),
            E(TimeSpan.FromHours(1), "punto", "sin-cambios"), E(TimeSpan.FromDays(1), "test-restore", "hecho")];
        Assert.False(Warns(BackupPanel.Summary(WithSecond, h, Status(), Now), "Copia atrasada"));
    }

    [Fact]
    public void Summary_avisa_prueba_vieja()
    {
        var h = UpToDate();
        h.RemoveAll(e => e.Job == "test-restore");
        h.Add(E(TimeSpan.FromDays(20), "test-restore", "hecho"));
        Assert.True(Warns(BackupPanel.Summary(BackupPlan.Default, h, Status(null), Now), "Prueba de restauración"));
    }

    [Fact]
    public void Summary_avisa_prueba_fallida()
    {
        List<HistoryEntry> h = [.. UpToDate(), E(TimeSpan.FromHours(5), "test-restore", "error", "pg_restore falló")];
        Assert.True(Warns(BackupPanel.Summary(BackupPlan.Default, h, Status(null), Now), "Prueba de restauración"));
    }

    [Fact]
    public void Summary_avisa_sin_punto_en_26_horas()
    {
        List<HistoryEntry> h = [E(TimeSpan.FromHours(30), "punto", "hecho"), E(TimeSpan.FromDays(1), "test-restore", "hecho")];
        Assert.True(Warns(BackupPanel.Summary(BackupPlan.Default, h, Status(null), Now), "Sin punto"));
    }

    [Fact]
    public void Summary_muestra_limpieza_omitida_y_puntos_danados()
    {
        List<HistoryEntry> h = [.. UpToDate(), E(TimeSpan.FromHours(2), "gc", "error", "carpeta extraña en puntos/: copia")];
        var notes = BackupPanel.Summary(BackupPlan.Default, h, Status(null, "20261201-020000"), Now);
        Assert.True(Warns(notes, "carpeta extraña en puntos/: copia"));
        Assert.True(Warns(notes, "20261201-020000"));
    }

    [Fact]
    public void Summary_sin_avisos_con_todo_al_dia()
    {
        var notes = BackupPanel.Summary(WithSecond, UpToDate(), Status(), Now);
        Assert.DoesNotContain(notes, n => n.Tone == Tone.Warning);
        foreach (var line in new[] { "Último punto:", "Segundo destino:", "Última prueba:", "Próximo:", "Esta semana:", "Espacio:" })
            Assert.Contains(notes, n => n.Text.StartsWith(line, StringComparison.Ordinal));
        Assert.Contains(notes, n => n.Text.StartsWith("Esta semana: 1 puntos · 1 sin cambios", StringComparison.Ordinal));
    }

    // ------------------------------------------------------------ backup plan set

    [Fact]
    public void Plan_set_valida_y_guarda()
    {
        var plan = Deployment.ApplyPlanArgs(BackupPlan.Default, CliArgs.Parse(["backup", "plan", "set",
            "--hora", "03:30", "--dias", "L,x,V", "--extra", "12:00,18:00", "--diarios", "10", "--semanales", "5", "--mensuales", "12",
            "--principal", P("principal"), "--segundo", "  ", "--cpu", "80", "--posponer", "30", "--prioridad", "normal"]));
        Assert.Equal(new TimeOnly(3, 30), plan.Nocturno.Hora);
        Assert.Equal([DayOfWeek.Monday, DayOfWeek.Wednesday, DayOfWeek.Friday], plan.Nocturno.Dias.Order());
        Assert.Equal([new TimeOnly(12, 0), new TimeOnly(18, 0)], plan.PuntosExtra);
        Assert.Equal(new RetentionPolicy(48, 10, 5, 12), plan.Retencion);
        Assert.Null(plan.Destinos.Segundo); // vacío o espacios = sin segundo destino
        Assert.Equal(new ResourcePolicy("normal", 80, 30), plan.Recursos);

        new Deployment(_root).SaveBackupPlan(plan);
        var saved = BackupPlan.Load(P("database/respaldos.json"));
        Assert.Equal(plan.Nocturno.Hora, saved.Nocturno.Hora);
        Assert.Equal(P("principal"), saved.Destinos.Principal);
        Assert.Null(saved.Destinos.Segundo);

        var off = Deployment.ApplyPlanArgs(saved with { Destinos = saved.Destinos with { Segundo = P("s") } },
            CliArgs.Parse(["backup", "plan", "set", "--segundo", "off", "--extra", "off"]));
        Assert.Null(off.Destinos.Segundo);
        Assert.Empty(off.PuntosExtra);
    }

    [Theory]
    [InlineData("--dias", "L,Q")]
    [InlineData("--dias", ",")]
    [InlineData("--hora", "25:00")]
    [InlineData("--hora", "3")]
    [InlineData("--extra", "12:00,x")]
    [InlineData("--diarios", "siete")]
    [InlineData("--diarios", "0")]
    [InlineData("--cpu", "5")]
    [InlineData("--posponer", "-1")]
    [InlineData("--prioridad", "alta")]
    public void Plan_set_rechaza_valores_invalidos_sin_guardar(string option, string value)
    {
        var ex = Assert.Throws<CliException>(() =>
            new Deployment(_root).SaveBackupPlan(Deployment.ApplyPlanArgs(BackupPlan.Default, CliArgs.Parse(["backup", "plan", "set", option, value]))));
        Assert.Equal(ExitCodes.Usage, ex.ExitCode);
        Assert.False(File.Exists(P("database/respaldos.json")));
    }

    [Fact]
    public void Plan_set_rechaza_un_destino_inaccesible_sin_guardar()
    {
        File.WriteAllText(P("archivo"), "x");
        var plan = Deployment.ApplyPlanArgs(BackupPlan.Default, CliArgs.Parse(["backup", "plan", "set", "--segundo", P("archivo/sub")]));
        Assert.Throws<CliException>(() => new Deployment(_root).SaveBackupPlan(plan));
        Assert.False(File.Exists(P("database/respaldos.json")));
    }

    [Fact]
    public void Plan_set_rechaza_segundo_igual_al_principal()
    {
        var plan = Deployment.ApplyPlanArgs(BackupPlan.Default, CliArgs.Parse(["backup", "plan", "set", "--principal", P("x"), "--segundo", P("x") + "/"]));
        Assert.Throws<CliException>(() => new Deployment(_root).SaveBackupPlan(plan));
        Assert.False(File.Exists(P("database/respaldos.json")));
    }

    // ------------------------------------------------------------ destinos

    [Fact]
    public void Destino_necesita_espacio_para_siete_veces_el_promedio_semanal()
    {
        Assert.Single(DestinationCheck.Problems(P("nuevo"), weeklyBytes: 100, freeBytes: _ => 699));
        Assert.Empty(DestinationCheck.Problems(P("nuevo"), weeklyBytes: 100, freeBytes: _ => 700));
        Assert.Empty(DestinationCheck.Problems(P("nuevo"), weeklyBytes: null, freeBytes: _ => 0)); // sin historial no se exige
        Assert.False(Directory.Exists(P("nuevo"))); // la carpeta de prueba se crea y se borra
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root, ".tecnm-prueba-*"));
    }

    [Fact]
    public void Promedio_semanal_de_las_ultimas_4_semanas()
    {
        List<HistoryEntry> h =
        [
            E(TimeSpan.FromDays(40), "punto", "hecho", bytes: 9_999), // fuera de las 4 semanas
            E(TimeSpan.FromDays(27), "punto", "hecho", bytes: 100),
            E(TimeSpan.FromDays(10), "punto", "hecho", bytes: 300),
            E(TimeSpan.FromDays(1), "punto", "sin-cambios", bytes: 0),
            E(TimeSpan.FromDays(1), "sync", "hecho", bytes: 5_000),
        ];
        Assert.Equal(100, DestinationCheck.WeeklyBytes(h, Now));
        Assert.Null(DestinationCheck.WeeklyBytes([], Now));
    }

    [Fact]
    public void Busca_el_marcador_en_otras_unidades()
    {
        var rel = Path.Combine("tecnm-no-existe-" + Guid.NewGuid().ToString("N"), "respaldos");
        var lost = Path.Combine(Path.GetPathRoot(_root)!, rel);
        BackupDestination.Init(Path.Combine(P("otra-unidad"), rel), "repo");
        BackupDestination.Init(Path.Combine(P("ajena"), rel), "otro-repo");

        Assert.Equal(Path.Combine(P("otra-unidad"), rel), DestinationCheck.FindMarker(lost, "repo", null, [P("ajena"), P("otra-unidad")]));
        Assert.Null(DestinationCheck.FindMarker(lost, "repo", null, [P("ajena")]));
    }

    [Fact]
    public void Busqueda_del_marcador_no_propone_el_otro_destino()
    {
        var rel = Path.Combine("tecnm-no-existe-" + Guid.NewGuid().ToString("N"), "respaldos");
        var lost = Path.Combine(Path.GetPathRoot(_root)!, rel);
        var second = Path.Combine(P("segunda"), rel);
        BackupDestination.Init(second, "repo"); // mismo repositorio: el segundo destino del plan

        Assert.Null(DestinationCheck.FindMarker(lost, "repo", second.ToUpperInvariant() + Path.DirectorySeparatorChar, [P("segunda")]));
        Assert.Equal(second, DestinationCheck.FindMarker(lost, "repo", null, [P("segunda")]));
    }

    // ------------------------------------------------------------ fix round 1

    [Fact]
    public void Segundo_igual_al_principal_se_compara_por_ruta_completa()
    {
        var plan = Deployment.ApplyPlanArgs(BackupPlan.Default, CliArgs.Parse(["backup", "plan", "set", "--segundo", P("database/backups")]));
        var ex = Assert.Throws<CliException>(() => new Deployment(_root).SaveBackupPlan(plan)); // principal = "database/backups" relativo
        Assert.Equal("BACKUP_PLAN_INVALID", ex.Code);
        Assert.False(File.Exists(P("database/respaldos.json")));
    }

    [Fact]
    public void Plan_set_no_adopta_una_carpeta_con_otros_archivos()
    {
        Directory.CreateDirectory(P("ocupada"));
        File.WriteAllText(P("ocupada/tarea.docx"), "x");
        var ex = Assert.Throws<CliException>(() => new Deployment(_root).SaveBackupPlan(
            Deployment.ApplyPlanArgs(BackupPlan.Default, CliArgs.Parse(["backup", "plan", "set", "--segundo", P("ocupada")]))));
        Assert.Equal("BACKUP_DEST_NOT_EMPTY", ex.Code);
        Assert.Contains("tecnm-respaldos", ex.Hint);
        Assert.False(File.Exists(P("database/respaldos.json")));

        // Con solo respaldos del formato anterior sí se acepta.
        Directory.CreateDirectory(P("vieja"));
        File.WriteAllText(P("vieja/tecnm-db-20260101-020000.dump"), "x");
        new Deployment(_root).SaveBackupPlan(Deployment.ApplyPlanArgs(BackupPlan.Default, CliArgs.Parse(["backup", "plan", "set", "--segundo", P("vieja")])));
        Assert.True(File.Exists(P("database/respaldos.json")));
    }

    [Fact]
    public void Plan_set_no_adopta_el_destino_de_otro_repositorio()
    {
        var d = new Deployment(_root);
        BackupDestination.Init(P("p"), "repo");
        d.SaveBackupPlan(Deployment.ApplyPlanArgs(BackupPlan.Default, CliArgs.Parse(["backup", "plan", "set", "--principal", P("p")])));
        var before = File.ReadAllText(P("database/respaldos.json"));
        BackupDestination.Init(P("ajena"), "otro-repo");

        var ex = Assert.Throws<CliException>(() => d.SaveBackupPlan(
            Deployment.ApplyPlanArgs(d.LoadSavedPlan(), CliArgs.Parse(["backup", "plan", "set", "--segundo", P("ajena")]))));
        Assert.Equal("BACKUP_DEST_OTHER_REPO", ex.Code);
        Assert.Equal(before, File.ReadAllText(P("database/respaldos.json")));

        BackupDestination.Init(P("propia"), "repo");
        d.SaveBackupPlan(Deployment.ApplyPlanArgs(d.LoadSavedPlan(), CliArgs.Parse(["backup", "plan", "set", "--segundo", P("propia")])));
        Assert.Equal(P("propia"), BackupPlan.Load(P("database/respaldos.json")).Destinos.Segundo);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Estado_nunca_toca_el_segundo_destino(bool principalWithMarker)
    {
        // Una ruta con carácter nulo lanza ArgumentException si alguien la lee: hace de NAS caído.
        var trap = P("nas") + "\0";
        Assert.ThrowsAny<ArgumentException>(() => BackupDestination.ReadRepoId(trap));
        if (principalWithMarker) BackupDestination.Init(P("p"), "repo");
        var plan = BackupPlan.Default with { Destinos = new Destinations(P("p"), trap, 2) };
        var d = new Deployment(_root);

        d.BackupWarnings(plan);
        d.BackupStamps(plan);
        d.BackupHistoryEntries(touchSecond: false, plan);
        d.BackupDestinationsStatus(plan, full: false);
    }

    [Fact]
    public void Plan_danado_conserva_sus_destinos_al_reemplazarlo()
    {
        Directory.CreateDirectory(P("database"));
        File.WriteAllText(P("database/respaldos.json"),
            """{ "retencion": { "diarios": "muchos" }, "destinos": { "principal": "E:/resp", "segundo": "\\\\nas\\tecnm" } }""");
        var kept = BackupPanel.SalvageDestinations(P("database/respaldos.json"));
        Assert.Equal("E:/resp", kept.Principal);
        Assert.Equal(@"\\nas\tecnm", kept.Segundo);
        Assert.Equal(BackupPlan.Default.Destinos, BackupPanel.SalvageDestinations(P("no-existe.json")));
    }

    [Fact]
    public void Init_no_prepara_nada_si_un_destino_no_responde()
    {
        File.WriteAllText(P("archivo"), "x");
        Directory.CreateDirectory(P("database"));
        File.WriteAllText(P("database/respaldos.json"), (BackupPlan.Default with { Destinos = new Destinations(P("p"), P("archivo/sub"), 2) }).ToJson());

        var ex = Assert.Throws<CliException>(() => new Deployment(_root).InitBackups());
        Assert.Equal("BACKUP_DEST_UNAVAILABLE", ex.Code);
        Assert.Null(BackupDestination.ReadRepoId(P("p")));
    }

    [Fact]
    public void Carpeta_que_no_se_puede_listar_da_un_error_claro_y_no_guarda()
    {
        Directory.CreateDirectory(P("x"));
        AtomicFiles.Fault = s => { if (s.StartsWith("dest:list:", StringComparison.Ordinal)) throw new UnauthorizedAccessException("acceso denegado"); };
        try
        {
            var ex = Assert.Throws<CliException>(() => new Deployment(_root).SaveBackupPlan(
                Deployment.ApplyPlanArgs(BackupPlan.Default, CliArgs.Parse(["backup", "plan", "set", "--segundo", P("x")]))));
            Assert.Equal("BACKUP_DEST_UNREADABLE", ex.Code);
            Assert.Contains("acceso denegado", ex.Message);
        }
        finally { AtomicFiles.Fault = null; }
        Assert.False(File.Exists(P("database/respaldos.json")));
    }
}
