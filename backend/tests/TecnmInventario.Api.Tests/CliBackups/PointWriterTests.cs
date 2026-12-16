using System.Formats.Tar;
using System.Text;
using TecnmCli.Backups;

namespace TecnmInventario.Api.Tests.CliBackups;

/// <summary>Fuente en memoria: documentos en un diccionario; puede mentir en el tar para simular un cambio a mitad de lectura.</summary>
internal sealed class FakeBackupSource : IBackupSource
{
    public long AuditId = 1;
    public byte[] Dump = Encoding.UTF8.GetBytes("PGDMP dump de la base");
    public int TarFailures; // cuántas lecturas siguientes terminan con error de tar
    public readonly Dictionary<string, (byte[] Data, DateTimeOffset Modified)> Files = new(StringComparer.Ordinal);
    public readonly HashSet<string> RowsWithoutFile = new(StringComparer.Ordinal);
    public readonly HashSet<string> TarLies = new(StringComparer.Ordinal);
    public readonly List<IReadOnlyList<string>> TarRequests = [];
    public int DumpCalls;

    public void Add(string key, string content, int minute = 0) =>
        Files[key] = (Encoding.UTF8.GetBytes(content), new DateTimeOffset(2026, 12, 1, 10, minute, 0, TimeSpan.Zero));

    public ChangeMarker ReadChangeMarker() => new(AuditId, Files.Count + RowsWithoutFile.Count);

    public void DumpDatabase(Stream output) { DumpCalls++; output.Write(Dump); }

    public IReadOnlyList<DocRow> ListDocumentRows() =>
        [.. Files.Select(kv => new DocRow(kv.Key, kv.Value.Data.Length)), .. RowsWithoutFile.Select(k => new DocRow(k, 10))];

    public IReadOnlyList<DocFile> ListDocumentFiles() =>
        [.. Files.Select(kv => new DocFile(kv.Key, kv.Value.Data.Length, kv.Value.Modified))];

    public Stream OpenDocumentsTar(IReadOnlyList<string> storageKeys)
    {
        TarRequests.Add([.. storageKeys]);
        var ms = new MemoryStream();
        using (var w = new TarWriter(ms, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var key in storageKeys)
            {
                if (!Files.TryGetValue(key, out var f)) continue;
                var data = TarLies.Contains(key) ? [.. f.Data, (byte)'!'] : f.Data;
                w.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, key) { ModificationTime = f.Modified, DataStream = new MemoryStream(data) });
            }
        }
        ms.Position = 0;
        if (TarFailures-- > 0) return new FailingTar(ms.ToArray());
        return ms;
    }

    /// <summary>Entrega el tar completo pero al cerrarse falla, como tar con "file changed as we read it".</summary>
    private sealed class FailingTar(byte[] data) : MemoryStream(data)
    {
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing) throw new SourceReadException("tar: b.jpg: file changed as we read it");
        }
    }
}

