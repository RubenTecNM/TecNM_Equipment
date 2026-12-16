using TecnmCli;
using TecnmCli.Backups;

namespace TecnmInventario.Api.Tests.CliBackups;

[Collection("AtomicFilesFault")]
public sealed class SyncerTests : IDisposable
{
    private readonly string _fromRoot = Path.Combine(Path.GetTempPath(), "tecnm-sync-a-" + Guid.NewGuid().ToString("N"));
    private readonly string _toRoot = Path.Combine(Path.GetTempPath(), "tecnm-sync-b-" + Guid.NewGuid().ToString("N"));
    private readonly BackupDestination _from;
    private readonly BackupDestination _to;
    private readonly FakeBackupSource _src = new();
    private static readonly RetentionPolicy Policy = new(48, 7, 4, 6);
    private DateTimeOffset _now = new(2026, 12, 14, 2, 0, 0, TimeSpan.FromHours(-6));

    public SyncerTests()
    {
        _from = BackupDestination.Init(_fromRoot, "repo");
        _to = BackupDestination.Init(_toRoot, "repo");
    }

    public void Dispose()
    {
        AtomicFiles.Fault = null;
        foreach (var r in new[] { _fromRoot, _toRoot }) if (Directory.Exists(r)) Directory.Delete(r, true);
    }

    private string Take()
    {
        _src.AuditId++;
        return new PointWriter(_from, _src, new DocumentIndex(Path.Combine(_fromRoot, "indice.json")),
            new BackupHistory(Path.Combine(_fromRoot, "historial.jsonl")), () => _now = _now.AddMinutes(1),
            TimeSpan.FromSeconds(1)).TakePoint("programado").PointId!;
    }

    private SyncReport Sync() => Syncer.Sync(_from, _to, Policy, lockWait: TimeSpan.FromSeconds(1), now: _now);

    // Sin ventanas de retención y un día después: todo punto no protegido vence en la limpieza del segundo.
    private static readonly RetentionPolicy NoKeep = new(0, 0, 0, 0);
    private SyncReport SyncExpiring(string? verified = null, string? restored = null) =>
        Syncer.Sync(_from, _to, NoKeep, lockWait: TimeSpan.FromSeconds(1), now: _now.AddDays(1),
            lastFullyVerified: verified, lastTestRestored: restored);

    private void AssertPointIntact(string id)
    {
        var m = _to.ReadManifest(id);
        Assert.NotNull(m);
        Assert.Equal(m.Base.Sha256, ShaFile(Path.Combine(_to.PointDir(id), m.Base.Archivo)));
        foreach (var d in m.Documentos) Assert.Equal(d.Sha256, ShaFile(_to.BlobPath(d.Sha256)));
    }

    private static string Sha(byte[] b) => AtomicFiles.Sha256Hex(new MemoryStream(b));
    private static string ShaFile(string p) { using var f = File.OpenRead(p); return AtomicFiles.Sha256Hex(f); }
    private string ShaOf(string key) => Sha(_src.Files[key].Data);

    private static List<string> Tree(string root) =>
        [.. Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(f => Path.GetFileName(f) != ".candado").Select(f => f + ":" + new FileInfo(f).Length).Order()];

    private void ThreeDocs()
    {
        _src.Add("a.pdf", "documento a", 1);
        _src.Add("b.jpg", "documento b", 2);
        _src.Add("c.png", "documento c", 3);
    }

    [Fact]
    public void Sync_copia_todo_y_cada_destino_restaura_solo()
    {
        ThreeDocs();
        var p1 = Take();
        _src.Add("d.pdf", "documento d", 4);
        var p2 = Take();

        var r = Sync();

        Assert.Null(r.SkippedReason);
        Assert.Equal(2, r.PointsCopied);
        Assert.Equal(6, r.FilesCopied); // 2 dumps + 4 blobs
        Assert.Empty(r.Damaged);
        foreach (var id in new[] { p1, p2 })
            Assert.Equal(File.ReadAllBytes(Path.Combine(_from.PointDir(id), "manifiesto.json")),
                File.ReadAllBytes(Path.Combine(_to.PointDir(id), "manifiesto.json")));

        Directory.Delete(_fromRoot, true);

        Assert.Equal([p1, p2], _to.PointIds());
        foreach (var id in _to.PointIds())
        {
            var m = _to.ReadManifest(id);
            Assert.NotNull(m);
            Assert.Equal(m.Base.Sha256, ShaFile(Path.Combine(_to.PointDir(id), m.Base.Archivo)));
            Assert.True(File.Exists(Path.Combine(_to.PointDir(id), "LEEME.txt")));
            foreach (var d in m.Documentos) Assert.Equal(d.Sha256, ShaFile(_to.BlobPath(d.Sha256)));
        }
    }

