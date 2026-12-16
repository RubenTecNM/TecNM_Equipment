using System.Diagnostics;
using System.Formats.Tar;
using System.Text;
using TecnmCli;
using TecnmCli.Backups;

namespace TecnmInventario.Api.Tests.CliBackups;

[Collection("AtomicFilesFault")]
public sealed class PointRestorerTests : IDisposable
{
    private readonly string _aRoot = Path.Combine(Path.GetTempPath(), "tecnm-restore-a-" + Guid.NewGuid().ToString("N"));
    private readonly string _bRoot = Path.Combine(Path.GetTempPath(), "tecnm-restore-b-" + Guid.NewGuid().ToString("N"));
    private readonly string _work = Path.Combine(Path.GetTempPath(), "tecnm-restore-w-" + Guid.NewGuid().ToString("N"));
    private readonly BackupDestination _a;
    private readonly BackupDestination _b;
    private readonly FakeBackupSource _src = new();
    private DateTimeOffset _now = new(2026, 12, 14, 2, 0, 0, TimeSpan.FromHours(-6));
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(1);

    public PointRestorerTests()
    {
        _a = BackupDestination.Init(_aRoot, "repo");
        _b = BackupDestination.Init(_bRoot, "repo");
        _src.Add("a.pdf", "documento a", 1);
        _src.Add("2026/12/b.jpg", "documento b", 2);
    }

    public void Dispose()
    {
        AtomicFiles.Fault = null;
        foreach (var r in new[] { _aRoot, _bRoot, _work }) if (Directory.Exists(r)) Directory.Delete(r, true);
    }

    private string TakeAndSync()
    {
        var id = new PointWriter(_a, _src, new DocumentIndex(Path.Combine(_aRoot, "indice.json")),
            new BackupHistory(Path.Combine(_aRoot, "historial.jsonl")), () => _now = _now.AddMinutes(1), Wait)
            .TakePoint("programado").PointId!;
        Assert.Empty(Syncer.Sync(_a, _b, new RetentionPolicy(48, 7, 4, 6), lockWait: Wait, now: _now).Damaged);
        return id;
    }

    private static BackupPlan Plan(string principal, string? segundo) =>
        BackupPlan.Default with { Destinos = new Destinations(principal, segundo, 2) };

    private string ShaOf(string key) => AtomicFiles.Sha256Hex(new MemoryStream(_src.Files[key].Data));

    private static void Flip(string path)
    {
        var bytes = File.ReadAllBytes(path);
        bytes[0] ^= 0xFF;
        File.WriteAllBytes(path, bytes);
    }

    [Fact]
    public void Find_usa_el_principal_y_lo_bloquea_mientras_se_usa()
    {
        var id = TakeAndSync();
        using (var s = PointRestorer.Find(Plan(_aRoot, _bRoot), "repo", id, Wait))
        {
            Assert.NotNull(s);
            Assert.Equal(_a.Root, s.Dest.Root);
            Assert.Equal(id, s.Manifest.Punto);
            Assert.Throws<BackupBusyException>(() => _a.Lock(TimeSpan.Zero));
        }
        _a.Lock(TimeSpan.Zero).Dispose();
    }

    [Fact]
    public void Find_usa_el_segundo_si_el_principal_no_esta()
    {
        var id = TakeAndSync();
        using var s = PointRestorer.Find(Plan(_aRoot + "-no-existe", _bRoot), "repo", id, Wait);
        Assert.NotNull(s);
        Assert.Equal(_b.Root, s.Dest.Root);
    }

    [Fact]
    public void Find_salta_un_destino_con_el_punto_dañado()
    {
        var id = TakeAndSync();
        Flip(_a.BlobPath(ShaOf("a.pdf")));
        using var s = PointRestorer.Find(Plan(_aRoot, _bRoot), "repo", id, Wait);
        Assert.NotNull(s);
        Assert.Equal(_b.Root, s.Dest.Root);
        _a.Lock(TimeSpan.Zero).Dispose(); // el candado del principal descartado se soltó
    }

