using System.Formats.Tar;
using System.Text;
using TecnmCli;
using TecnmCli.Backups;
using TecnmCli.Tui;
using TecnmInventario.Api.Tests.Integration;

namespace TecnmInventario.Api.Tests.CliBackups;

/// <summary>Base simulada: cada CloseSegment cierra un segmento de WAL que aparece en el tránsito.</summary>
internal sealed class FakeContinuousSource(Func<DateTimeOffset> clock) : IContinuousSource
{
    public string System = "7001";
    public string Current = "0000000100000000000000FE"; // cruza el cambio de registro: FF → 00
    public string? Cut;
    public bool BaseFails, DifferentialFails;
    public readonly SortedDictionary<string, byte[]> Transit = new(StringComparer.Ordinal);
    public readonly Dictionary<string, byte[]> Documents = new(StringComparer.Ordinal);
    public readonly HashSet<string> RowsWithoutFile = new(StringComparer.Ordinal);
    public readonly List<string> Bases = [];
    public readonly List<string> DocumentsRead = [];

    private void Archive()
    {
        if (Cut is null) Transit[Current] = Encoding.UTF8.GetBytes("wal " + Current);
        Current = WalName.Next(Current);
    }

    public string Prepare(int capMb) => System;
    public string? CutReason() => Cut;
    public void ClearTransit() { Transit.Clear(); Cut = null; }

    public (DateTimeOffset Hasta, string Segment) CloseSegment()
    {
        var segment = Current;
        Archive();
        return (clock(), segment);
    }

    public IReadOnlyList<string> ListTransit() => [.. Transit.Keys];
    public Stream OpenTransitTar(IReadOnlyList<string> segments) => Tar(segments.ToDictionary(s => s + ".zst", s => Transit[s]));
    public void DeleteTransit(IReadOnlyList<string> segments) { foreach (var s in segments) Transit.Remove(s); }

    public void TakeBase(Stream output, Stream? full)
    {
        if (BaseFails || (DifferentialFails && full is not null)) throw new IOException("pg_basebackup falló");
        Archive(); // pg_basebackup cierra el segmento en curso antes de empezar
        Bases.Add(full is null ? "completo" : "diferencial");
        output.Write(Encoding.UTF8.GetBytes(Current));
        Archive();
    }

    public string ReadStartSegment(Stream baseFile) => new StreamReader(baseFile).ReadToEnd();
    public DateTimeOffset Clock() => clock();
    public IReadOnlyList<DocRow> ListDocumentRows() =>
        [.. Documents.Select(d => new DocRow(d.Key, d.Value.Length)), .. RowsWithoutFile.Select(k => new DocRow(k, 5))];

    public Stream OpenDocumentsTar(IReadOnlyList<string> storageKeys)
    {
        DocumentsRead.AddRange(storageKeys);
        return Tar(storageKeys.Where(Documents.ContainsKey).ToDictionary(k => k, k => Documents[k]));
    }

    private static MemoryStream Tar(Dictionary<string, byte[]> files)
    {
        var ms = new MemoryStream();
        using (var w = new TarWriter(ms, TarEntryFormat.Pax, leaveOpen: true))
            foreach (var (name, data) in files) w.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(data) });
        ms.Position = 0;
        return ms;
    }
}