    [Fact]
    public void Sync_solo_copia_lo_que_falta()
    {
        ThreeDocs();
        Take();
        Sync();
        // Resto viejo en .tmp/: si la limpieza del segundo corre (sin candado propio tomado), lo borra.
        Directory.CreateDirectory(_to.TmpDir);
        var stale = Path.Combine(_to.TmpDir, "resto");
        File.WriteAllText(stale, "x");
        File.SetLastWriteTimeUtc(stale, _now.UtcDateTime.AddDays(-2));

        var r = Sync();

        Assert.Null(r.SkippedReason);
        Assert.Equal((0, 0, 0L), (r.PointsCopied, r.FilesCopied, r.Bytes));
        Assert.False(File.Exists(stale));
    }

    [Fact]
    public void Sync_no_propaga_blob_dañado()
    {
        ThreeDocs();
        var id = Take();
        var sha = ShaOf("a.pdf");
        var blob = _from.BlobPath(sha);
        var bytes = File.ReadAllBytes(blob);
        bytes[0] ^= 0xFF;
        File.WriteAllBytes(blob, bytes);

        var r = Sync();

        Assert.False(File.Exists(_to.BlobPath(sha)));
        Assert.Empty(_to.PointIds());
        Assert.Equal(0, r.PointsCopied);
        Assert.Contains(r.Damaged, x => x.Contains(sha) && x.Contains(id));
        Assert.Empty(Directory.Exists(_to.TmpDir) ? Directory.EnumerateFiles(_to.TmpDir) : []);
    }

    [Fact]
    public void Sync_no_copia_punto_con_manifiesto_dañado()
    {
        ThreeDocs();
        var id = Take();
        var mf = Path.Combine(_from.PointDir(id), "manifiesto.json");
        File.WriteAllText(mf, File.ReadAllText(mf).Replace("programado", "manual"));

        var r = Sync();

        Assert.Contains("puntos/" + id, r.Damaged);
        Assert.Empty(_to.PointIds());
    }

    [Fact]
    public void Sync_reemplaza_dañado_del_destino_via_cuarentena()
    {
        ThreeDocs();
        Take();
        Sync();
        var sha = ShaOf("a.pdf");
        File.AppendAllText(_to.BlobPath(sha), "basura");
        _src.Add("d.pdf", "documento d", 4);
        var p2 = Take();

        var r = Sync();

        Assert.Null(r.SkippedReason);
        Assert.NotNull(_to.ReadManifest(p2));
        Assert.Equal(sha, ShaFile(_to.BlobPath(sha)));
        var q = Assert.Single(Directory.GetFiles(Path.Combine(_toRoot, "cuarentena")));
        Assert.EndsWith("-" + sha, q);
        Assert.NotEqual(sha, ShaFile(q));
    }

    [Fact]
    public void CopyVerified_mismo_tamaño_otro_contenido_va_a_cuarentena()
    {
        var src = Path.Combine(_fromRoot, "x.bin");
        File.WriteAllText(src, "contenido bueno");
        var sha = ShaFile(src);
        var dst = _to.BlobPath(sha);
        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
        File.WriteAllText(dst, "contenido malo!");

        Assert.True(Syncer.CopyVerified(src, sha, _to, dst));
        Assert.Equal(sha, ShaFile(dst));
        Assert.Single(Directory.GetFiles(Path.Combine(_toRoot, "cuarentena")));

        Assert.False(Syncer.CopyVerified(src, new string('0', 64), _to, _to.BlobPath(new string('0', 64))));
        Assert.False(File.Exists(_to.BlobPath(new string('0', 64))));
    }

    [Theory]
    [InlineData("sync:after-blob")]
    [InlineData("sync:before-manifest")]
    public void Sync_cortado_se_reanuda(string stage)
    {
        ThreeDocs();
        var id = Take();
        // Corte del proceso (no de E/S): sale de Sync tal cual, no se disfraza de "destino no disponible".
        AtomicFiles.Fault = s => { if (s == stage) throw new InvalidOperationException("corte"); };

        Assert.Throws<InvalidOperationException>(() => Sync());

        Assert.Empty(_to.PointIds());
        AtomicFiles.Fault = null;
        var r = Sync();
        Assert.Null(r.SkippedReason);
        Assert.Equal(1, r.PointsCopied);
        AssertPointIntact(id);
    }

