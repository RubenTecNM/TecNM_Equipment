using System.Text;
using TecnmCli;
using TecnmCli.Backups;

namespace TecnmInventario.Api.Tests.CliBackups;

[Collection("AtomicFilesFault")]
public sealed class RetentionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tecnm-ret-" + Guid.NewGuid().ToString("N"));
    private readonly BackupDestination _dest;
    private readonly DateTimeOffset _now = DateTimeOffset.Now;
    private static readonly TimeSpan Grace = TimeSpan.FromHours(24);

    public RetentionTests() => _dest = BackupDestination.Init(_root, "repo");

    public void Dispose()
    {
        AtomicFiles.Fault = null;
        Directory.Delete(_root, true);
    }

    // ---------- Keep ----------

    private static PointInfo P(DateTimeOffset created, string tipo = "programado", bool pinned = false) =>
        new(created.ToLocalTime().ToString("yyyyMMdd-HHmmss"), created, tipo, pinned);

    [Fact]
    public void Keep_abuelo_padre_hijo()
    {
        // Lunes 14-dic-2026 12:00 local; un punto diario a las 02:00 durante 120 días.
        var today = new DateTime(2026, 12, 14, 0, 0, 0, DateTimeKind.Local);
        var now = new DateTimeOffset(today.AddHours(12));
        var points = Enumerable.Range(0, 120).Select(i => P(new DateTimeOffset(today.AddDays(-i).AddHours(2)))).ToList();

        var keep = Retention.Keep(points, new RetentionPolicy(48, 7, 4, 6), now, null, null, null);

        string Id(int m, int d) => new DateTime(2026, m, d, 2, 0, 0).ToString("yyyyMMdd-HHmmss");
        var expected = new HashSet<string>
        {
            // 48 h (hoy y ayer) y 7 diarios: 8 al 14 de diciembre
            Id(12, 14), Id(12, 13), Id(12, 12), Id(12, 11), Id(12, 10), Id(12, 9), Id(12, 8),
            // 4 semanales ISO: 14 dic (semana en curso), 13 dic, 6 dic, 29 nov
            Id(12, 6), Id(11, 29),
            // mensuales: solo hay 5 meses con puntos (17 ago .. 14 dic): dic, 30 nov, 31 oct, 30 sep, 31 ago
            Id(11, 30), Id(10, 31), Id(9, 30), Id(8, 31),
        };
        Assert.Equal(expected.Order(), keep.Order());
    }

    [Fact]
    public void Keep_horas_todo_conserva_todos_los_recientes()
    {
        var points = Enumerable.Range(0, 10).Select(i => P(_now.AddHours(-i * 5))).ToList(); // 0..45 h
        var keep = Retention.Keep(points, new RetentionPolicy(48, 0, 0, 0), _now, null, null, null);
        Assert.Equal(10, keep.Count);
    }

    [Fact]
    public void Keep_nunca_suelta_protegidos()
    {
        var pinned = P(_now.AddDays(-200), pinned: true);
        var previo = P(_now.AddDays(-10), "previo-a-restaurar");
        var previoViejo = P(_now.AddDays(-40), "previo-a-actualizar");
        var verified = P(_now.AddDays(-90));
        var tested = P(_now.AddDays(-80));
        var restoring = P(_now.AddDays(-70));
        var plain = P(_now.AddDays(-60));
        var points = new[] { pinned, previo, previoViejo, verified, tested, restoring, plain };

        var keep = Retention.Keep(points, new RetentionPolicy(0, 0, 0, 0), _now, verified.Id, tested.Id, restoring.Id);

        Assert.Equal(new[] { pinned.Id, previo.Id, verified.Id, tested.Id, restoring.Id }.Order(), keep.Order());
    }

    // ---------- Collect ----------

    private static string Sha(string content) => AtomicFiles.Sha256Hex(new MemoryStream(Encoding.UTF8.GetBytes(content)));

    private string Blob(string content, TimeSpan age)
    {
        var sha = Sha(content);
        var path = _dest.BlobPath(sha);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow - age);
        return sha;
    }

    private static Manifest MakeManifest(string punto, DateTimeOffset created, params string[] shas)
    {
        var docs = shas.Select((s, i) => new ManifestDoc($"doc{i}.pdf", s, 1)).ToList();
        return Manifest.Seal(new Manifest(1, punto, "programado", created, "1", "1",
            new ManifestDb("base.dump", 5, Sha("PGDMP"), 1, docs.Count), docs, ""));
    }

    private string Point(DateTimeOffset created, params string[] shas)
    {
        var id = created.ToLocalTime().ToString("yyyyMMdd-HHmmss");
        Directory.CreateDirectory(_dest.PointDir(id));
        File.WriteAllText(Path.Combine(_dest.PointDir(id), "base.dump"), "PGDMP");
        _dest.PublishManifest(MakeManifest(id, created, shas));
        return id;
    }

    /// <summary>Carpeta de puntos con un manifiesto sellado cuyo "punto" es otro (copia a mano, manipulación).</summary>
    private string ForeignManifest(string folder, string punto, DateTimeOffset created, params string[] shas)
    {
        var dir = Path.Combine(_root, "puntos", folder);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "base.dump"), "PGDMP");
        File.WriteAllText(Path.Combine(dir, "manifiesto.json"), MakeManifest(punto, created, shas).ToJson());
        return dir;
    }

    private GcReport Collect(TimeSpan? wait = null) =>
        Retention.Collect(_dest, new RetentionPolicy(48, 0, 0, 0), _now, Grace, null, null, wait);

    private static void Age(string path, TimeSpan age)
    {
        if (Directory.Exists(path))
        {
            foreach (var f in Directory.EnumerateFiles(path)) File.SetLastWriteTimeUtc(f, DateTime.UtcNow - age);
            Directory.SetLastWriteTimeUtc(path, DateTime.UtcNow - age);
        }
        else File.SetLastWriteTimeUtc(path, DateTime.UtcNow - age);
    }

    [Fact]
    public void Collect_no_borra_blob_compartido()
    {
        var shared = Blob("compartido", TimeSpan.FromDays(30));
        var onlyOld = Blob("solo-viejo", TimeSpan.FromDays(30));
        var newId = Point(_now.AddHours(-1), shared);
        var oldId = Point(_now.AddDays(-10), shared, onlyOld);

        var r = Collect();

        Assert.Equal(1, r.PointsRemoved);
        Assert.Equal(1, r.BlobsRemoved);
        Assert.Equal("solo-viejo".Length, r.BytesFreed);
        Assert.Null(r.SkippedReason);
        Assert.True(_dest.HasBlob(shared));
        Assert.False(_dest.HasBlob(onlyOld));
        Assert.Equal([newId], _dest.PointIds());
        Assert.False(Directory.Exists(_dest.PointDir(oldId)));
    }

    [Fact]
    public void Collect_respeta_gracia()
    {
        Point(_now);
        var fresh = Blob("en-curso", TimeSpan.FromHours(1));
        var stale = Blob("huerfano", TimeSpan.FromHours(25));
        Directory.CreateDirectory(_dest.TmpDir);
        var tmpFresh = Path.Combine(_dest.TmpDir, "a"); File.WriteAllText(tmpFresh, "x"); Age(tmpFresh, TimeSpan.FromHours(1));
        var tmpStale = Path.Combine(_dest.TmpDir, "b"); File.WriteAllText(tmpStale, "x"); Age(tmpStale, TimeSpan.FromHours(25));

        var r = Collect();

        Assert.Equal(1, r.BlobsRemoved);
        Assert.True(_dest.HasBlob(fresh));
        Assert.False(_dest.HasBlob(stale));
        Assert.True(File.Exists(tmpFresh));
        Assert.False(File.Exists(tmpStale));
    }

    [Fact]
    public void Collect_borra_restos_de_punto_cortado_solo_tras_la_gracia()
    {
        var keep = Point(_now);
        string Leftover(string id, TimeSpan age)
        {
            var dir = _dest.PointDir(id);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "base.dump"), "PGDMP");
            File.WriteAllText(Path.Combine(dir, "LEEME.txt"), "x");
            Age(dir, age);
            return dir;
        }
        var stale = Leftover("20261101-020000", TimeSpan.FromHours(25));
        var fresh = Leftover("20261213-020000", TimeSpan.FromHours(1));
        var foreign = Path.Combine(_root, "puntos", "no-es-un-punto");
        Directory.CreateDirectory(foreign);
        Age(foreign, TimeSpan.FromDays(100));

        var r = Collect();

        Assert.Equal(0, r.PointsRemoved);
        Assert.False(Directory.Exists(stale));
        Assert.True(Directory.Exists(fresh));
        Assert.True(Directory.Exists(foreign));
        Assert.Equal([keep], _dest.PointIds());
    }

    [Fact]
    public void Collect_no_toca_archivos_ajenos_al_formato_en_almacen()
    {
        Point(_now);
        var dir = Path.Combine(_root, "almacen", "zz");
        Directory.CreateDirectory(dir);
        var foreign = Path.Combine(dir, "notas.txt");
        File.WriteAllText(foreign, "x");
        Age(foreign, TimeSpan.FromDays(100));
        var misplaced = Sha("mal-ubicado");
        var wrongDir = Path.Combine(_root, "almacen", misplaced.StartsWith("00") ? "01" : "00", misplaced);
        Directory.CreateDirectory(Path.GetDirectoryName(wrongDir)!);
        File.WriteAllText(wrongDir, "x");
        Age(wrongDir, TimeSpan.FromDays(100));

        var r = Collect();

        Assert.Equal(0, r.BlobsRemoved);
        Assert.True(File.Exists(foreign));
        Assert.True(File.Exists(wrongDir));
    }

    [Fact]
    public void Collect_no_barre_si_un_manifiesto_esta_dañado()
    {
        var named = Blob("nombrado", TimeSpan.FromDays(30));
        var orphan = Blob("huerfano", TimeSpan.FromDays(30));
        Point(_now, named);
        var damaged = Point(_now.AddHours(-2), named);
        var oldDamaged = Point(_now.AddDays(-20), named);
        File.WriteAllText(Path.Combine(_dest.PointDir(damaged), "manifiesto.json"), "{");
        File.WriteAllText(Path.Combine(_dest.PointDir(oldDamaged), "manifiesto.json"), "{\"formato\":1}");

        var r = Collect();

        Assert.Equal(0, r.BlobsRemoved);
        Assert.False(string.IsNullOrWhiteSpace(r.SkippedReason));
        Assert.True(_dest.HasBlob(orphan));
        Assert.True(_dest.HasBlob(named));
        Assert.True(Directory.Exists(_dest.PointDir(damaged)));
        Assert.True(Directory.Exists(_dest.PointDir(oldDamaged)));
    }

    [Fact]
    public void Collect_espera_el_candado()
    {
        var orphan = Blob("huerfano", TimeSpan.FromDays(30));
        var oldId = Point(_now.AddDays(-10));
        using (_dest.Lock(TimeSpan.Zero))
            Assert.Throws<BackupBusyException>(() => Collect(TimeSpan.FromMilliseconds(300)));
        Assert.True(_dest.HasBlob(orphan));
        Assert.Equal([oldId], _dest.PointIds());
    }

    [Fact]
    public void Collect_cortado_a_media_barrida_se_completa_despues()
    {
        var named = Enumerable.Range(0, 3).Select(i => Blob("nombrado" + i, TimeSpan.FromDays(30))).ToArray();
        var orphans = Enumerable.Range(0, 4).Select(i => Blob("huerfano" + i, TimeSpan.FromDays(30))).ToArray();
        Point(_now, named);
        var cuts = 0;
        AtomicFiles.Fault = s => { if (s == "gc:sweep" && cuts++ == 0) throw new IOException("corte"); };

        Assert.Throws<IOException>(() => Collect());
        AtomicFiles.Fault = null;
        Assert.Equal(3, orphans.Count(_dest.HasBlob));

        var r = Collect();

        Assert.Equal(3, r.BlobsRemoved);
        Assert.All(orphans, o => Assert.False(_dest.HasBlob(o)));
        Assert.All(named, n => Assert.True(_dest.HasBlob(n)));
    }

    [Fact]
    public void Collect_cortado_tras_borrar_manifiestos_se_completa_despues()
    {
        var onlyOld = Blob("solo-viejo", TimeSpan.FromDays(30));
        var oldId = Point(_now.AddDays(-10), onlyOld);
        Point(_now);
        AtomicFiles.Fault = s => { if (s == "gc:after-manifests") throw new IOException("corte"); };

        Assert.Throws<IOException>(() => Collect());
        AtomicFiles.Fault = null;
        Assert.False(Directory.Exists(_dest.PointDir(oldId)));
        Assert.True(_dest.HasBlob(onlyOld));

        Assert.Equal(1, Collect().BlobsRemoved);
        Assert.False(_dest.HasBlob(onlyOld));
    }

    [Fact]
    public void Collect_carpeta_copiada_no_se_borra_y_no_barre()
    {
        var onlyOld = Blob("solo-viejo", TimeSpan.FromDays(30));
        var orphan = Blob("huerfano", TimeSpan.FromDays(30));
        var oldId = Point(_now.AddDays(-10), onlyOld);
        Point(_now);
        var copy = _dest.PointDir(oldId + " - copia");
        Directory.CreateDirectory(copy);
        foreach (var f in Directory.EnumerateFiles(_dest.PointDir(oldId))) File.Copy(f, Path.Combine(copy, Path.GetFileName(f)));

        var r = Collect();

        Assert.Equal(1, r.PointsRemoved); // el original sí sale: es un punto válido fuera de la retención
        Assert.False(Directory.Exists(_dest.PointDir(oldId)));
        Assert.True(Directory.Exists(copy));
        Assert.Equal(0, r.BlobsRemoved);
        Assert.NotNull(r.SkippedReason);
        Assert.True(_dest.HasBlob(onlyOld));
        Assert.True(_dest.HasBlob(orphan));

        var again = Collect(); // la copia no hace fallar las corridas siguientes
        Assert.True(Directory.Exists(copy));
        Assert.NotNull(again.SkippedReason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Collect_manifiesto_que_apunta_fuera_no_borra_nada_ajeno(bool absolute)
    {
        var victim = Path.Combine(Path.GetDirectoryName(_root)!, "tecnm-victima-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(victim);
        File.WriteAllText(Path.Combine(victim, "dato.txt"), "x");
        try
        {
            var kept = Point(_now);
            var orphan = Blob("huerfano", TimeSpan.FromDays(30));
            var punto = absolute ? victim : Path.Combine("..", "..", Path.GetFileName(victim));
            var dir = ForeignManifest("20261101-020000", punto, _now.AddDays(-40));
            var dir2 = ForeignManifest("20261102-020000", kept, _now.AddDays(-40)); // dice ser un punto retenido

            var r = Collect();

            Assert.True(File.Exists(Path.Combine(victim, "dato.txt")));
            Assert.True(Directory.Exists(dir));
            Assert.True(Directory.Exists(dir2));
            Assert.Equal(["20261101-020000", "20261102-020000", kept], _dest.PointIds());
            Assert.Equal(0, r.PointsRemoved);
            Assert.Equal(0, r.BlobsRemoved);
            Assert.NotNull(r.SkippedReason);
            Assert.True(_dest.HasBlob(orphan));
        }
        finally { Directory.Delete(victim, true); }
    }

    [Fact]
    public void Collect_punto_ilegible_impide_el_barrido()
    {
        var unique = Blob("solo-de-este", TimeSpan.FromDays(30));
        Point(_now);
        var unreadable = Point(_now.AddHours(-3), unique);
        AtomicFiles.Fault = s => { if (s == "gc:read-manifest:" + unreadable) throw new IOException("acceso denegado"); };

        var r = Collect();

        Assert.Equal(0, r.BlobsRemoved);
        Assert.NotNull(r.SkippedReason);
        Assert.True(_dest.HasBlob(unique));
        Assert.True(Directory.Exists(_dest.PointDir(unreadable)));
    }

    [Fact]
    public void Collect_cuarentena_usa_la_fecha_del_nombre()
    {
        Point(_now);
        var q = Path.Combine(_root, "cuarentena");
        Directory.CreateDirectory(q);
        string Q(string name, TimeSpan writeAge)
        {
            var path = Path.Combine(q, name);
            File.WriteAllText(path, "x");
            Age(path, writeAge);
            return path;
        }
        var today = Q(Retention.QuarantineName(_now, "abc"), TimeSpan.FromDays(100)); // copiado: fecha de archivo vieja
        var recent = Q(Retention.QuarantineName(_now.AddDays(-29), "def"), TimeSpan.FromDays(100));
        var old = Q(Retention.QuarantineName(_now.AddDays(-31), "ghi"), TimeSpan.Zero);
        var noPrefix = Q("sin-fecha", TimeSpan.FromDays(100));

        Collect();

        Assert.True(File.Exists(today));
        Assert.True(File.Exists(recent));
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(noPrefix));
    }

    [Fact]
    public void Collect_sin_marcador_no_borra_nada()
    {
        var orphan = Blob("huerfano", TimeSpan.FromDays(30));
        var oldId = Point(_now.AddDays(-10));
        File.WriteAllText(Path.Combine(_root, BackupDestination.MarkerName), "{\"repoId\":\"otro\",\"formato\":1}");

        Assert.Throws<CliException>(() => Collect());

        Assert.True(_dest.HasBlob(orphan));
        Assert.Equal([oldId], _dest.PointIds());
    }

    [Fact]
    public void Collect_una_carpeta_que_no_se_puede_borrar_no_detiene_el_resto()
    {
        var a = Point(_now.AddDays(-10));
        var b = Point(_now.AddDays(-11));
        Point(_now);
        AtomicFiles.Fault = s => { if (s == "gc:delete-point:" + a) throw new IOException("archivo en uso"); };

        var r = Collect();

        Assert.Equal(1, r.Failed);
        Assert.Equal(2, r.PointsRemoved);
        Assert.False(Directory.Exists(_dest.PointDir(b)));
        Assert.True(Directory.Exists(_dest.PointDir(a)));
        Assert.False(File.Exists(Path.Combine(_dest.PointDir(a), "manifiesto.json"))); // ya no es un punto: queda como resto
    }

    [Fact]
    public void Collect_manifiesto_con_mayusculas_no_es_un_resto()
    {
        var blob = Blob("de-este", TimeSpan.FromDays(30));
        var id = Point(_now.AddHours(-1), blob);
        var dir = _dest.PointDir(id);
        var upper = Path.Combine(dir, "MANIFIESTO.JSON");
        File.Move(Path.Combine(dir, "manifiesto.json"), Path.Combine(dir, "m.tmp"));
        File.Move(Path.Combine(dir, "m.tmp"), upper);
        Age(dir, TimeSpan.FromDays(30)); // con edad de resto si no se reconociera el manifiesto

        Collect();

        Assert.True(File.Exists(upper));
        Assert.True(_dest.HasBlob(blob));
    }

    [Fact]
    public void Collect_fijado_en_minusculas_se_conserva()
    {
        var id = Point(_now.AddDays(-10));
        File.WriteAllText(Path.Combine(_dest.PointDir(id), "fijado"), "fijado\n");

        var r = Collect();

        Assert.Equal(0, r.PointsRemoved);
        Assert.True(File.Exists(Path.Combine(_dest.PointDir(id), "manifiesto.json")));
    }
}
