using TecnmCli.Backups;

namespace TecnmInventario.Api.Tests.CliBackups;

[Collection("AtomicFilesFault")]
public sealed class VerifierTests : IDisposable
{
    private readonly string _aRoot = Path.Combine(Path.GetTempPath(), "tecnm-verify-a-" + Guid.NewGuid().ToString("N"));
    private readonly string _bRoot = Path.Combine(Path.GetTempPath(), "tecnm-verify-b-" + Guid.NewGuid().ToString("N"));
    private readonly BackupDestination _a;
    private readonly BackupDestination _b;
    private readonly FakeBackupSource _src = new();
    private DateTimeOffset _now = new(2026, 12, 14, 2, 0, 0, TimeSpan.FromHours(-6));
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(1);

    public VerifierTests()
    {
        _a = BackupDestination.Init(_aRoot, "repo");
        _b = BackupDestination.Init(_bRoot, "repo");
        _src.Add("a.pdf", "documento a", 1);
        _src.Add("b.jpg", "documento b", 2);
    }

    public void Dispose()
    {
        AtomicFiles.Fault = null;
        foreach (var r in new[] { _aRoot, _bRoot }) if (Directory.Exists(r)) Directory.Delete(r, true);
    }

    private string Take()
    {
        _src.AuditId++;
        return new PointWriter(_a, _src, new DocumentIndex(Path.Combine(_aRoot, "indice.json")),
            new BackupHistory(Path.Combine(_aRoot, "historial.jsonl")), () => _now = _now.AddMinutes(1),
            Wait).TakePoint("programado").PointId!;
    }

    /// <summary>Un punto en A copiado a B.</summary>
    private string TakeAndSync()
    {
        var id = Take();
        var r = Syncer.Sync(_a, _b, new RetentionPolicy(48, 7, 4, 6), lockWait: Wait, now: _now);
        Assert.Empty(r.Damaged);
        return id;
    }

    private VerifyReport Verify(BackupDestination d, BackupDestination? other, bool full) =>
        Verifier.Verify(d, other, full, Wait, _now);

    private static string ShaFile(string p) { using var f = File.OpenRead(p); return AtomicFiles.Sha256Hex(f); }
    private string ShaOf(string key) => AtomicFiles.Sha256Hex(new MemoryStream(_src.Files[key].Data));

    private static void Flip(string path)
    {
        var bytes = File.ReadAllBytes(path);
        bytes[0] ^= 0xFF;
        File.WriteAllBytes(path, bytes);
    }

    private static string Dump(BackupDestination d, string id) => Path.Combine(d.PointDir(id), "base.dump");

    private static IEnumerable<string> Quarantine(BackupDestination d)
    {
        var q = Path.Combine(d.Root, "cuarentena");
        return Directory.Exists(q) ? Directory.EnumerateFiles(q) : [];
    }

    // Contenido de todo el destino menos lo que Verify escribe a propósito (candado e historial).
    private static List<string> Tree(string root) =>
        [.. Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(f => Path.GetFileName(f) is not ".candado" and not "historial.jsonl")
            .Select(f => f + ":" + ShaFile(f)).Order()];

    [Fact]
    public void Verify_full_detecta_y_repara_desde_el_otro()
    {
        var id = TakeAndSync();
        var blob = _a.BlobPath(ShaOf("a.pdf"));
        Flip(blob);
        Flip(Dump(_a, id));

        var r = Verify(_a, _b, full: true);

        Assert.Empty(r.DamagedPoints);
        Assert.Equal(1, r.Repaired);
        Assert.Equal(ShaOf("a.pdf"), ShaFile(blob));
        Assert.True(Verifier.VerifyPoint(_a, _a.ReadManifest(id)!));
        Assert.Equal(2, Quarantine(_a).Count());
        var h = new BackupHistory(Path.Combine(_aRoot, "historial.jsonl")).Read().Last();
        Assert.Equal(("verify-completa", "hecho"), (h.Job, h.Outcome));
    }

