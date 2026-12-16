using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace TecnmInventario.Api.Tests.Integration;

// Administrador local de la CLI (tecnm → Admin): entra con un código de un solo uso solo mientras LoginControl no esté
// configurado; al configurarlo se rechazan el enlace, la sesión abierta y su refresh. HTTP + PostgreSQL real.
[Trait("Category", "Integration")]
public sealed class LocalAdminTests : MaintenanceTestBase
{
    public LocalAdminTests(PostgresContainerFixture fixture)
        : base(fixture) { }

    private const string JwtSecret = "Jwt:Secret";

    [DockerFact]
    public async Task EntraUnaVez_YSeBloqueaAlConfigurarLoginControl()
    {
        var db = await CreateDatabaseAsync();
        var secret = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var code = await NewCodeAsync(db);
        string cookies;

        await using (var open = new ApiFactory(db.ConnectionString, new Dictionary<string, string?> { [JwtSecret] = secret }))
        {
            using var client = Fase52PerimetroTests.NewClient(open);
            var entered = await LoginAsync(client, code);
            Assert.DoesNotContain("error=", entered.Headers.Location!.ToString());
            cookies = string.Join("; ", entered.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0]));
            Assert.Equal(HttpStatusCode.OK, (await MeAsync(client, cookies)).StatusCode);