    [Fact]
    public void Find_sin_copia_sana_ni_otro_repo_devuelve_null()
    {
        var id = TakeAndSync();
        Flip(Path.Combine(_a.PointDir(id), "base.dump"));
        Flip(Path.Combine(_b.PointDir(id), "base.dump"));
        Assert.Null(PointRestorer.Find(Plan(_aRoot, _bRoot), "repo", id, Wait));
        Flip(Path.Combine(_b.PointDir(id), "base.dump"));
        Assert.Null(PointRestorer.Find(Plan(_aRoot, _bRoot), "otro-repo", id, Wait));
        Assert.Null(PointRestorer.Find(Plan(_aRoot, _bRoot), "repo", "../" + id, Wait));
        Assert.Null(PointRestorer.Find(Plan(_aRoot, null), "repo", "20991231-000000", Wait));
    }

    [Fact]
    public void Tar_de_restauracion_reconstruye_storageKeys()
    {
        var id = TakeAndSync();
        var m = _b.ReadManifest(id)!;
        using var ms = new MemoryStream();
        PointRestorer.WriteDocumentsTar(_b, m, ms);
        ms.Position = 0;
        var got = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var r = new TarReader(ms);
        while (r.GetNextEntry() is { } e)
        {
            var data = new MemoryStream();
            e.DataStream?.CopyTo(data);
            got[e.Name] = data.ToArray();
        }
        Assert.Equal(_src.Files.Keys.Order(StringComparer.Ordinal), got.Keys.Order(StringComparer.Ordinal));
        foreach (var (key, f) in _src.Files) Assert.Equal(f.Data, got[key]);
    }

    [Theory]
    [InlineData("../fuera.pdf")]
    [InlineData("/etc/passwd")]
    [InlineData(".restaurando/x.pdf")]
    [InlineData(".anterior")]
    public void Tar_rechaza_claves_inseguras_o_reservadas(string key)
    {
        var m = Manifest.Seal(new Manifest(1, "20261214-020000", "manual", _now, "", "",
            new ManifestDb("base.dump", 1, new string('0', 64), 1, 1), [new ManifestDoc(key, new string('0', 64), 1)], ""));
        Assert.Throws<InvalidDataException>(() => PointRestorer.WriteDocumentsTar(_a, m, new MemoryStream()));
    }

    // ---------------------------------------------------------------- orden de la restauración

    private sealed class FakeTarget : IRestoreTarget
    {
        public readonly List<string> Calls = [];
        public bool StageOk = true, DbOk = true, SchemaOk = true;
        public int SwapCode;
        public Exception? DbThrows;
        public string? DumpText;
        public int TarEntries;

        public bool StageDocuments(Stream tar)
        {
            Calls.Add("stage");
            var r = new TarReader(tar);
            while (r.GetNextEntry() is not null) TarEntries++;
            return StageOk;
        }
        public void StopApi() => Calls.Add("stop");
        public bool RestoreDatabase(Stream dump) { Calls.Add("db"); if (DbThrows is not null) throw DbThrows; DumpText = new StreamReader(dump).ReadToEnd(); return DbOk; }
        public int SwapDocuments() { Calls.Add("swap"); return SwapCode; }
        public void DiscardStaged() => Calls.Add("discard");
        public bool ApplySchema() { Calls.Add("schema"); return SchemaOk; }
        public void StartApi() => Calls.Add("start");
    }

    private RestoreSource Source()
    {
        var id = TakeAndSync();
        return PointRestorer.Find(Plan(_aRoot, _bRoot), "repo", id, Wait)!;
    }

    [Fact]
    public void Run_en_orden_cambia_documentos_solo_tras_la_base()
    {
        using var s = Source();
        var t = new FakeTarget();
        Assert.Null(PointRestorer.Run(s, t));
        Assert.Equal(["stage", "stop", "db", "swap", "schema", "start"], t.Calls);
        Assert.Equal(2, t.TarEntries);
        Assert.Equal("PGDMP dump de la base", t.DumpText);
    }

    [Fact]
    public void Run_si_falla_la_base_descarta_documentos_y_enciende_la_api()
    {
        using var s = Source();
        var t = new FakeTarget { DbOk = false };
        Assert.NotNull(PointRestorer.Run(s, t));
        Assert.Equal(["stage", "stop", "db", "discard", "start"], t.Calls);
    }