    [Fact]
    public void Verify_no_repara_con_copia_dañada()
    {
        var id = TakeAndSync();
        Flip(_a.BlobPath(ShaOf("a.pdf")));
        Flip(_b.BlobPath(ShaOf("a.pdf")));
        var before = (Tree(_aRoot), Tree(_bRoot));

        var r = Verify(_a, _b, full: true);

        Assert.Equal([id], r.DamagedPoints);
        Assert.Equal(0, r.Repaired);
        Assert.Equal(before.Item1, Tree(_aRoot));
        Assert.Equal(before.Item2, Tree(_bRoot));
        var h = new BackupHistory(Path.Combine(_aRoot, "historial.jsonl")).Read().Last();
        Assert.Equal(("verify-completa", "dañado"), (h.Job, h.Outcome));
        Assert.Contains(id, h.Detail);
    }

    [Fact]
    public void Verify_rapido_detecta_manifiesto_truncado()
    {
        var id = Take();
        var mf = Path.Combine(_a.PointDir(id), "manifiesto.json");
        var bytes = File.ReadAllBytes(mf);
        File.WriteAllBytes(mf, bytes[..(bytes.Length / 2)]);

        var r = Verify(_a, null, full: false);

        Assert.Null(_a.ReadManifest(id));
        Assert.Equal([id], r.DamagedPoints);
        Assert.Equal(bytes.Length / 2, new FileInfo(mf).Length); // sin copia sana no se toca
    }

    [Fact]
    public void Verify_repara_manifiesto_truncado_desde_el_otro()
    {
        var id = TakeAndSync();
        var mf = Path.Combine(_a.PointDir(id), "manifiesto.json");
        var bytes = File.ReadAllBytes(mf);
        File.WriteAllBytes(mf, bytes[..(bytes.Length / 2)]);

        var r = Verify(_a, _b, full: false);

        Assert.Empty(r.DamagedPoints);
        Assert.Equal(1, r.Repaired);
        Assert.Equal(bytes, File.ReadAllBytes(mf));
        Assert.Single(Quarantine(_a));
    }

    [Fact]
    public void Verify_no_repara_manifiesto_con_copia_dañada()
    {
        var id = TakeAndSync();
        foreach (var d in new[] { _a, _b })
        {
            var mf = Path.Combine(d.PointDir(id), "manifiesto.json");
            File.WriteAllText(mf, File.ReadAllText(mf).Replace("programado", "manual")); // JSON válido, sello roto
        }
        var before = (Tree(_aRoot), Tree(_bRoot));

        var r = Verify(_a, _b, full: false);

        Assert.Equal([id], r.DamagedPoints);
        Assert.Equal(before.Item1, Tree(_aRoot));
        Assert.Equal(before.Item2, Tree(_bRoot));
    }

    [Fact]
    public void Verify_reporta_blob_faltante()
    {
        var id = TakeAndSync();
        var blob = _a.BlobPath(ShaOf("b.jpg"));
        File.Delete(blob);

        var r = Verify(_a, null, full: false);
        Assert.Equal([id], r.DamagedPoints);

        r = Verify(_a, _b, full: false);
        Assert.Empty(r.DamagedPoints);
        Assert.Equal(1, r.Repaired);
        Assert.Equal(ShaOf("b.jpg"), ShaFile(blob));
    }

    [Fact]
    public void Verify_rapido_solo_revisa_los_dos_ultimos()
    {
        var p1 = Take();
        _src.Add("c.png", "documento c", 3);
        Take();
        _src.Add("d.png", "documento d", 4);
        Take();
        File.Delete(Dump(_a, p1)); // p1 ya no es de los dos últimos

        Assert.Empty(Verify(_a, null, full: false).DamagedPoints);
        Assert.Equal([p1], Verify(_a, null, full: true).DamagedPoints);
    }

    [Fact]
    public void Verify_completo_lee_cada_blob_una_vez()
    {
        Take();
        Take(); // mismos documentos: comparten blobs
        var r = Verify(_a, null, full: true);
        Assert.Equal(4, r.FilesChecked); // 2 dumps + 2 blobs
        Assert.Empty(r.DamagedPoints);
    }