[Collection("AtomicFilesFault")]
public sealed class ContinuousTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tecnm-cont-" + Guid.NewGuid().ToString("N"));
    private readonly BackupDestination _principal, _second;
    private readonly FakeContinuousSource _src;
    // Martes 15 de diciembre de 2026, 10:00 local.
    private DateTimeOffset _now = new(new DateTime(2026, 12, 15, 10, 0, 0, DateTimeKind.Local));

    public ContinuousTests()
    {
        _principal = BackupDestination.Init(Path.Combine(_root, "p"), "repo");
        _second = BackupDestination.Init(Path.Combine(_root, "s"), "repo");
        _src = new FakeContinuousSource(() => _now);
    }

    public void Dispose()
    {
        AtomicFiles.Fault = null;
        Directory.Delete(_root, true);
    }

    private ChainStore Store => new(_principal);

    private ContinuousPolicy _policy = BackupPlan.Default.Continuo with { Activo = true };

    private ContinuousState Cycle(bool second = false, bool secondGone = false)
    {
        var plan = BackupPlan.Default with
        {
            Continuo = _policy,
            Destinos = BackupPlan.Default.Destinos with { Segundo = second || secondGone ? _second.Root : null },
        };
        return new ContinuousRunner(_principal, () => second ? _second : null, _src, plan, () => _now).Run();
    }

    /// <summary>Un ciclo por cada paso, cada 5 minutos (o lo que se indique).</summary>
    private void Advance(int cycles, TimeSpan? step = null, bool second = false)
    {
        for (var i = 0; i < cycles; i++)
        {
            _now += step ?? TimeSpan.FromMinutes(5);
            var s = Cycle(second);
            Assert.True(s.Ok, s.Detalle);
        }
    }

    private RecoveryPlan? Find(DateTimeOffset at) => Rebuilder.Find([_principal], at);

    [Fact]
    public void Primer_ciclo_toma_completo_y_los_siguientes_solo_wal_sin_huecos()
    {
        _src.Documents["a/1.pdf"] = [1, 2, 3];
        Assert.True(Cycle().Ok);
        var start = _now;
        Advance(5);

        Assert.Equal(["completo"], _src.Bases);
        Assert.Empty(_src.Transit);
        var id = Assert.Single(Store.Ids());
        Assert.Equal(6, Store.Cycles(id).Count);
        Assert.Single(Store.Cycles(id).SelectMany(c => c.Documentos));
        Assert.Equal(["a/1.pdf"], _src.DocumentsRead); // una sola vez

        var plan = Find(_now)!;
        Assert.Equal(Store.Read(id)!.Bases[0].Desde, plan.Wal[0].Nombre);
        Assert.True(Find(start + TimeSpan.FromMinutes(7))!.Wal.Count < plan.Wal.Count);
        Assert.Null(Find(start - TimeSpan.FromMinutes(1)));
        Assert.Null(Find(_now + TimeSpan.FromMinutes(1)));
    }

    [Theory]
    [InlineData("chain:after-base")]
    [InlineData("chain:after-wal")]
    [InlineData("chain:after-cycle")]
    [InlineData("publish:before-move")]
    public void Proceso_cortado_en_cualquier_paso_se_reanuda_sin_hueco(string stage)
    {
        _src.Documents["a/1.pdf"] = [1, 2, 3];
        AtomicFiles.Fault = s => { if (s == stage) throw new OperationCanceledException(); };
        Assert.Throws<OperationCanceledException>(() => Cycle());
        AtomicFiles.Fault = null;

        Advance(2);
        AtomicFiles.Fault = s => { if (s == stage) throw new OperationCanceledException(); };
        _now += TimeSpan.FromMinutes(5);
        if (stage == "chain:after-base") Cycle(); // sin respaldo base esta vez
        else Assert.Throws<OperationCanceledException>(() => Cycle());
        AtomicFiles.Fault = null;
        Advance(2);

        Assert.Single(Store.Windows());
        Assert.NotNull(Find(_now));
        Assert.Null(Store.Read(Store.Ids()[^1])!.Cortada);
    }

    [Fact]
    public void Falta_un_segmento_corta_la_cadena_y_lo_anterior_sigue_sirviendo()
    {
        Cycle();
        Advance(2);
        var before = _now;
        _now += TimeSpan.FromMinutes(5);
        _src.CloseSegment();
        _src.Transit.Remove(_src.Transit.Keys.Last());
        Advance(2);

        Assert.Equal(2, Store.Ids().Count);
        Assert.Contains("falta el segmento", Store.Read(Store.Ids()[0])!.Cortada);
        Assert.Equal(2, Store.Windows().Count);
        Assert.NotNull(Find(before));
        Assert.Null(Find(before + TimeSpan.FromMinutes(3))); // dentro del hueco
        Assert.NotNull(Find(_now));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Transito_lleno_o_base_recreada_empiezan_otra_cadena(bool full)
    {
        Cycle();
        Advance(1);
        if (full) _src.Cut = "el transito llego a su tope";
        else _src.System = "7002";
        Advance(1);

        Assert.Equal(["completo", "completo"], _src.Bases);
        Assert.Equal(full ? "el transito llego a su tope" : "la base de datos se recreó", Store.Read(Store.Ids()[0])!.Cortada);
        Assert.NotNull(Find(_now));
    }

    [Fact]
    public void Diferencial_cada_noche_y_completo_el_domingo_sin_hueco_entre_cadenas()
    {
        Cycle();
        var start = _now;
        Advance(6 * 24, TimeSpan.FromHours(1)); // hasta el lunes 21

        Assert.Equal(["completo", "diferencial", "diferencial", "diferencial", "diferencial", "completo", "diferencial"], _src.Bases);
        Assert.Equal(2, Store.Ids().Count);
        var w = Assert.Single(Store.Windows());
        Assert.Equal((start, _now), (w.Desde, w.Hasta));
        for (var t = start; t <= _now; t += TimeSpan.FromMinutes(90)) Assert.NotNull(Find(t));
        // El WAL que se usa es solo el posterior al último diferencial.
        Assert.NotNull(Find(_now)!.Differential);
        Assert.True(Find(_now)!.Wal.Count < 24);
    }

    [Fact]
    public void Completo_y_diferencial_siguen_los_dias_elegidos()
    {
        // martes 15 a las 10:00; completo en jueves y diferencial solo en sábado
        _policy = _policy with { Completo = DayOfWeek.Thursday, Diferencial = new HashSet<DayOfWeek> { DayOfWeek.Saturday } };
        Assert.True(Cycle().Ok);
        Advance(5, TimeSpan.FromDays(1));
        Assert.Equal(["completo", "completo", "diferencial"], _src.Bases);
    }

    [Fact]
    public void Sin_poder_hacer_el_diferencial_toma_un_completo_y_si_tampoco_guarda_el_ciclo()
    {
        Cycle();
        _src.DifferentialFails = true;
        Advance(1, TimeSpan.FromHours(24));
        Assert.Equal(["completo", "completo"], _src.Bases);

        _src.BaseFails = true;
        _now += TimeSpan.FromHours(24);
        var s = Cycle();
        Assert.False(s.Ok);
        Assert.Equal(_now, s.Hasta);
        Assert.NotNull(Find(_now));
    }

    [Fact]
    public void Limpieza_borra_cadenas_enteras_vencidas_y_nunca_la_ultima_sana()
    {
        Cycle();
        Advance(20, TimeSpan.FromDays(1));
        var ids = Store.Ids();
        // Se puede volver a cualquier minuto de los últimos 7 días, y lo más viejo ya no está.
        Assert.True(Store.Windows()[0].Desde <= _now - TimeSpan.FromDays(7));
        Assert.True(Store.Windows()[0].Desde > _now - TimeSpan.FromDays(15));
        Assert.All(ids, i => Assert.True(Directory.Exists(Path.Combine(Store.Dir(i), "wal"))));

        // La vigente dañada: la sana anterior se queda aunque haya vencido.
        File.WriteAllText(Path.Combine(Store.Dir(ids[^1]), "cadena.json"), "{}");
        Store.Clean(7, _now + TimeSpan.FromDays(60));
        Assert.Equal(ids.TakeLast(2), Store.Ids());
    }

    [Fact]
    public void Limpieza_del_almacen_respeta_los_documentos_de_las_cadenas()
    {
        _src.Documents["a/1.pdf"] = [1, 2, 3];
        Cycle();
        var blob = _principal.BlobPath(Store.Cycles(Store.Ids()[0])[0].Documentos[0].Sha256);
        var loose = _principal.BlobPath(new string('a', 64));
        Directory.CreateDirectory(Path.GetDirectoryName(loose)!);
        File.WriteAllText(loose, "suelto");
        Directory.CreateDirectory(Path.Combine(_principal.Root, "puntos"));
        foreach (var f in new[] { blob, loose }) File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddDays(-400));
        GcReport Collect() => Retention.Collect(_principal, BackupPlan.Default.Retencion, DateTimeOffset.Now, TimeSpan.FromHours(24), null, null, TimeSpan.Zero);

        // Una cadena que no se puede leer entera: no se borra nada del almacén.
        var cycles = Path.Combine(Store.Dir(Store.Ids()[0]), "ciclos.jsonl");
        var good = File.ReadAllText(cycles);
        File.AppendAllText(cycles, "{\"hasta\":\"20");
        Assert.NotNull(Collect().SkippedReason);
        Assert.True(File.Exists(loose));

        File.WriteAllText(cycles, good);
        Assert.Equal(1, Collect().BlobsRemoved);
        Assert.True(File.Exists(blob));
    }

    [Fact]
    public void Linea_a_medias_se_quita_y_el_ciclo_se_repite()
    {
        Cycle();
        Advance(1);
        var id = Store.Ids()[0];
        File.AppendAllText(Path.Combine(Store.Dir(id), "ciclos.jsonl"), "{\"hasta\":\"20");
        Advance(1);
        Assert.Equal(3, Store.Cycles(id).Count);
        Assert.NotNull(Store.ReferencedDocuments());
        Assert.NotNull(Find(_now));
    }

    [Fact]
    public void Segundo_ausente_queda_pendiente_y_al_volver_se_pone_al_dia()
    {
        _src.Documents["a/1.pdf"] = [1, 2, 3];
        Assert.Equal(Syncer.Unavailable, Cycle(secondGone: true).SegundoPendiente);
        Advance(3);
        _now += TimeSpan.FromMinutes(5);
        Assert.Null(Cycle(second: true).SegundoPendiente);

        Assert.NotNull(Rebuilder.Find([_second], _now));
        Advance(20, TimeSpan.FromDays(1), second: true);
        Assert.Equal(Store.Ids(), new ChainStore(_second).Ids()); // la limpieza también llega al segundo
        Assert.True(_second.HasBlob(new ChainStore(_second).Cycles(Store.Ids()[0])[0].Documentos[0].Sha256));
        Assert.Empty(new ChainStore(_second).Verify(null, full: true, _now).Damaged);
    }

    [Fact]
    public void Verificacion_repara_desde_el_segundo_y_sin_el_usa_el_respaldo_base_anterior()
    {
        Cycle(second: true);
        Advance(2, TimeSpan.FromHours(24), second: true);
        var id = Store.Ids()[0];
        var dif = Store.BasePath(id, Store.Read(id)!.Bases[^1]);
        File.WriteAllText(dif, "dañado");

        Assert.NotEqual(Store.Read(id)!.Bases[^1], Find(_now)!.Differential); // cae al anterior
        Assert.Single(Store.Verify(null, full: true, _now).Damaged);
        var r = Verifier.Verify(_principal, _second, full: true, TimeSpan.Zero, _now);
        Assert.Empty(r.DamagedPoints);
        Assert.Equal(1, r.Repaired);
        Assert.Equal(Store.Read(id)!.Bases[^1], Find(_now)!.Differential);
    }

    [Fact]
    public void Documento_sin_archivo_no_detiene_el_ciclo_y_se_recoge_cuando_aparece()
    {
        _src.RowsWithoutFile.Add("a/2.pdf");
        Assert.True(Cycle().Ok);
        Assert.Equal(["a/2.pdf"], Store.Cycles(Store.Ids()[0])[0].Faltan);
        _src.RowsWithoutFile.Clear();
        _src.Documents["a/2.pdf"] = [1, 2, 3, 4, 5];
        Advance(1);
        Assert.Single(Store.Cycles(Store.Ids()[0])[1].Documentos);
    }

    [Fact]
    public void Retencion_no_cuenta_un_reconstruido_como_el_punto_del_dia()
    {
        var now = new DateTimeOffset(new DateTime(2026, 12, 15, 12, 0, 0, DateTimeKind.Local));
        PointInfo P(int daysAgo, int hour, string tipo) => new($"{daysAgo}-{hour}", now.AddDays(-daysAgo).AddHours(hour - 12), tipo, false);
        var keep = Retention.Keep([P(5, 2, "programado"), P(5, 11, "reconstruido"), P(60, 11, "reconstruido")], new RetentionPolicy(48, 7, 0, 0), now, null, null, null);
        Assert.Equal(["5-11", "5-2"], keep.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Avisos_del_panel_y_estado()
    {
        var on = BackupPlan.Default with { Continuo = BackupPlan.Default.Continuo with { Activo = true } };
        bool Warns(BackupPlan p, ContinuousState? s, string text, params HistoryEntry[] h) =>
            BackupPanel.ContinuousNotes(p, s, h, _now).Any(n => n.Tone == Tone.Warning && n.Text.Contains(text));
        var fresh = new ContinuousState(_now, true, null, _now.AddMinutes(-4), null);

        Assert.Empty(BackupPanel.ContinuousNotes(BackupPlan.Default, null, [], _now));
        Assert.True(Warns(on, null, "atrasado"));
        Assert.False(Warns(on, fresh, ""));
        Assert.True(Warns(on, fresh with { Hasta = _now.AddMinutes(-16), Ok = false, Detalle = "sin espacio" }, "sin espacio"));
        Assert.True(Warns(on, fresh, "hueco", new HistoryEntry(_now.AddHours(-2), "continuo", "error", null, "cadena X cortada: falta", null, null)));
        Assert.True(Warns(on, fresh, "Falló la prueba", new HistoryEntry(_now.AddDays(-2), "continuo", "error", null, "prueba de volver a …", null, null)));
    }

    [Fact]
    public void El_estado_dice_cuando_toca_cada_respaldo_y_no_cada_hora()
    {
        var now = new DateTimeOffset(new DateTime(2026, 12, 15, 18, 40, 0, DateTimeKind.Local));
        var on = BackupPlan.Default with { Continuo = BackupPlan.Default.Continuo with { Activo = true, Minutos = 10 } };
        var ok = new ContinuousState(now, true, null, now.AddMinutes(-5), null);

        var plan = BackupPanel.PlanLine(on, now);
        Assert.False(plan.Aviso);
        Assert.Equal($"todos los días {on.Nocturno.Hora:HH\\:mm} · próximo: mañana {on.Nocturno.Hora:HH\\:mm}", plan.Texto);
        Assert.True(BackupPanel.PlanLine(on with { Activo = false }, now).Aviso);

        Assert.Equal(new BackupLine(true, false, "cada 10 min · último: hoy 18:35"), BackupPanel.ContinuousLine(on, ok, now));
        Assert.Equal(new BackupLine(true, true, "cada 10 min · último: hoy 18:35 · con error"), BackupPanel.ContinuousLine(on, ok with { Ok = false }, now));
        Assert.Equal(new BackupLine(true, true, "cada 10 min · último: hoy 17:40 · atrasado"), BackupPanel.ContinuousLine(on, ok with { Hasta = now.AddHours(-1) }, now));
        Assert.Equal(new BackupLine(true, true, "cada 10 min · último: ninguno · atrasado"), BackupPanel.ContinuousLine(on, null, now));
        Assert.Equal(new BackupLine(false, false, "apagado (opción P)"), BackupPanel.ContinuousLine(BackupPlan.Default, null, now));
    }

    [Fact]
    public void Un_error_sin_mensaje_queda_con_su_motivo()
    {
        Assert.Equal("sin espacio", HistoryEntry.Why(new IOException("sin espacio")));
        Assert.Equal("IOException sin mensaje (tubería rota)", HistoryEntry.Why(new IOException("", new InvalidOperationException("tubería rota"))));
    }

    [Fact]
    public void Plan_guarda_lo_continuo_y_un_archivo_anterior_lo_deja_apagado()
    {
        var on = BackupPlan.Default with { Continuo = BackupPlan.Default.Continuo with { Activo = true, Dias = 14, TopeMb = 2048, Minutos = 15, Completo = DayOfWeek.Saturday, Diferencial = new HashSet<DayOfWeek>() } };
        var read = BackupPlan.FromJson(on.ToJson()).Continuo;
        Assert.Equal(on.Continuo with { Diferencial = read.Diferencial }, read);
        Assert.Empty(read.Diferencial);
        var old = BackupPlan.FromJson("""{"continuo":{"activo":true,"dias":7,"topeMb":5120}}""").Continuo; // plan guardado por la versión anterior
        Assert.True(old is { Activo: true, Minutos: 5, Completo: DayOfWeek.Sunday, Diferencial.Count: 7 });
        Assert.False(BackupPlan.FromJson("{}").Continuo.Activo);
        Assert.NotEmpty((on with { Continuo = on.Continuo with { Minutos = 7 } }).Validate()); // no divide una hora
        Assert.NotEmpty((on with { Continuo = on.Continuo with { Dias = 0, TopeMb = 100 } }).Validate());
    }

    [Fact]
    public void Tarea_de_cinco_minutos_en_windows_y_crontab()
    {
        const string root = @"C:\repos\tecnm";
        var xml = System.Xml.Linq.XDocument.Parse(BackupSchedule.WindowsContinuousTaskXml(@"C:\Prog & Co\tecnm.exe", root, new DateTime(2026, 12, 14), 5));
        string Value(string n) => xml.Descendants().First(e => e.Name.LocalName == n).Value;
        Assert.Equal("PT5M", Value("Interval"));
        Assert.Equal("--headless \"C:\\Prog & Co\\tecnm.exe\" backup continuo run --scheduled", Value("Arguments"));
        Assert.NotEqual(BackupSchedule.TaskName(root), BackupSchedule.ContinuousTaskName(root));

        var hourly = BackupSchedule.Crontab("", "/t", "/r", "/l");
        var both = BackupSchedule.ContinuousCrontab(hourly, "/t", "/r", "/l", 5);
        Assert.Equal(2, BackupSchedule.ContinuousCrontab(both, "/t", "/r", "/l", 15).Trim().Split('\n').Length);
        Assert.True(BackupSchedule.HasContinuousCron(both, "/r"));
        Assert.False(BackupSchedule.HasContinuousCron(both, "/otro"));
        Assert.Equal(CronState.Hourly, BackupSchedule.CronStateOf(both, "/r"));
        Assert.True(BackupSchedule.HasContinuousCron(BackupSchedule.Crontab(both, "/t", "/r", "/l"), "/r")); // reprogramar la horaria no la quita
        Assert.Equal(hourly, BackupSchedule.ContinuousCrontab(both, null, "/r", "", 5));
    }

    [Fact]
    public void Opciones_de_lo_continuo_solo_cambian_lo_indicado()
    {
        var b = BackupPlan.Default.Continuo;
        ContinuousPolicy Set(params string[] a) => Deployment.ApplyContinuousArgs(b, CliArgs.Parse(["backup", "continuo", "set", .. a]));
        var x = Set("--cada", "15", "--completo", "s", "--diferencial", "L,X,V");
        Assert.Equal((15, b.Dias, b.TopeMb, DayOfWeek.Saturday, 3), (x.Minutos, x.Dias, x.TopeMb, x.Completo, x.Diferencial.Count));
        Assert.Empty(Set("--diferencial", "off").Diferencial);
        Assert.Throws<CliException>(() => Set("--completo", "L,M"));
        Assert.Throws<CliException>(() => Set("--cada", "diez"));
        Assert.StartsWith("0 * * * * ", BackupSchedule.ContinuousCrontab("", "/t", "/r", "/l", 60));
        Assert.StartsWith("*/15 * * * * ", BackupSchedule.ContinuousCrontab("", "/t", "/r", "/l", 15));
    }

    [Fact]
    public void Actualizar_detecta_documentos_perdidos_o_sin_archivo()
    {
        DocRow a = new("a.pdf", 10), b = new("b.pdf", 20), nuevo = new("n.pdf", 30);
        DocFile F(DocRow r, long? bytes = null) => new(r.StorageKey, bytes ?? r.SizeBytes, _now);
        var ok = DocumentCheck.Compare([a, b], [a, b, nuevo], [F(a), F(b), F(nuevo), new("suelto.pdf", 1, _now)]);
        Assert.Empty(ok.Lost);
        Assert.Empty(ok.NoFile);
        var bad = DocumentCheck.Compare([a, b], [a, nuevo], [F(a, 9)]);
        Assert.Equal(["b.pdf"], bad.Lost);
        Assert.Equal(["a.pdf", "n.pdf"], bad.NoFile);
        Assert.Equal("Último archivo subido: acta.pdf, hace 12 s. 1 persona guardó algo en los últimos 5 minutos: puede haber gente trabajando.",
            DocumentCheck.Describe(new UploadActivity(1, "acta.pdf", _now.AddSeconds(-12)), _now));
    }

    [Fact]
    public void Hora_pedida_se_lee_en_hora_local_y_no_acepta_el_futuro()
    {
        Assert.Equal(_now, Deployment.ParseMoment("2026-12-15 10:00", _now));
        Assert.Throws<CliException>(() => Deployment.ParseMoment("2026-12-15 10:01", _now));
        Assert.Throws<CliException>(() => Deployment.ParseMoment("15/12/2026", _now));
    }
}

/// <summary>archivar-wal.sh en la imagen real: nunca falla (un archivado con error llenaría el disco de la base).</summary>
[Trait("Category", "Integration")]
public sealed class ArchiveScriptTests
{
    [DockerFact]
    public void Guarda_segmentos_y_ante_el_tope_corta_la_cadena_sin_error()
    {
        var script = File.ReadAllText(Path.Combine(RepoRoot(), "database", "archivar-wal.sh")).Replace("\r", "");
        const string test = """
            cat > /tmp/a.sh; T=/var/lib/postgresql/continuo; S=00000001000000000000000
            head -c 1048576 /dev/urandom > /tmp/w; head -c 1048576 /dev/urandom > /tmp/w2
            sh /tmp/a.sh /tmp/w ${S}1; echo "apagado $? $(ls $T 2>/dev/null | wc -l)"
            mkdir -p $T; sh /tmp/a.sh /tmp/w ${S}1; echo "guarda $? $(ls $T)"
            zstd -dqc $T/${S}1.zst | cmp - /tmp/w && echo igual
            sh /tmp/a.sh /tmp/w ${S}1; sh /tmp/a.sh /tmp/w ${S}1.00000028.backup; echo "repetido $? $(ls $T | wc -l)"
            echo 512 > $T/tope-kb; sh /tmp/a.sh /tmp/w2 ${S}2; echo "tope $? $(cat $T/CORTADA)"
            rm $T/CORTADA $T/tope-kb; sh /tmp/a.sh /tmp/no-existe ${S}3; echo "ilegible $? $(cat $T/CORTADA)"
            """;
        var (code, output) = Shell.Capture("docker", ["run", "--rm", "-i", "--network", "none", "--entrypoint", "sh", "postgres:18-alpine", "-c", test.Replace("\r", "")],
            new MemoryStream(Encoding.UTF8.GetBytes(script)));
        Assert.True(code == 0, output);
        Assert.Contains("apagado 0 0", output);
        Assert.Contains("guarda 0 000000010000000000000001.zst", output);
        Assert.Contains("igual", output);
        Assert.Contains("repetido 0 1", output);
        Assert.Contains("tope 0 el transito llego a su tope", output);
        Assert.Contains("ilegible 0 no se pudo guardar", output);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(dir!.FullName, "database", "docker-compose.prod.yml"))) dir = dir.Parent;
        return dir.FullName;
    }
}