    [Fact]
    public void Run_si_falla_preparar_documentos_no_detiene_nada()
    {
        using var s = Source();
        var t = new FakeTarget { StageOk = false };
        Assert.NotNull(PointRestorer.Run(s, t));
        Assert.Equal(["stage", "discard"], t.Calls);
    }

    [Fact]
    public void Run_si_falla_el_cambio_de_carpetas_avisa_y_sigue_con_esquema_y_api()
    {
        using var s = Source();
        var t = new FakeTarget { SwapCode = 1 };
        Assert.Contains("documentos", PointRestorer.Run(s, t));
        Assert.Equal(["stage", "stop", "db", "swap", "discard", "schema", "start"], t.Calls);
    }

    [Fact]
    public void Run_si_el_cambio_no_pudo_regresar_no_toca_nada_mas_y_lo_dice()
    {
        using var s = Source();
        var t = new FakeTarget { SwapCode = 2 };
        Assert.Contains(".anterior", PointRestorer.Run(s, t));
        Assert.Equal(["stage", "stop", "db", "swap", "schema", "start"], t.Calls);
    }

    [Fact]
    public void RunAndRecord_anota_hecho_y_error_aunque_haya_excepcion()
    {
        using var s = Source();
        var history = new BackupHistory(Path.Combine(s.Dest.Root, "historial.jsonl"));
        Assert.Null(PointRestorer.RunAndRecord(s, new FakeTarget()));
        Assert.Throws<IOException>(() => PointRestorer.RunAndRecord(s, new FakeTarget { DbThrows = new IOException("docker murió") }));
        var restores = history.Read().Where(e => e.Job == "restore").ToList();
        Assert.Equal(["hecho", "error"], restores.Select(e => e.Outcome));
        Assert.All(restores, e => Assert.Equal(s.Manifest.Punto, e.PointId));
        Assert.Contains("docker murió", restores[1].Detail);
    }

    // ---------------------------------------------------------------- scripts sh (con el sh del sistema si hay)

    private static string? Sh() => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
        .SelectMany(d => new[] { Path.Combine(d, "sh"), Path.Combine(d, "sh.exe") }).FirstOrDefault(File.Exists);

    private static (int Code, string Err) RunSh(string sh, string script, string dir, byte[]? stdin = null, string? pathPrefix = null)
    {
        var psi = new ProcessStartInfo(sh) { RedirectStandardInput = true, RedirectStandardError = true, UseShellExecute = false };
        if (pathPrefix is not null) psi.Environment["PATH"] = pathPrefix + Path.PathSeparator + psi.Environment["PATH"];
        foreach (var a in new[] { "-c", script, "sh", dir.Replace('\\', '/') }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        if (stdin is not null) p.StandardInput.BaseStream.Write(stdin);
        p.StandardInput.Close();
        var err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, err);
    }