    [Fact]
    public void Verify_archivo_ilegible_es_daño_y_se_repara()
    {
        var id = TakeAndSync();
        var blob = _a.BlobPath(ShaOf("a.pdf"));
        AtomicFiles.Fault = s => { if (s == "verify:read:" + blob) throw new IOException("CRC"); };

        Assert.Equal([id], Verify(_a, null, full: true).DamagedPoints);
    }

    [Fact]
    public void Verify_no_repara_si_el_otro_esta_ocupado()
    {
        var id = TakeAndSync();
        var blob = _a.BlobPath(ShaOf("a.pdf"));
        Flip(blob);

        VerifyReport r;
        using (_b.Lock(Wait)) r = Verify(_a, _b, full: true);

        Assert.Equal([id], r.DamagedPoints);
        Assert.NotEqual(ShaOf("a.pdf"), ShaFile(blob));
        Assert.Contains("reparación pendiente: destino ocupado", new BackupHistory(Path.Combine(_aRoot, "historial.jsonl")).Read().Last().Detail);

        r = Verify(_a, _b, full: true); // ya libre: se repara
        Assert.Empty(r.DamagedPoints);
        Assert.Equal(1, r.Repaired);
        Assert.Equal(ShaOf("a.pdf"), ShaFile(blob));
    }

    [Fact]
    public void Verify_repara_varios_puntos_en_una_corrida()
    {
        var p1 = TakeAndSync();
        _src.Add("c.png", "documento c", 3);
        var p2 = TakeAndSync();
        _src.Add("d.png", "documento d", 4);
        var p3 = TakeAndSync();
        Flip(Dump(_a, p1));
        Flip(_a.BlobPath(ShaOf("c.png")));
        var mf = Path.Combine(_a.PointDir(p3), "manifiesto.json");
        File.WriteAllBytes(mf, File.ReadAllBytes(mf)[..10]);

        var r = Verify(_a, _b, full: true);

        Assert.Empty(r.DamagedPoints);
        Assert.Equal(3, r.Repaired);
        foreach (var id in new[] { p1, p2, p3 }) Assert.True(Verifier.VerifyPoint(_a, _a.ReadManifest(id)!));
    }

    [Fact]
    public void Verify_repara_archivo_ilegible_en_el_destino()
    {
        var id = TakeAndSync();
        var blob = _a.BlobPath(ShaOf("a.pdf"));
        var broken = true; // sector dañado: ilegible hasta que se reemplaza el archivo
        AtomicFiles.Fault = s =>
        {
            if (broken && s == "verify:read:" + blob) throw new IOException("CRC");
            if (broken && s == "sync:read-dest:" + blob) { broken = false; throw new IOException("CRC"); }
        };

        var r = Verify(_a, _b, full: true);

        Assert.Empty(r.DamagedPoints);
        Assert.Equal(1, r.Repaired);
        Assert.Single(Quarantine(_a));
        Assert.Empty(Directory.Exists(_a.TmpDir) ? Directory.EnumerateFiles(_a.TmpDir) : []);
        Assert.True(Verifier.VerifyPoint(_a, _a.ReadManifest(id)!));
    }

    [Fact]
    public void Verify_rapido_no_deja_que_una_carpeta_ajena_ocupe_lugar()
    {
        var p1 = Take();
        _src.Add("c.png", "documento c", 3);
        Take();
        File.Delete(Dump(_a, p1));
        var odd = Path.Combine(_aRoot, "puntos", "copia"); // ordena después de los ids
        Directory.CreateDirectory(odd);
        File.Copy(Path.Combine(_a.PointDir(p1), "manifiesto.json"), Path.Combine(odd, "manifiesto.json"));

        Assert.Equal([p1, "copia"], Verify(_a, null, full: false).DamagedPoints);
    }

    [Fact]
    public void Verify_carpeta_con_nombre_ajeno_y_manifiesto_es_punto_dañado()
    {
        var id = Take();
        var odd = Path.Combine(_aRoot, "puntos", "copia");
        Directory.CreateDirectory(odd);
        File.Copy(Path.Combine(_a.PointDir(id), "manifiesto.json"), Path.Combine(odd, "manifiesto.json"));

        Assert.Equal(["copia"], Verify(_a, null, full: true).DamagedPoints);
    }
}