            Assert.Contains("local_vencido", (await LoginAsync(client, code)).Headers.Location!.ToString());
            Assert.Contains("local_vencido", (await LoginAsync(client, "ABC")).Headers.Location!.ToString());
            var expired = await NewCodeAsync(db);
            await db.ExecuteAsync("update inventario.cli_auth_codes set expires_at = now() - interval '1 second' where used_at is null");
            Assert.Contains("local_vencido", (await LoginAsync(client, expired)).Headers.Location!.ToString());
        }

        Assert.Equal(1, await db.ScalarAsync<long>("select count(*) from inventario.app_users where username = 'admin:local'"));
        Assert.Equal(1, await db.ScalarAsync<long>("select count(*) from inventario.audit_log where table_name = 'cli_auth_codes' and action = 'UPDATE'"));

        var fresh = await NewCodeAsync(db);
        await using var locked = new ApiFactory(db.ConnectionString, new Dictionary<string, string?>
        {
            [JwtSecret] = secret,
            ["Auth:LoginControl:BaseUrl"] = "https://login.test",
            ["Auth:AllowedEmailDomains:0"] = "test.local",
            ["Auth:AdminEmails:0"] = "admin@test.local",
            ["Auth:LoginControl:ModuleId"] = Guid.NewGuid().ToString(),
            ["Auth:LoginControl:ApiKey"] = new string('k', 64),
        }, configureTestServices: s => s.AddHttpClient("CentralLogin").ConfigurePrimaryHttpMessageHandler(() => new Central { Up = true }));
        using var lockedClient = Fase52PerimetroTests.NewClient(locked);
        Assert.Contains("local_bloqueado", (await LoginAsync(lockedClient, fresh)).Headers.Location!.ToString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await MeAsync(lockedClient, cookies)).StatusCode);

        using var refresh = new HttpRequestMessage(HttpMethod.Post, "/api/auth/refresh");
        refresh.Headers.Add("Cookie", cookies);
        refresh.Headers.Add("X-CSRF-Token", cookies.Split("; ").First(c => c.Contains("csrf", StringComparison.OrdinalIgnoreCase)).Split('=', 2)[1]);
        Assert.Equal(HttpStatusCode.Unauthorized, (await lockedClient.SendAsync(refresh)).StatusCode);
        Assert.Equal(0, await db.ScalarAsync<long>("select count(*) from inventario.refresh_tokens where revoked_at is null"));
    }

    private const string Password = "una-clave-de-prueba";

    private sealed class Central : HttpMessageHandler
    {
        public bool Up { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(Up ? HttpStatusCode.OK : HttpStatusCode.BadGateway));
    }

    private static async Task<(HttpStatusCode Status, string Body, string Cookies)> PasswordAsync(HttpClient client, string password)
    {
        var response = await client.PostAsJsonAsync("/api/auth/local-login", new { password });
        var cookies = response.Headers.TryGetValues("Set-Cookie", out var set) ? string.Join("; ", set.Select(c => c.Split(';')[0])) : "";
        return (response.StatusCode, await response.Content.ReadAsStringAsync(), cookies);
    }

    private static Task SetPasswordAsync(PostgresDatabase db, string? password) =>
        db.ExecuteAsync(TecnmCli.Deployment.LocalPasswordSql(password is null ? null : TecnmCli.AdminPassword.Hash(password)));

    [DockerFact]
    public async Task Contrasena_SinLoginControl_Entra_SeBloqueaTrasFallos_YSobreviveALaActualizacion()
    {
        var db = await CreateDatabaseAsync();
        await using var factory = new ApiFactory(db.ConnectionString);
        using var client = Fase52PerimetroTests.NewClient(factory);

        // Sin contraseña fijada no se ofrece ni entra.
        Assert.Contains("\"localAdmin\":false", await client.GetStringAsync("/api/auth/providers"));
        Assert.Equal(HttpStatusCode.BadRequest, (await PasswordAsync(client, Password)).Status);

        await SetPasswordAsync(db, Password);
        Assert.Contains("\"localAdmin\":true", await client.GetStringAsync("/api/auth/providers"));
        var ok = await PasswordAsync(client, Password);
        Assert.Equal(HttpStatusCode.OK, ok.Status);
        Assert.Contains("ADMIN", ok.Body);
        Assert.Equal(HttpStatusCode.OK, (await MeAsync(client, ok.Cookies)).StatusCode);

        // Tope de 1 hora: refresh de 45 min + JWT de 15, y renovar no lo alarga.
        const string life = "select extract(epoch from max(expires_at) - min(created_at))::int from inventario.refresh_tokens";
        Assert.InRange(await db.ScalarAsync<int>(life), 2690, 2710);
        await db.ExecuteAsync("update inventario.refresh_tokens set created_at = created_at - interval '30 minutes', expires_at = expires_at - interval '30 minutes'");
        using (var refresh = new HttpRequestMessage(HttpMethod.Post, "/api/auth/refresh"))
        {
            refresh.Headers.Add("Cookie", ok.Cookies);
            refresh.Headers.Add("X-CSRF-Token", ok.Cookies.Split("; ").First(c => c.Contains("csrf", StringComparison.OrdinalIgnoreCase)).Split('=', 2)[1]);
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(refresh)).StatusCode);
        }
        Assert.InRange(await db.ScalarAsync<int>(life), 2690, 2710);

        // Cada actualización corre este script: la contraseña se queda.
        await db.ExecuteAsync(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Sql", "solo-logincontrol.sql")));
        Assert.Equal(1, await db.ScalarAsync<long>("select count(*) from inventario.refresh_tokens where revoked_at is null"));
        Assert.Equal(HttpStatusCode.OK, (await PasswordAsync(client, Password)).Status);

        // Intentos a la vez: no pasan del límite y la contraseña buena también espera. Desde otra IP se puede entrar.
        await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => PasswordAsync(client, "equivocada-123")));
        const string failed = "select count(*) from inventario.audit_log where new_data->>'LocalLogin' = 'failed'";
        Assert.Equal(5, await db.ScalarAsync<long>(failed));
        var locked = await PasswordAsync(client, Password);
        Assert.Equal(HttpStatusCode.BadRequest, locked.Status);
        Assert.Contains("Demasiados intentos", locked.Body);
        await using (var other = new ApiFactory(db.ConnectionString, clientIp: "10.0.0.9"))
        {
            using var otherClient = Fase52PerimetroTests.NewClient(other);
            Assert.Equal(HttpStatusCode.OK, (await PasswordAsync(otherClient, Password)).Status);
        }

        // Quitarla cierra las sesiones y deja de ofrecerse. El hash nunca llega a la auditoría.
        await SetPasswordAsync(db, null);
        Assert.Equal(0, await db.ScalarAsync<long>("select count(*) from inventario.refresh_tokens where revoked_at is null"));
        Assert.Contains("\"localAdmin\":false", await client.GetStringAsync("/api/auth/providers"));
        Assert.Equal(0, await db.ScalarAsync<long>("select count(*) from inventario.audit_log where new_data::text ~ '[0-9A-F]{32}' or old_data::text ~ '[0-9A-F]{32}'"));
    }

    [DockerFact]
    public async Task Contrasena_ConLoginControl_SoloMientrasNoResponde()
    {
        var db = await CreateDatabaseAsync();
        await SetPasswordAsync(db, Password);
        var central = new Central { Up = true };
        await using var factory = new ApiFactory(db.ConnectionString, new Dictionary<string, string?>
        {
            ["Auth:LoginControl:BaseUrl"] = "https://login.test",
            ["Auth:AllowedEmailDomains:0"] = "test.local",
            ["Auth:AdminEmails:0"] = "admin@test.local",
            ["Auth:LoginControl:ModuleId"] = Guid.NewGuid().ToString(),
            ["Auth:LoginControl:ApiKey"] = new string('k', 64),
        }, configureTestServices: s => s.AddHttpClient("CentralLogin").ConfigurePrimaryHttpMessageHandler(() => central));
        using var client = Fase52PerimetroTests.NewClient(factory);
        // Equivale a esperar los 30 s que se recuerda la última comprobación.
        void Expire() => ((MemoryCache)factory.Services.GetRequiredService<IMemoryCache>()).Clear();

        var rejected = await PasswordAsync(client, Password);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.Status);
        Assert.Contains("LoginControl está disponible", rejected.Body);

        central.Up = false;
        Expire();
        Assert.Contains("\"localAdmin\":true", await client.GetStringAsync("/api/auth/providers"));
        var entered = await PasswordAsync(client, Password);
        Assert.Equal(HttpStatusCode.OK, entered.Status);
        Assert.Equal(HttpStatusCode.OK, (await MeAsync(client, entered.Cookies)).StatusCode);

        central.Up = true;
        Expire();
        Assert.Equal(HttpStatusCode.Unauthorized, (await MeAsync(client, entered.Cookies)).StatusCode);
    }

    private static Task<HttpResponseMessage> LoginAsync(HttpClient client, string code) => client.GetAsync($"/api/auth/local-admin?code={code}");

    private static async Task<HttpResponseMessage> MeAsync(HttpClient client, string cookies)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me");
        request.Headers.Add("Cookie", cookies);
        return await client.SendAsync(request);
    }

    // El mismo SQL que ejecuta la CLI; aquí :'h' se sustituye por el literal del hash.
    private static async Task<string> NewCodeAsync(PostgresDatabase db)
    {
        var code = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        await using var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            TecnmCli.Deployment.LocalAdminSql.Replace(":'h'", $"'{TecnmCli.Deployment.HashCode(code)}'"), connection);
        await command.ExecuteNonQueryAsync();
        return code;
    }
}
