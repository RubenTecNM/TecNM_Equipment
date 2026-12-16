using TecnmCli;
using TecnmCli.Backups;

namespace TecnmInventario.Api.Tests.CliBackups;

[Collection("AtomicFilesFault")]
public sealed class BackupRunnerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tecnm-runner-" + Guid.NewGuid().ToString("N"));
    private readonly string _principal;
    private readonly FakeBackupSource _src = new();
    private readonly List<string> _restored = [];
    private readonly List<string> _restoredFrom = [];
    private int _samples;
    private int _tick; // un segundo distinto por punto: el id es yyyyMMdd-HHmmss

    public BackupRunnerTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "database"));
        File.WriteAllText(Path.Combine(_root, "database", "docker-compose.prod.yml"), "");
        _principal = Path.Combine(_root, "database", "backups");
        _src.Add("a/1.pdf", "uno");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private BackupPlan Plan(string? segundo = null, int cpu = 70, int posponer = 60) => BackupPlan.Default with
    {
        Destinos = new Destinations(_principal, segundo, 2),
        Recursos = new ResourcePolicy("baja", cpu, posponer),
    };

    private static string HistoryPath(string dest) => Path.Combine(dest, "historial.jsonl");
    private static IReadOnlyList<HistoryEntry> History(string dest) => new BackupHistory(HistoryPath(dest)).Read();

    /// <summary>Corredor con punto en memoria (PointWriter real + fuente falsa), CPU y prueba de restauración falsas.</summary>
    private BackupRunner Runner(BackupPlan p, Func<double?>? cpu = null, Func<string, bool, (PointResult, BackupDestination)>? take = null) =>
        new(new Deployment(_root), p)
        {
            SampleCpu = cpu ?? (() => { _samples++; return 10; }),
            Sleep = _ => { },
            TestRestore = (d, id) => { _restored.Add(id); _restoredFrom.Add(d.Root); return new TestRestoreResult(true, "ok"); },
            HasChanges = () => true, // PointWriter decide "sin cambios" con la fuente falsa
            TakePoint = take ?? ((tipo, force) =>
            {
                var dest = Deployment.OpenForPoint(p, Deployment.RepoId(p));
                var res = new PointWriter(dest, _src, new DocumentIndex(Path.Combine(dest.Root, "indice.json")),
                    new BackupHistory(HistoryPath(dest.Root)), () => DateTimeOffset.Now.AddSeconds(_tick++ - 60)).TakePoint(tipo, force);
                return (res, dest);
            }),
        };

    [Fact]
    public void Runner_omite_si_otro_proceso_corre()
    {
        BackupDestination.Init(_principal, Guid.NewGuid().ToString());
        using (BackupRunner.ProcessLock(_root, TimeSpan.Zero))
        {
            var taken = false;
            var code = Runner(Plan(), take: (_, _) => { taken = true; throw new InvalidOperationException(); }).RunScheduled(DateTimeOffset.Now);
            Assert.Equal(0, code);
            Assert.False(taken);
        }
        var e = Assert.Single(History(_principal));
        Assert.Equal(("punto", "omitido"), (e.Job, e.Outcome));
    }

    [Fact]
    public void Runner_omitido_no_escribe_en_carpeta_sin_marcador()
    {
        Directory.CreateDirectory(_principal);
        using (BackupRunner.ProcessLock(_root, TimeSpan.Zero))
            Assert.Equal(0, Runner(Plan()).RunScheduled(DateTimeOffset.Now));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_principal));
    }

    [Fact]
    public void Runner_segundo_destino_desconectado_no_falla_el_punto()
    {
        var segundo = Path.Combine(_root, "usb-ausente");
        var code = Runner(Plan(segundo)).RunScheduled(DateTimeOffset.Now);

        Assert.Equal(0, code);
        var h = History(_principal);
        Assert.Equal("hecho", Assert.Single(h, e => e.Job == "punto").Outcome);
        Assert.Equal("pendiente", Assert.Single(h, e => e.Job == "sync").Outcome);
        Assert.False(Directory.Exists(segundo));
        // Sin sincronización hecha, la siguiente corrida la vuelve a intentar.
        Assert.True(BackupRunner.BuildState(h, hasSecond: true).State.SyncPending);
        Assert.Contains(h, e => e.Job == "gc" && e.Outcome == "hecho");
        Assert.All(h.Where(e => e.Job is "punto" or "sync" or "gc"), e => Assert.NotNull(e.CpuSeconds));
    }

    [Fact]
    public void Runner_sincroniza_en_la_misma_corrida_del_punto()
    {
        var segundo = Path.Combine(_root, "segundo");
        var p = Plan(segundo);
        Runner(p).RunScheduled(DateTimeOffset.Now); // crea el repositorio
        var repo = Deployment.RepoId(p)!;
        BackupDestination.Init(segundo, repo);
        _src.AuditId++;

        Assert.Equal(0, Runner(p).RunManual(force: false));

        var id = BackupDestination.TryOpen(_principal, repo)!.PointIds()[^1];
        Assert.Contains(id, BackupDestination.TryOpen(segundo, repo)!.PointIds());
        Assert.Equal("hecho", History(_principal).Last(e => e.Job == "sync").Outcome);
        Assert.False(BackupRunner.BuildState(History(_principal), hasSecond: true).State.SyncPending);
    }

    [Fact]
    public void Runner_registra_error_de_docker_y_sigue()
    {
        BackupDestination.Init(_principal, Guid.NewGuid().ToString());
        var code = Runner(Plan(), take: (_, _) => throw new CliException(ExitCodes.NotReady, "DOCKER", "Docker no está corriendo."))
            .RunScheduled(DateTimeOffset.Now);

        Assert.Equal(1, code);
        var e = Assert.Single(History(_principal), x => x.Job == "punto");
        Assert.Equal("error", e.Outcome);
        Assert.Contains("Docker no está corriendo", e.Detail);
        Assert.DoesNotContain(History(_principal), x => x.Job == "gc"); // sin punto hecho no se limpia
        // Sin puntos no hay qué verificar ni probar.
        Assert.Empty(_restored);
        Assert.DoesNotContain(History(_principal), x => x.Job is "verify" or "test-restore");
    }

    [Fact]
    public void Runner_pospone_por_cpu_y_lo_anota()
    {
        BackupDestination.Init(_principal, Guid.NewGuid().ToString());
        Runner(Plan(cpu: 70, posponer: 20), cpu: () => 95).RunScheduled(DateTimeOffset.Now);

        var e = Assert.Single(History(_principal), x => x.Job == "punto" && x.Outcome == "pospuesto");
        Assert.Contains("pospuesto (CPU 95 %)", e.Detail);
        Assert.Contains(History(_principal), x => x.Job == "punto" && x.Outcome == "hecho");
    }

    [Fact]
    public void Runner_verifica_y_prueba_el_ultimo_punto_y_protege_sus_ids()
    {
        var p = Plan();
        Assert.Equal(0, Runner(p).RunScheduled(DateTimeOffset.Now));

        var h = History(_principal);
        var id = Assert.Single(h, e => e.Job == "punto" && e.Outcome == "hecho").PointId;
        Assert.Equal([id!], _restored);
        var verify = Assert.Single(h, e => e.Job == "verify-completa");
        Assert.Equal(("hecho", id), (verify.Outcome, verify.PointId));
        Assert.NotNull(verify.CpuSeconds);
        var test = Assert.Single(h, e => e.Job == "test-restore");
        Assert.Equal(("hecho", id), (test.Outcome, test.PointId));

        var s = BackupRunner.BuildState(h, hasSecond: false);
        Assert.Equal((id, id), (s.VerifiedId, s.TestedId));
        // Ya hecho: la siguiente corrida no toca nada.
        _restored.Clear();
        _samples = 0;
        Assert.Equal(0, Runner(p).RunScheduled(DateTimeOffset.Now));
        Assert.Empty(_restored);
        Assert.Equal(0, _samples);
    }

    [Fact]
    public void Estado_cuenta_solo_lo_que_salio_bien()
    {
        var t0 = new DateTimeOffset(2026, 12, 13, 2, 0, 0, TimeSpan.Zero);
        HistoryEntry E(int h, string job, string outcome, string? id = null) => new(t0.AddHours(h), job, outcome, id, null, null, null);
        var s = BackupRunner.BuildState([
            E(0, "punto", "hecho", "20261213-020000"), E(1, "punto", "error"), E(2, "punto", "pospuesto"), E(3, "punto", "omitido"),
            E(4, "verify-completa", "hecho", "20261213-020000"), E(5, "verify-completa", "dañado"), E(6, "verify", "hecho"),
            E(7, "verify-completa", "error"), E(8, "verify-completa", "omitido"),
            E(9, "test-restore", "hecho", "20261212-020000"), E(10, "test-restore", "error", "20261213-020000"), E(11, "test-restore", "omitido"),
            E(12, "sync", "pendiente"),
        ], hasSecond: true);
        Assert.Equal(t0, s.State.LastPointAttempt);
        // Completa que corrió y halló daño = intento (se reintenta en el siguiente horario, no cada hora); la rápida, error y omitida no cuentan.
        Assert.Equal(t0.AddHours(5), s.State.LastVerify);
        Assert.Equal(t0.AddHours(10), s.State.LastTestRestore); // corrió y falló: también intento
        Assert.True(s.State.SyncPending);
        Assert.Equal("20261213-020000", s.VerifiedId); // protección: solo de lo que salió bien
        Assert.Equal("20261212-020000", s.TestedId);

        var withNoChanges = BackupRunner.BuildState([E(0, "punto", "hecho", "x"), E(1, "sync", "sin-cambios"), E(2, "punto", "sin-cambios")], hasSecond: true);
        Assert.Equal(t0.AddHours(2), withNoChanges.State.LastPointAttempt);
        Assert.False(withNoChanges.State.SyncPending);
    }

    [Fact]
    public void Runner_revisa_los_ultimos_manifiestos_al_arrancar()
    {
        var p = Plan();
        Runner(p).RunManual(force: true);
        var dest = BackupDestination.TryOpen(_principal, Deployment.RepoId(p)!)!;
        var id = dest.PointIds()[^1];
        File.WriteAllText(Path.Combine(dest.PointDir(id), "manifiesto.json"), "{}");

        Runner(p).RunManual(force: true);

        Assert.Contains(History(_principal), e => e.Job == "verify" && e.Outcome == "dañado" && e.Detail!.Contains(id));
    }

    [Fact]
    public void Runner_sin_cambios_no_espera_a_la_cpu()
    {
        BackupDestination.Init(_principal, Guid.NewGuid().ToString());
        var taken = false;
        var r = Runner(Plan(), cpu: () => { _samples++; return 95; }, take: (_, _) => { taken = true; throw new InvalidOperationException(); });
        r.HasChanges = () => false;

        Assert.Equal(0, r.RunScheduled(DateTimeOffset.Now));

        Assert.False(taken);
        Assert.Equal(0, _samples);
        var e = Assert.Single(History(_principal));
        Assert.Equal(("punto", "sin-cambios"), (e.Job, e.Outcome));
    }

    [Fact]
    public void Runner_falla_inesperada_queda_en_historial_sin_lanzar()
    {
        var segundo = Path.Combine(_root, "segundo");
        var p = Plan(segundo);
        var repo = Guid.NewGuid().ToString();
        BackupDestination.Init(_principal, repo);
        BackupDestination.Init(segundo, repo);
        File.WriteAllText(HistoryPath(segundo), "");
        int code;
        // Un recurso de red que se cae: leer el historial del segundo lanza IOException.
        using (new FileStream(HistoryPath(segundo), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            code = Runner(p).RunScheduled(DateTimeOffset.Now);

        Assert.Equal(1, code);
        var e = Assert.Single(History(_principal));
        Assert.Equal(("corrida", "error"), (e.Job, e.Outcome));
        Assert.False(string.IsNullOrEmpty(e.Detail));
    }

    [Fact]
    public void Prueba_de_restauracion_prefiere_el_principal_si_ambos_tienen_el_punto()
    {
        var segundo = Path.Combine(_root, "segundo");
        var p = Plan(segundo);
        Runner(p).RunManual(force: true); // crea el repositorio
        BackupDestination.Init(segundo, Deployment.RepoId(p)!);
        Runner(p).RunManual(force: true); // punto nuevo, copiado al segundo en la misma corrida
        var repo = Deployment.RepoId(p)!;
        Assert.Equal(BackupDestination.TryOpen(_principal, repo)!.PointIds()[^1], BackupDestination.TryOpen(segundo, repo)!.PointIds()[^1]);

        Runner(p).RunScheduled(DateTimeOffset.Now);

        Assert.Equal([Path.GetFullPath(_principal)], _restoredFrom);
    }

    [Fact]
    public void Plan_invalido_se_anota_en_el_principal()
    {
        var repo = Guid.NewGuid().ToString();
        var dest = Path.Combine(_root, "otro-principal");
        BackupDestination.Init(dest, repo);
        var planFile = Path.Combine(_root, "database", "respaldos.json");
        File.WriteAllText(planFile, $$"""{ "destinos": { "principal": {{System.Text.Json.JsonSerializer.Serialize(dest)}} }, "recursos": { "cpuUmbralPct": 5 } }""");

        var ex = Assert.Throws<CliException>(() => new Deployment(_root).LoadBackupPlan());
        BackupRunner.RecordInvalidPlan(_root, ex.Message, DateTimeOffset.Now);

        var e = Assert.Single(History(dest));
        Assert.Equal(("corrida", "error"), (e.Job, e.Outcome));
        Assert.StartsWith("plan inválido", e.Detail);

        // Sin destino que abra con marcador (el de omisión no existe aquí), no se escribe nada.
        File.WriteAllText(planFile, "{ no es json");
        BackupRunner.RecordInvalidPlan(_root, "x", DateTimeOffset.Now);
        Assert.False(Directory.Exists(_principal));
    }

    /// <summary>Un punto copiado en los dos destinos.</summary>
    private (BackupPlan Plan, string Segundo, BackupDestination From, BackupDestination To) TwoDestinations()
    {
        var segundo = Path.Combine(_root, "segundo");
        var p = Plan(segundo);
        Runner(p).RunScheduled(DateTimeOffset.Now);
        var repo = Deployment.RepoId(p)!;
        var to = BackupDestination.Init(segundo, repo);
        Assert.Equal(0, Runner(p).RunSync(DateTimeOffset.Now));
        return (p, segundo, BackupDestination.TryOpen(_principal, repo)!, to);
    }

    [Fact]
    public void Sync_manual_queda_en_el_historial_y_quita_lo_pendiente()
    {
        var (_, _, _, to) = TwoDestinations();
        Assert.Single(to.PointIds());
        Assert.Equal("hecho", History(_principal).Last(e => e.Job == "sync").Outcome);
        Assert.False(BackupRunner.BuildState(History(_principal), hasSecond: true).State.SyncPending);
    }

    [Fact]
    public void Sync_manual_falla_si_no_hay_segundo_o_si_el_principal_esta_dañado()
    {
        var (p, segundo, from, _) = TwoDestinations();
        File.WriteAllText(Path.Combine(from.PointDir(from.PointIds()[0]), "manifiesto.json"), "{");
        Assert.Equal(1, Runner(p).RunSync(DateTimeOffset.Now));
        Assert.Equal("dañado", History(_principal).Last(e => e.Job == "sync").Outcome);

        Directory.Move(segundo, segundo + "-fuera");
        Assert.Equal(1, Runner(p).RunSync(DateTimeOffset.Now));
        Assert.Equal("pendiente", History(_principal).Last(e => e.Job == "sync").Outcome);
    }

    [Fact]
    public void Verify_manual_revisa_y_repara_tambien_el_segundo()
    {
        var (p, segundo, _, to) = TwoDestinations();
        var blob = to.BlobPath(to.ReadManifest(to.PointIds()[0])!.Documentos[0].Sha256);
        var good = File.ReadAllBytes(blob);
        File.WriteAllBytes(blob, new byte[good.Length]);

        Assert.Equal(0, Runner(p).RunVerify(full: true, DateTimeOffset.Now));
        Assert.Equal(good, File.ReadAllBytes(blob));

        Directory.Move(segundo, segundo + "-fuera"); // lo que no se revisó no se da por bueno
        Assert.Equal(1, Runner(p).RunVerify(full: true, DateTimeOffset.Now));
    }
}
