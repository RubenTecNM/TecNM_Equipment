using System.Text;
using Testcontainers.PostgreSql;
using TecnmCli;
using TecnmCli.Backups;

namespace TecnmInventario.Api.Tests.CliBackups;

/// <summary>Todo en un destino temporal y contenedores propios: nunca toca los contenedores ni volúmenes reales.</summary>
[Trait("Category", "Integration")]
[Collection("AtomicFilesFault")]
public sealed class TestRestorerIntegrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tecnm-tr-" + Guid.NewGuid().ToString("N"));
    private readonly BackupDestination _dest;

    public TestRestorerIntegrationTests() => _dest = BackupDestination.Init(Path.Combine(_root, "dest"), Guid.NewGuid().ToString());

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private static string NewId() => DateTime.Now.AddSeconds(Random.Shared.Next(1, 100_000)).ToString("yyyyMMdd-HHmmss");

    private void Publish(string id, byte[] dump, long auditId, IReadOnlyList<(string Key, byte[] Data)> docs)
    {
        Directory.CreateDirectory(_dest.PointDir(id));
        File.WriteAllBytes(Path.Combine(_dest.PointDir(id), "base.dump"), dump);
        var list = new List<ManifestDoc>();
        foreach (var (key, data) in docs)
        {
            var sha = AtomicFiles.Sha256Hex(new MemoryStream(data));
            Directory.CreateDirectory(Path.GetDirectoryName(_dest.BlobPath(sha))!);
            File.WriteAllBytes(_dest.BlobPath(sha), data);
            list.Add(new ManifestDoc(key, sha, data.Length));
        }
        _dest.PublishManifest(Manifest.Seal(new Manifest(1, id, "programado", DateTimeOffset.Now, "1", "1",
            new ManifestDb("base.dump", dump.Length, AtomicFiles.Sha256Hex(new MemoryStream(dump)), auditId, docs.Count), list, "")));
    }

    private static void AssertNoTestContainer(string id)
    {
        var (_, output) = Shell.Capture("docker", ["ps", "-a", "--filter", $"name=tecnm-prueba-{id}", "--format", "{{.ID}}"]);
        Assert.True(string.IsNullOrWhiteSpace(output), output);
    }

    [Fact]
    public void TestRestorer_detecta_dump_que_no_restaura()
    {
        var id = NewId();
        Publish(id, Encoding.UTF8.GetBytes("PGDMP truncado"), 1, []);

        var result = TestRestorer.Run(_dest, id);

        Assert.False(result.Ok);
        AssertNoTestContainer(id);
    }

    [Fact]
    public void TestRestorer_borra_contenedores_colgados_solo_de_este_repositorio()
    {
        var otherRepo = Guid.NewGuid().ToString();
        string Start(string repo) => Shell.Capture("docker", ["run", "-d", "--network", "none", "--label", $"{TestRestorer.Label}={repo}",
            "--entrypoint", "sleep", "postgres:18-alpine", "600"]).Output.Trim();
        var mine = Start(_dest.RepoId);
        var theirs = Start(otherRepo);
        var id = NewId();
        // Uno sin etiqueta con el nombre exacto (versión anterior): ocuparía el nombre, se borra.
        var unlabeled = Shell.Capture("docker", ["run", "-d", "--network", "none", "--name", $"tecnm-prueba-{id}",
            "--entrypoint", "sleep", "postgres:18-alpine", "600"]).Output.Trim();
        try
        {
            Publish(id, Encoding.UTF8.GetBytes("PGDMP truncado"), 1, []);

            var r = TestRestorer.Run(_dest, id);

            Assert.DoesNotContain(TestRestorer.NotStarted, r.Detail); // el nombre quedó libre y la prueba corrió
            AssertNoTestContainer(id);
            string Ids(string repo) => Shell.Capture("docker", ["ps", "-aq", "--filter", $"label={TestRestorer.Label}={repo}"]).Output.Trim();
            Assert.Equal("", Ids(_dest.RepoId));
            Assert.Equal(theirs[..12], Ids(otherRepo));
        }
        finally
        {
            Shell.Capture("docker", ["rm", "-f", "-v", mine, theirs, unlabeled]);
        }
    }

    [Fact]
    public async Task TestRestorer_ok_con_punto_real()
    {
        // Base de origen propia con el mismo esquema mínimo que lee la prueba.
        await using var src = new PostgreSqlBuilder("postgres:18-alpine")
            .WithDatabase("tecnm").WithUsername("tecnm_test").WithPassword(Guid.NewGuid().ToString("N"))
            .WithCleanUp(true).Build();
        await src.StartAsync();
        const string Sql = """
            CREATE SCHEMA inventario;
            CREATE TABLE inventario.audit_log (audit_log_id bigint PRIMARY KEY);
            CREATE TABLE inventario.documents (document_id bigint PRIMARY KEY, storage_key text NOT NULL);
            INSERT INTO inventario.audit_log VALUES (1), (2), (42);
            INSERT INTO inventario.documents VALUES (1, 'a/1.pdf'), (2, 'b/2.png');
            """;
        var exec = await src.ExecAsync(["psql", "-v", "ON_ERROR_STOP=1", "-U", "tecnm_test", "-d", "tecnm", "-c", Sql]);
        Assert.True(exec.ExitCode == 0, exec.Stderr);
        exec = await src.ExecAsync(["pg_dump", "-Fc", "-Z", "zstd:3", "-U", "tecnm_test", "-d", "tecnm", "-f", "/tmp/base.dump"]);
        Assert.True(exec.ExitCode == 0, exec.Stderr);
        var dump = await src.ReadFileAsync("/tmp/base.dump");

        var id = NewId();
        Publish(id, dump, 42, [("a/1.pdf", Encoding.UTF8.GetBytes("uno")), ("b/2.png", Encoding.UTF8.GetBytes("dos"))]);

        var result = TestRestorer.Run(_dest, id);

        Assert.True(result.Ok, result.Detail);
        AssertNoTestContainer(id);

        // Un blob dañado se detecta.
        var m = _dest.ReadManifest(id)!;
        File.WriteAllText(_dest.BlobPath(m.Documentos[0].Sha256), "otra cosa");
        var bad = TestRestorer.Run(_dest, id);
        Assert.False(bad.Ok);
        Assert.Contains(m.Documentos[0].StorageKey, bad.Detail);
        AssertNoTestContainer(id);
    }
}