    [Fact]
    public void Sync_sin_espacio_no_escribe()
    {
        ThreeDocs();
        Take();
        var before = Tree(_toRoot);
        _to.FreeBytesOverride = () => 10;

        var r = Sync();

        Assert.Equal("sin espacio: faltan 1 MB", r.SkippedReason); // lo que falta, no lo requerido
        Assert.Equal(before, Tree(_toRoot));
    }

    [Fact]
    public void Sync_respeta_margen_de_espacio()
    {
        ThreeDocs();
        var id = Take();
        var m = _from.ReadManifest(id)!;
        var required = m.Base.Bytes + m.Documentos.Sum(d => d.Bytes)
            + new FileInfo(Path.Combine(_from.PointDir(id), "manifiesto.json")).Length;
        _to.FreeBytesOverride = () => required; // cabe justo, pero no con el 10 %

        Assert.Contains("sin espacio", Sync().SkippedReason);

        _to.FreeBytesOverride = () => (long)Math.Ceiling(required * 1.10);
        Assert.Null(Sync().SkippedReason);
    }

    [Fact]
    public void Sync_destino_desconectado()
    {
        ThreeDocs();
        Take();
        File.Delete(Path.Combine(_toRoot, BackupDestination.MarkerName));
        var before = Directory.EnumerateFileSystemEntries(_toRoot, "*", SearchOption.AllDirectories).Order().ToList();

        var r = Sync();

        Assert.Equal("segundo destino no disponible", r.SkippedReason);
        Assert.Equal(before, Directory.EnumerateFileSystemEntries(_toRoot, "*", SearchOption.AllDirectories).Order().ToList());
    }

