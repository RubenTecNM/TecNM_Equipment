using TecnmCli;
using TecnmCli.Backups;

namespace TecnmInventario.Api.Tests.CliBackups;

/// <summary>Lo de Deployment que no necesita Docker: comandos por contenedor, plan inválido y destino del punto.</summary>
[Collection("AtomicFilesFault")]
public sealed class DeploymentBackupTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tecnm-dep-" + Guid.NewGuid().ToString("N"));

    public DeploymentBackupTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, true);

    private string P(string name) => Path.Combine(_root, name);

    private static BackupPlan Plan(string principal, string? segundo) =>
        BackupPlan.Default with { Destinos = new Destinations(principal, segundo, 2) };

    [Fact]
    public void ServiceCommand_usa_exec_si_corre_y_un_contenedor_de_un_solo_uso_si_no()
    {
        Assert.Equal(["exec", "-T", "api", "find", "/data/documents"], Deployment.ServiceCommand("api", true, "find", "/data/documents"));
        Assert.Equal(["run", "--rm", "--no-deps", "-T", "--entrypoint", "find", "api", "/data/documents"],
            Deployment.ServiceCommand("api", false, "find", "/data/documents"));
        Assert.Equal(["run", "--rm", "--no-deps", "-T", "--entrypoint", "sh", "api", "-c", "x", "sh", "/d"],
            Deployment.ServiceCommand("api", false, "sh", "-c", "x", "sh", "/d"));
    }

    [Fact]
    public void Plan_invalido_no_rompe_el_listado_del_estado()
    {
        Directory.CreateDirectory(P("database"));
        File.WriteAllText(P("database/respaldos.json"), "{ esto no es json");
        var d = new Deployment(_root);
        Assert.Empty(d.BackupStamps());
        Assert.Empty(d.Backups());
        Assert.Equal("{ esto no es json", File.ReadAllText(P("database/respaldos.json"))); // no se reescribe
    }

    [Fact]
    public void Punto_va_al_principal_nuevo()
    {
        var dest = Deployment.OpenForPoint(Plan(P("principal"), null), "repo");
        Assert.Equal(P("principal"), dest.Root);
        Assert.Equal("repo", BackupDestination.ReadRepoId(P("principal")));
    }

    [Fact]
    public void Punto_va_al_segundo_si_el_principal_no_se_puede_crear()
    {
        File.WriteAllText(P("archivo"), "x");
        BackupDestination.Init(P("segundo"), "repo");
        var dest = Deployment.OpenForPoint(Plan(P("archivo/sub"), P("segundo")), "repo"); // carpeta bajo un archivo: IOException
        Assert.Equal(P("segundo"), dest.Root);
    }

    [Fact]
    public void Principal_ajeno_con_archivos_no_se_adopta()
    {
        Directory.CreateDirectory(P("ajeno"));
        File.WriteAllText(P("ajeno/otro.txt"), "x");
        BackupDestination.Init(P("segundo"), "repo");
        Assert.Equal(P("segundo"), Deployment.OpenForPoint(Plan(P("ajeno"), P("segundo")), "repo").Root);
        Assert.Null(BackupDestination.ReadRepoId(P("ajeno")));
    }

    [Fact]
    public void Principal_vacio_sin_marcador_con_repo_existente_no_se_inicia()
    {
        Directory.CreateDirectory(P("montaje"));
        BackupDestination.Init(P("segundo"), "repo");
        Assert.Equal(P("segundo"), Deployment.OpenForPoint(Plan(P("montaje"), P("segundo")), "repo").Root);
        Assert.Empty(Directory.EnumerateFileSystemEntries(P("montaje")));
    }

    [Fact]
    public void Principal_vacio_en_la_primera_vez_se_inicia()
    {
        Directory.CreateDirectory(P("nuevo"));
        Assert.Equal(P("nuevo"), Deployment.OpenForPoint(Plan(P("nuevo"), null), null).Root);
        Assert.NotNull(BackupDestination.ReadRepoId(P("nuevo")));
    }

    [Fact]
    public void Sin_principal_ni_segundo_lanza_error_claro()
    {
        File.WriteAllText(P("archivo"), "x");
        var ex = Assert.Throws<CliException>(() => Deployment.OpenForPoint(Plan(P("archivo/sub"), P("no-hay")), "repo"));
        Assert.Equal("BACKUP_DEST_UNAVAILABLE", ex.Code);
        Assert.False(Directory.Exists(P("no-hay")));
    }
}