    private static List<string> Files(string root) =>
        [.. Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/') + "=" + File.ReadAllText(f)).Order(StringComparer.Ordinal)];

    [Fact]
    public void Scripts_preparan_y_cambian_todo_el_contenido()
    {
        if (Sh() is not { } sh) return; // sin sh en este equipo; en Linux/CI siempre hay
        var id = TakeAndSync();
        var docs = Path.Combine(_work, "documents");
        Directory.CreateDirectory(Path.Combine(docs, "viejo"));
        File.WriteAllText(Path.Combine(docs, "viejo", "x.pdf"), "viejo");
        File.WriteAllText(Path.Combine(docs, ".oculto"), "viejo");

        using var tar = new MemoryStream();
        PointRestorer.WriteDocumentsTar(_a, _a.ReadManifest(id)!, tar);
        var stage = RunSh(sh, PointRestorer.DocumentsStageScript, docs, tar.ToArray());
        Assert.True(stage.Code == 0, stage.Err);
        // Preparar no toca lo vivo.
        Assert.Contains("viejo/x.pdf=viejo", Files(docs));

        var swap = RunSh(sh, PointRestorer.DocumentsSwapScript, docs);
        Assert.True(swap.Code == 0, swap.Err);
        Assert.Equal(["2026/12/b.jpg=documento b", "a.pdf=documento a"], Files(docs));
        Assert.Equal(["2026", "a.pdf"], Directory.EnumerateFileSystemEntries(docs).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Swap_sin_carpeta_preparada_falla_y_no_toca_nada()
    {
        if (Sh() is not { } sh) return;
        var docs = Path.Combine(_work, "documents");
        Directory.CreateDirectory(docs);
        File.WriteAllText(Path.Combine(docs, "a.pdf"), "vivo");
        Assert.NotEqual(0, RunSh(sh, PointRestorer.DocumentsSwapScript, docs).Code);
        Assert.Equal(["a.pdf=vivo"], Files(docs));
    }

    [Fact]
    public void Swap_que_falla_a_mitad_regresa_lo_vivo()
    {
        if (Sh() is not { } sh) return;
        var docs = Path.Combine(_work, "documents");
        Directory.CreateDirectory(Path.Combine(docs, ".restaurando", "n"));
        File.WriteAllText(Path.Combine(docs, "a.pdf"), "vivo");
        File.WriteAllText(Path.Combine(docs, ".oculto"), "vivo");
        File.WriteAllText(Path.Combine(docs, ".restaurando", "n", "b.pdf"), "nuevo");
        File.WriteAllText(Path.Combine(docs, ".restaurando", "z.pdf"), "nuevo");
        // mv falso: falla al subir z.pdf de la preparación, después de haber movido lo vivo y parte de lo nuevo.
        var bin = Path.Combine(_work, "bin");
        Directory.CreateDirectory(bin);
        File.WriteAllText(Path.Combine(bin, "mv"),
            "#!/bin/sh\ncase \"$2\" in .restaurando/z.pdf) exit 1 ;; esac\n"
            + "for m in /usr/bin/mv /bin/mv; do [ -x $m ] && exec $m \"$@\"; done\nexit 1\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(Path.Combine(bin, "mv"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        Assert.NotEqual(0, RunSh(sh, PointRestorer.DocumentsSwapScript, docs, pathPrefix: bin.Replace('\\', '/')).Code);
        Assert.Equal([".oculto=vivo", "a.pdf=vivo"], Files(docs).Where(f => !f.StartsWith(".restaurando/", StringComparison.Ordinal)));
        Assert.False(Directory.Exists(Path.Combine(docs, ".anterior")));
    }

    [Fact]
    public void Swap_que_no_puede_regresar_sale_con_2_y_deja_lo_vivo_en_anterior()
    {
        if (Sh() is not { } sh) return;
        var docs = Path.Combine(_work, "documents");
        Directory.CreateDirectory(Path.Combine(docs, ".restaurando"));
        File.WriteAllText(Path.Combine(docs, "a.pdf"), "vivo");
        File.WriteAllText(Path.Combine(docs, ".restaurando", "z.pdf"), "nuevo");
        var bin = Path.Combine(_work, "bin");
        Directory.CreateDirectory(bin);
        File.WriteAllText(Path.Combine(bin, "mv"),
            "#!/bin/sh\ncase \"$2\" in .restaurando/z.pdf|.anterior/a.pdf) exit 1 ;; esac\n"
            + "for m in /usr/bin/mv /bin/mv; do [ -x $m ] && exec $m \"$@\"; done\nexit 1\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(Path.Combine(bin, "mv"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        Assert.Equal(2, RunSh(sh, PointRestorer.DocumentsSwapScript, docs, pathPrefix: bin.Replace('\\', '/')).Code);
        Assert.Equal("vivo", File.ReadAllText(Path.Combine(docs, ".anterior", "a.pdf")));
    }

    [Fact]
    public void Revision_de_restos_distingue_anterior_y_restaurando()
    {
        if (Sh() is not { } sh) return;
        var docs = Path.Combine(_work, "documents");
        Directory.CreateDirectory(docs);
        Assert.Equal(0, RunSh(sh, PointRestorer.DocumentsLeftoverScript, docs).Code);
        Directory.CreateDirectory(Path.Combine(docs, ".restaurando"));
        Assert.Equal(PointRestorer.LeftoverStaged, RunSh(sh, PointRestorer.DocumentsLeftoverScript, docs).Code);
        Directory.CreateDirectory(Path.Combine(docs, ".anterior"));
        Assert.Equal(PointRestorer.LeftoverPrevious, RunSh(sh, PointRestorer.DocumentsLeftoverScript, docs).Code);
    }
}
