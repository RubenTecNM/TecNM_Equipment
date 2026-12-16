using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using TecnmInventario.Api.Common.Security;

namespace TecnmInventario.Api.Tests;

/// <summary>Arranque fuera de Development sin LoginControl configurado, y listas de correos/dominios de Auth.</summary>
public class SecurityStartupExternalProvidersTests
{
    [Fact]
    public void Arranque_SinLoginControlConfigurado_NoExigeNada()
    {
        SecurityStartupValidator.ValidateExternalProviders(isDevelopment: false, new AuthOptions());
    }

    [Fact]
    public void AdminEmails_AceptaListaSeparadaPorComas_ConTrimYMinusculas()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Auth:AdminEmails:0"] = " Ana@Ejemplo.edu.mx , luis@ejemplo.edu.mx,",
            ["Auth:AdminEmails:1"] = "ana@ejemplo.edu.mx",
            ["Auth:AllowedEmailDomains:0"] = "Ejemplo.edu.mx, otro.edu.mx"
        }).Build();

        var options = config.GetSection(AuthOptions.SectionName).Get<AuthOptions>()!;

        Assert.Equal(["ana@ejemplo.edu.mx", "luis@ejemplo.edu.mx"], options.AdminEmails);
        Assert.Equal(["ejemplo.edu.mx", "otro.edu.mx"], options.AllowedEmailDomains);
    }
}

/// <summary>/api/auth/providers ofrece las entradas de prueba solo con el simulador (Development + DevStub).</summary>
public class DevLoginsProvidersTests
{
    private sealed class Env(string name) : Microsoft.Extensions.Hosting.IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "t";
        public string ContentRootPath { get; set; } = "";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    private static async Task<TecnmInventario.Api.Modules.Auth.GetProvidersResponse> Providers(string environment, bool devStub)
    {
        var options = new AuthOptions
        {
            AdminEmails = ["admin@test.local"],
            LoginControl = { DevStub = devStub, DevAdminEmail = "admin@test.local", DevUserEmail = "usuario@test.local" },
        };
        await using var context = new TecnmInventario.Api.Data.TecnmInventarioDbContext(
            new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<TecnmInventario.Api.Data.TecnmInventarioDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var service = new TecnmInventario.Api.Modules.Auth.AuthService(
            context, null!, null!, null!, null!, Microsoft.Extensions.Options.Options.Create(options), null!, null!, null!, new Env(environment), null!,
            TestRunners.NoValidators, TestRunners.Inline, null!);
        return await service.GetProvidersAsync(new TecnmInventario.Api.Modules.Auth.GetProvidersQuery(), default);
    }

    [Fact]
    public async Task DevLogins_SoloEnDevelopmentConDevStub()
    {
        var dev = await Providers("Development", devStub: true);
        Assert.Equal(["admin@test.local", "usuario@test.local"], dev.DevLogins!.Select(d => d.Email));

        Assert.Null((await Providers("Development", devStub: false)).DevLogins);
        Assert.Null((await Providers("Production", devStub: true)).DevLogins);
    }

    [Fact]
    public void DevStub_FueraDeDevelopment_NoArranca()
    {
        var options = new AuthOptions { LoginControl = { DevStub = true } };
        Assert.Throws<InvalidOperationException>(() => SecurityStartupValidator.ValidateExternalProviders(isDevelopment: false, options));
    }

    [Fact]
    public void AdminDeDev_EsAdmin_YUsuarioDeDev_No()
    {
        var options = new AuthOptions { AdminEmails = ["Admin@test.local"] };
        Assert.Contains("admin@test.local", options.AdminEmails);
        Assert.DoesNotContain("usuario@test.local", options.AdminEmails);
    }
}