    [Fact]
    public void Sync_principal_ilegible_no_bloquea_puntos_nuevos()
    {
        ThreeDocs();
        var p1 = Take();
        var shaA = ShaOf("a.pdf");
        _src.Files.Remove("a.pdf");
        _src.Add("d.pdf", "documento d", 4);
        var p2 = Take();
        AtomicFiles.Fault = s => { if (s.StartsWith("sync:read-source:") && s.EndsWith(shaA)) throw new IOException("CRC"); };

        var r = Sync();

        Assert.Null(r.SkippedReason);
        Assert.Contains(r.Damaged, x => x.StartsWith(p1 + ": ") && x.Contains(shaA) && x.EndsWith("ilegible en el principal"));
        Assert.Null(_to.ReadManifest(p1));
        Assert.Equal(1, r.PointsCopied);
        AssertPointIntact(p2);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_to.TmpDir)); // sin temporales a medias que llenen la USB
    }

    [Fact]
    public void Sync_principal_sin_permiso_de_lectura_es_daño_del_principal()
    {
        ThreeDocs();
        var id = Take();
        var shaA = ShaOf("a.pdf");
        AtomicFiles.Fault = s => { if (s.StartsWith("sync:read-source:") && s.EndsWith(shaA)) throw new UnauthorizedAccessException("acceso denegado"); };

        var r = Sync();

        Assert.Null(r.SkippedReason);
        Assert.Contains(r.Damaged, x => x.StartsWith(id + ": ") && x.Contains(shaA) && x.EndsWith("ilegible en el principal"));
    }

    [Fact]
    public void Sync_respeta_puntos_protegidos_en_el_segundo()
    {
        ThreeDocs();
        var p1 = Take();
        _src.Add("d.pdf", "documento d", 4);
        var p2 = Take();
        _src.Add("e.pdf", "documento e", 5);
        var p3 = Take();

        var r = SyncExpiring(verified: p1, restored: p2);

        Assert.Null(r.SkippedReason);
        Assert.Equal(3, r.PointsCopied);
        Assert.Equal([p1, p2], _to.PointIds()); // p3 venció: la limpieza corrió, p1 y p2 estaban protegidos
    }

    [Fact]
    public void Sync_con_dañados_no_limpia_el_segundo()
    {
        ThreeDocs();
        var p1 = Take();
        Sync();
        _src.Add("d.pdf", "documento d", 4);
        var p2 = Take();
        var blob = _from.BlobPath(ShaOf("d.pdf"));
        var bytes = File.ReadAllBytes(blob);
        bytes[0] ^= 0xFF;
        File.WriteAllBytes(blob, bytes);

        var r = SyncExpiring();

        Assert.NotEmpty(r.Damaged);
        Assert.Equal([p1], _to.PointIds()); // vencido, pero la limpieza no corre tras una corrida incompleta
        Assert.Null(_to.ReadManifest(p2));
    }

    [Fact]
    public void Sync_error_de_escritura_detiene_sin_publicar()
    {
        ThreeDocs();
        var id = Take();
        AtomicFiles.Fault = s => { if (s == "stage") throw new InvalidDataException("relectura distinta"); };

        var r = Sync();

        Assert.Equal($"error de escritura en el segundo destino: puntos/{id}/base.dump", r.SkippedReason);
        Assert.Empty(_to.PointIds());
    }

    [Fact]
    public void Sync_ignora_marcador_perdido_durante_la_limpieza()
    {
        ThreeDocs();
        var id = Take();
        AtomicFiles.Fault = s =>
        {
            if (s.StartsWith("gc:")) throw new CliException(ExitCodes.Usage, "BACKUP_DEST_NO_MARKER", "sin marcador");
        };

        var r = Sync();

        Assert.Null(r.SkippedReason);
        Assert.NotNull(_to.ReadManifest(id));
    }

    [Fact]
    public void Sync_lleva_FIJADO_al_segundo_y_lo_quita_al_soltar()
    {
        ThreeDocs();
        var id = Take();
        Sync();
        Assert.False(_to.IsPinned(id));

        _from.Pin(id, true);
        Sync(); // el punto ya estaba en el segundo: solo cambia FIJADO
        Assert.True(_to.IsPinned(id));

        _from.Pin(id, false);
        Sync();
        Assert.False(_to.IsPinned(id));
    }

    [Fact]
    public void Punto_fijado_en_el_principal_no_se_borra_del_segundo()
    {
        ThreeDocs();
        var id = Take();
        _from.Pin(id, true);

        var r = SyncExpiring(); // copia el punto y limpia el segundo un día después sin ventanas de retención

        Assert.Null(r.SkippedReason);
        AssertPointIntact(id);
        Assert.True(_to.IsPinned(id));
    }

    [Fact]
    public void Limpieza_del_segundo_respeta_los_fijados_del_principal_aunque_falte_FIJADO()
    {
        ThreeDocs();
        var id = Take();
        Sync();
        Assert.False(_to.IsPinned(id));

        Retention.Collect(_to, NoKeep, _now.AddDays(1), TimeSpan.FromHours(24), null, null, TimeSpan.FromSeconds(1),
            alsoPinned: new HashSet<string> { id });
        AssertPointIntact(id);

        Retention.Collect(_to, NoKeep, _now.AddDays(1), TimeSpan.FromHours(24), null, null, TimeSpan.FromSeconds(1));
        Assert.Null(_to.ReadManifest(id)); // sin la protección, vence
    }

    [Fact]
    public void Fijar_avisa_si_el_segundo_aun_no_tiene_el_punto()
    {
        ThreeDocs();
        var id = Take();
        var root = Path.Combine(Path.GetTempPath(), "tecnm-pin-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "database"));
            File.WriteAllText(Path.Combine(root, "database", "respaldos.json"),
                (BackupPlan.Default with { Destinos = new Destinations(_fromRoot, _toRoot, 2) }).ToJson());
            var d = new Deployment(root);

            var notes = TecnmCli.Ui.Capture(() => d.PinPoint(id, true));
            Assert.True(_from.IsPinned(id));
            Assert.Contains(notes, n => n.Text.Contains("se copiará al segundo en la próxima sincronización"));

            Sync();
            Assert.True(_to.IsPinned(id));
            notes = TecnmCli.Ui.Capture(() => d.PinPoint(id, false));
            Assert.False(_from.IsPinned(id));
            Assert.False(_to.IsPinned(id));
            Assert.DoesNotContain(notes, n => n.Text.Contains("se copiará"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Si_no_se_puede_leer_el_punto_del_principal_cuenta_como_fijado()
    {
        ThreeDocs();
        var pinned = Take();
        _src.Add("d.pdf", "documento d", 4);
        var loose = Take();
        _from.Pin(pinned, true);
        Sync();
        Assert.True(_to.IsPinned(pinned));
        Assert.False(_to.IsPinned(loose));

        AtomicFiles.Fault = s => { if (s.StartsWith("sync:read-pin:", StringComparison.Ordinal)) throw new IOException("lectura fallida"); };
        try { Assert.Null(SyncExpiring().SkippedReason); }
        finally { AtomicFiles.Fault = null; }

        AssertPointIntact(pinned);
        Assert.True(_to.IsPinned(pinned)); // ante la duda no se quita
        AssertPointIntact(loose); // ante la duda la limpieza del segundo no lo vence
        Assert.False(_to.IsPinned(loose)); // ni se inventa un FIJADO
    }
}