[Collection("AtomicFilesFault")]
public sealed class PointWriterTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tecnm-point-" + Guid.NewGuid().ToString("N"));
    private readonly BackupDestination _dest;
    private readonly FakeBackupSource _src = new();
    private DateTimeOffset _now = new(2026, 12, 14, 2, 0, 0, TimeSpan.FromHours(-6));

    public PointWriterTests() => _dest = BackupDestination.Init(_root, "repo");

    public void Dispose()
    {
        AtomicFiles.Fault = null;
        Directory.Delete(_root, true);
    }

    private BackupHistory History => new(Path.Combine(_root, "historial.jsonl"));

    // Un PointWriter por corrida, como el CLI: el índice se relee del disco cada vez.
    private PointResult Take(bool force = false) =>
        new PointWriter(_dest, _src, new DocumentIndex(Path.Combine(_root, "indice.json")), History,
            () => _now = _now.AddMinutes(1), TimeSpan.FromSeconds(1)).TakePoint("programado", force);

    private static string Sha(byte[] b) => AtomicFiles.Sha256Hex(new MemoryStream(b));
    private static string ShaFile(string p) { using var f = File.OpenRead(p); return AtomicFiles.Sha256Hex(f); }
    private int BlobCount => Directory.Exists(Path.Combine(_root, "almacen"))
        ? Directory.EnumerateFiles(Path.Combine(_root, "almacen"), "*", SearchOption.AllDirectories).Count() : 0;

    private void ThreeDocs()
    {
        _src.Add("a.pdf", "documento a", 1);
        _src.Add("b.jpg", "documento b", 2);
        _src.Add("c.png", "documento c", 3);
    }

    [Fact]
    public void Punto_completo_publica_manifiesto_dump_y_blobs()
    {
        ThreeDocs();
        var r = Take();

        Assert.Equal(PointOutcome.Done, r.Outcome);
        var m = _dest.ReadManifest(r.PointId!);
        Assert.NotNull(m);
        Assert.Equal(3, m.Documentos.Count);
        foreach (var d in m.Documentos)
        {
            Assert.Equal(Sha(_src.Files[d.StorageKey].Data), d.Sha256);
            Assert.Equal(d.Sha256, ShaFile(Path.Combine(_root, "almacen", d.Sha256[..2], d.Sha256)));
        }
        var dump = Path.Combine(_dest.PointDir(r.PointId!), "base.dump");
        Assert.Equal(Sha(_src.Dump), m.Base.Sha256);
        Assert.Equal(m.Base.Sha256, ShaFile(dump));
        Assert.Equal((1L, 3L), (m.Base.UltimoAuditLogId, m.Base.DocumentosVigentes));
        Assert.Equal("hecho", History.Read().Last().Outcome);
    }

    [Fact]
    public void Sin_cambios_no_escribe_nada()
    {
        ThreeDocs();
        Take();
        var points = _dest.PointIds();

        var r = Take();

        Assert.Equal(PointOutcome.NoChanges, r.Outcome);
        Assert.Equal(points, _dest.PointIds());
        Assert.Equal(1, _src.DumpCalls);
        Assert.Equal("sin-cambios", History.Read().Last().Outcome);
    }

    [Fact]
    public void Documentos_repetidos_no_se_releen()
    {
        ThreeDocs();
        Take();
        _src.Add("d.pdf", "documento nuevo", 4);
        _src.AuditId++;

        var r = Take();

        Assert.Equal(PointOutcome.Done, r.Outcome);
        Assert.Equal(["d.pdf"], _src.TarRequests.Last());
        Assert.Equal(4, _dest.ReadManifest(r.PointId!)!.Documentos.Count);
    }

    [Fact]
    public void Documento_modificado_fuera_del_sistema_es_contenido_nuevo()
    {
        ThreeDocs();
        var first = Take();
        var oldSha = Sha(_src.Files["a.pdf"].Data);
        _src.Add("a.pdf", "documento A", 30); // mismo tamaño, otro contenido y otra fecha

        var r = Take(force: true);

        Assert.Equal(PointOutcome.Done, r.Outcome);
        Assert.Equal(Sha(_src.Files["a.pdf"].Data), _dest.ReadManifest(r.PointId!)!.Documentos.Single(d => d.StorageKey == "a.pdf").Sha256);
        Assert.True(_dest.HasBlob(oldSha));
        Assert.NotNull(_dest.ReadManifest(first.PointId!));
        Assert.Contains("documento modificado fuera del sistema", History.Read().Last().Detail);
    }

    [Fact]
    public void Documento_que_cambia_durante_la_lectura_no_publica()
    {
        ThreeDocs();
        _src.TarLies.Add("b.jpg");

        var r = Take();

        Assert.Equal(PointOutcome.Failed, r.Outcome);
        Assert.Contains("b.jpg", r.Detail);
        Assert.Empty(_dest.PointIds());
        Assert.Equal(["b.jpg"], _src.TarRequests.Last()); // reintentó solo ese archivo
        Assert.Equal("error", History.Read().Last().Outcome);
    }

    [Fact]
    public void Fila_sin_archivo_no_publica()
    {
        ThreeDocs();
        _src.RowsWithoutFile.Add("perdido.pdf");

        var r = Take();

        Assert.Equal(PointOutcome.Failed, r.Outcome);
        Assert.Contains("falta el archivo de perdido.pdf", r.Detail);
        Assert.Empty(_dest.PointIds());
    }

    [Theory]
    [InlineData("point:after-dump")]
    [InlineData("point:after-blobs")]
    [InlineData("point:before-manifest")]
    [InlineData("publish:before-move")]
    public void Corte_en_cada_etapa_no_deja_punto(string stage)
    {
        ThreeDocs();
        AtomicFiles.Fault = s => { if (s == stage) throw new IOException("corte"); };

        var r = Take();

        Assert.Equal(PointOutcome.Failed, r.Outcome);
        Assert.Empty(_dest.PointIds());
        var blobsAfterCut = BlobCount;

        AtomicFiles.Fault = null;
        var ok = Take();

        Assert.Equal(PointOutcome.Done, ok.Outcome);
        Assert.NotNull(_dest.ReadManifest(ok.PointId!));
        Assert.Equal(3, BlobCount);
        // Los blobs ya publicados no se vuelven a escribir: solo cuentan los nuevos y el dump.
        var written = History.Read().Last().Bytes;
        Assert.Equal(_src.Dump.Length + (3 - blobsAfterCut) * "documento a".Length, written);
    }

    [Fact]
    public void Disco_lleno_no_publica()
    {
        ThreeDocs();
        AtomicFiles.Fault = s => { if (s == "stage") throw new IOException("No queda espacio"); };

        var r = Take();

        Assert.Equal(PointOutcome.Failed, r.Outcome);
        Assert.Contains("No queda espacio", r.Detail);
        Assert.Empty(_dest.PointIds());
    }

    [Fact]
    public void Indice_e_historial_que_no_se_pueden_escribir_no_vuelven_fallo_un_punto_publicado()
    {
        ThreeDocs();
        Directory.CreateDirectory(Path.Combine(_root, "indice.json"));
        Directory.CreateDirectory(Path.Combine(_root, "historial.jsonl"));

        var r = Take();

        Assert.Equal(PointOutcome.Done, r.Outcome);
        Assert.NotNull(_dest.ReadManifest(r.PointId!));
    }

    [Fact]
    public void Historial_que_no_se_puede_escribir_no_oculta_el_fallo()
    {
        ThreeDocs();
        _src.RowsWithoutFile.Add("perdido.pdf");
        Directory.CreateDirectory(Path.Combine(_root, "historial.jsonl"));

        Assert.Equal(PointOutcome.Failed, Take().Outcome);
    }

    [Fact]
    public void Tar_que_falla_una_vez_se_reintenta()
    {
        ThreeDocs();
        _src.TarFailures = 1;

        var r = Take();

        Assert.Equal(PointOutcome.Done, r.Outcome);
        Assert.Equal(2, _src.TarRequests.Count);
        Assert.Equal(3, _src.TarRequests.Last().Count);
        Assert.Equal(3, BlobCount);
        Assert.Empty(Directory.EnumerateFiles(_dest.TmpDir));
    }

    [Fact]
    public void Tar_que_falla_dos_veces_no_publica()
    {
        ThreeDocs();
        _src.TarFailures = 2;

        var r = Take();

        Assert.Equal(PointOutcome.Failed, r.Outcome);
        Assert.Contains("file changed as we read it", r.Detail);
        Assert.Empty(_dest.PointIds());
        Assert.Equal(0, BlobCount);
    }

    [Theory]
    [InlineData("")]
    [InlineData("pg_dump: error: conexión rechazada")]
    public void Volcado_vacio_o_invalido_no_publica(string dump)
    {
        ThreeDocs();
        _src.Dump = Encoding.UTF8.GetBytes(dump);

        var r = Take();

        Assert.Equal(PointOutcome.Failed, r.Outcome);
        Assert.Equal("el volcado de la base salió vacío o no es válido", r.Detail);
        Assert.Empty(_dest.PointIds());
    }

    [Theory]
    [InlineData("-rf.pdf")]
    [InlineData("/etc/passwd")]
    [InlineData("../fuera.pdf")]
    [InlineData("a/../../b.pdf")]
    [InlineData("dos\nlineas.pdf")]
    public void Clave_peligrosa_no_llega_a_tar(string key)
    {
        _src.Add(key, "contenido");

        var r = Take();

        Assert.Equal(PointOutcome.Failed, r.Outcome);
        Assert.Contains(key, r.Detail);
        Assert.Empty(_src.TarRequests);
    }

    [Fact]
    public void Linea_de_find_se_parte_por_los_ultimos_tabs()
    {
        Assert.Equal(new DocFile("a.pdf", 12, DateTimeOffset.FromUnixTimeSeconds(1734200000).AddTicks(5_000_000)),
            DockerBackupSource.ParseFindLine("a.pdf\t12\t1734200000.5000000000"));
        Assert.Equal("con\ttab.pdf", DockerBackupSource.ParseFindLine("con\ttab.pdf\t3\t1.0")!.StorageKey);
        Assert.Null(DockerBackupSource.ParseFindLine("resto-de-un-nombre-con-salto"));
        Assert.Null(DockerBackupSource.ParseFindLine("x.pdf\tno-num\t1.0"));
        Assert.Null(DockerBackupSource.ParseFindLine("\t3\t1.0"));
        Assert.Null(DockerBackupSource.ParseFindLine(""));
    }

    [Fact]
    public void Indice_dañado_se_toma_como_vacio()
    {
        var path = Path.Combine(_root, "indice.json");
        File.WriteAllText(path, "{ no es json");
        var f = new DocFile("a.pdf", 3, DateTimeOffset.UnixEpoch);

        var idx = new DocumentIndex(path);
        Assert.False(idx.TryGet(f, out _));

        idx.Set(f, new string('a', 64));
        idx.Save();
        Assert.True(new DocumentIndex(path).TryGet(f, out var sha));
        Assert.Equal(new string('a', 64), sha);
        Assert.False(new DocumentIndex(path).TryGet(f with { Bytes = 4 }, out _));
    }
}
