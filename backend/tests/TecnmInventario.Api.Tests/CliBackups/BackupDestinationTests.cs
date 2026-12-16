using System.Diagnostics;
using TecnmCli;
using TecnmCli.Backups;

namespace TecnmInventario.Api.Tests.CliBackups;

[Collection("AtomicFilesFault")]
public sealed class BackupDestinationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tecnm-dest-" + Guid.NewGuid().ToString("N"));

    public BackupDestinationTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        AtomicFiles.Fault = null;
        Directory.Delete(_root, true);
    }

    private static string Snapshot(string dir) =>
        string.Join("|", Directory.EnumerateFileSystemEntries(dir, "*", SearchOption.AllDirectories).Order());

    private static Manifest Sealed(string id) => Manifest.Seal(new Manifest(1, id, "manual", DateTimeOffset.UtcNow, "v", "s",
        new ManifestDb("base.dump", 1, new string('a', 64), 1, 0), [], ""));

    [Fact]
    public void TryOpen_sin_marcador_devuelve_null_y_no_crea_nada()
    {
        File.WriteAllText(Path.Combine(_root, "ajeno.txt"), "x");
        var before = Snapshot(_root);
        Assert.Null(BackupDestination.TryOpen(_root, "repo"));
        Assert.Equal(before, Snapshot(_root));
        Assert.Null(BackupDestination.TryOpen(Path.Combine(_root, "noexiste"), "repo"));
    }

    [Fact]
    public void TryOpen_con_otro_repoId_devuelve_null()
    {
        BackupDestination.Init(_root, "repo-a");
        Assert.Null(BackupDestination.TryOpen(_root, "repo-b"));
        Assert.NotNull(BackupDestination.TryOpen(_root, "repo-a"));
    }

    [Fact]
    public void Init_en_carpeta_con_archivos_lanza_BACKUP_DEST_NOT_EMPTY()
    {
        File.WriteAllText(Path.Combine(_root, "ajeno.txt"), "x");
        var ex = Assert.Throws<CliException>(() => BackupDestination.Init(_root, "repo"));
        Assert.Equal("BACKUP_DEST_NOT_EMPTY", ex.Code);
        Assert.Equal(ExitCodes.Usage, ex.ExitCode);
        Assert.False(File.Exists(Path.Combine(_root, ".tecnm-respaldos")));
    }

    [Fact]
    public void Init_acepta_la_carpeta_con_respaldos_del_formato_anterior()
    {
        foreach (var f in new[] { "tecnm-db-20261201-020000.dump", "tecnm-docs-20261201-020000.tar.gz", "respaldo.log" })
            File.WriteAllText(Path.Combine(_root, f), "x");
        BackupDestination.Init(_root, "repo");
        Assert.Equal("repo", BackupDestination.ReadRepoId(_root));
    }

    [Fact]
    public void Init_es_idempotente_y_rutas_son_las_del_spec()
    {
        var d = BackupDestination.Init(_root, "repo");
        var d2 = BackupDestination.Init(_root, "repo");
        Assert.Equal(d.Root, d2.Root);
        var sha = "3fa2" + new string('0', 60);
        Assert.Equal(Path.Combine(d.Root, "almacen", "3f", sha), d.BlobPath(sha));
        Assert.Equal(Path.Combine(d.Root, "puntos", "20261214-020000"), d.PointDir("20261214-020000"));
        Assert.Equal(Path.Combine(d.Root, ".tmp"), d.TmpDir);
    }

    [Fact]
    public void Lock_exclusivo_y_se_suelta_al_morir_el_proceso()
    {
        if (!OperatingSystem.IsWindows()) return; // el candado con proceso hijo solo se prueba con PowerShell
        var d = BackupDestination.Init(_root, "repo");
        var lockPath = Path.Combine(d.Root, ".candado");
        var script = $"$f=[IO.File]::Open('{lockPath}','OpenOrCreate','ReadWrite','None'); Start-Sleep -Seconds 120";
        using var child = Process.Start(new ProcessStartInfo("powershell", ["-NoProfile", "-Command", script])
        { CreateNoWindow = true, UseShellExecute = false })!;
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (true)
            {
                try { using var _ = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
                catch (IOException) { break; }
                if (DateTime.UtcNow > deadline) throw new TimeoutException("El hijo no tomó el candado.");
                Thread.Sleep(200);
            }
            Assert.Throws<BackupBusyException>(() => d.Lock(TimeSpan.FromSeconds(1)));
            child.Kill();
            child.WaitForExit();
            d.Lock(TimeSpan.FromSeconds(1)).Dispose();
        }
        finally { if (!child.HasExited) child.Kill(); }
    }

    [Fact]
    public void PointIds_ignora_puntos_sin_manifiesto()
    {
        var d = BackupDestination.Init(_root, "repo");
        Directory.CreateDirectory(d.PointDir("20261214-010000")); // sin manifiesto
        d.PublishManifest(Sealed("20261214-020000"));
        d.PublishManifest(Sealed("20261214-030000"));
        File.WriteAllText(Path.Combine(d.PointDir("20261214-030000"), "manifiesto.json"), "{ roto");
        Directory.CreateDirectory(d.PointDir("20261214-040000"));
        File.WriteAllText(Path.Combine(d.PointDir("20261214-040000"), "manifiesto.json"), "{ roto");
        Assert.Equal(["20261214-020000", "20261214-030000", "20261214-040000"], d.PointIds());
        Assert.NotNull(d.ReadManifest("20261214-020000"));
        Assert.Null(d.ReadManifest("20261214-030000"));
        Assert.Null(d.ReadManifest("20261214-010000"));
        Assert.True(File.Exists(Path.Combine(d.PointDir("20261214-020000"), "LEEME.txt")));
    }

    [Fact]
    public void Fijado_blobs_y_espacio()
    {
        var d = BackupDestination.Init(_root, "repo");
        d.PublishManifest(Sealed("p1"));
        Assert.False(d.IsPinned("p1"));
        d.Pin("p1", true);
        Assert.True(d.IsPinned("p1"));
        d.Pin("p1", false);
        Assert.False(d.IsPinned("p1"));
        var sha = "ab" + new string('1', 62);
        Assert.False(d.HasBlob(sha));
        Directory.CreateDirectory(Path.GetDirectoryName(d.BlobPath(sha))!);
        File.WriteAllText(d.BlobPath(sha), "x");
        Assert.True(d.HasBlob(sha));
        Assert.True(d.FreeBytes() > 0);
        d.FreeBytesOverride = () => 42;
        Assert.Equal(42, d.FreeBytes());
    }

    [Fact]
    public void FreeBytes_funciona_con_y_sin_barra_final_y_arma_ruta_UNC()
    {
        var d = BackupDestination.Init(_root, "repo");
        Assert.True(d.FreeBytes() > 0);
        var d2 = BackupDestination.Init(_root + Path.DirectorySeparatorChar, "repo");
        Assert.True(d2.FreeBytes() > 0);
        var sep = Path.DirectorySeparatorChar;
        Assert.Equal($"{sep}{sep}srv{sep}share{sep}dir{sep}", BackupDestination.DiskQueryPath($"{sep}{sep}srv{sep}share{sep}dir"));
        Assert.Equal($"{sep}{sep}srv{sep}share{sep}dir{sep}", BackupDestination.DiskQueryPath($"{sep}{sep}srv{sep}share{sep}dir{sep}"));
    }

    [Fact]
    public void Historial_ignora_ultima_linea_incompleta()
    {
        var path = Path.Combine(_root, "historial.jsonl");
        var h = new BackupHistory(path);
        h.Append(new HistoryEntry(DateTimeOffset.UtcNow, "punto", "hecho", "p1", null, 1.5, 10));
        h.Append(new HistoryEntry(DateTimeOffset.UtcNow, "gc", "sin-cambios", null, "ok", null, null));
        File.AppendAllText(path, "{\"at\":\"2026-12-14T0");
        var r = h.Read();
        Assert.Equal(2, r.Count);
        Assert.Equal("p1", r[0].PointId);
        Assert.Empty(new BackupHistory(Path.Combine(_root, "nada.jsonl")).Read());
    }
}
