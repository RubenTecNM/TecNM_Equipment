using System.Data.Common;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TecnmInventario.Api.Core.Entities;
using TecnmInventario.Api.Data;
using TecnmInventario.Api.Modules.Auth;

namespace TecnmInventario.Api.Tests.Integration;

// ═══════════════════════════════════════════════════════════════════════════
// C2: login central (LoginControl) sobre la API real y PostgreSQL. El canje con
// LoginControl es falso (handler del HttpClient con nombre): devuelve la identidad
// que pida cada caso. Datos ficticios (dominio tecnm.test).
// ═══════════════════════════════════════════════════════════════════════════

[Trait("Category", "Integration")]
public sealed class CentralLoginIntegrationTests : PostgresTestBase
{
    private const string Domain = "tecnm.test";
    private const string Spa = "https://inv.test";
    private static readonly string Code = new('c', 64);
    private static readonly string Ticket = new('d', 64);

    public CentralLoginIntegrationTests(PostgresContainerFixture fixture)
        : base(fixture) { }

    private sealed class FakeExchange : HttpMessageHandler
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public string? GoogleEmail { get; set; }
        public string? MicrosoftEmail { get; set; }
        public HttpStatusCode ValidateSessionStatus { get; set; } = HttpStatusCode.NoContent;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/validate-session", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(ValidateSessionStatus));

            var body = System.Text.Json.JsonSerializer.Serialize(new
            {
                user = new
                {
                    id = Id,
                    firstNames = "Persona",
                    paternalLastName = "Prueba",
                    maternalLastName = (string?)null,
                    googleEmail = GoogleEmail,
                    microsoftEmail = MicrosoftEmail,
                },
                session = new { id = Guid.NewGuid(), expiresAt = DateTimeOffset.UtcNow.AddHours(1) },
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }

    // Simula la carrera: justo antes de guardar el alta, otra transacción inserta
    // una cuenta con el mismo correo (23505 en el índice único de email).
    private sealed class RaceInterceptor(string connectionString, string email) : SaveChangesInterceptor
    {
        private bool _fired;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var adding = eventData.Context!.ChangeTracker.Entries<AppUser>()
                .Any(e => e.State == EntityState.Added && e.Entity.Email == email);
            if (adding && !_fired)
            {
                _fired = true;
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync(cancellationToken);
                await using var command = new NpgsqlCommand($"""
                    INSERT INTO inventario.app_users (username, email, password_hash, first_name, last_name, role_id, status)
                    SELECT 'carrera_ganadora', '{email}', 'x', 'Otra', 'Alta', role_id, 'activo'
                    FROM inventario.roles WHERE code = 'USUARIO_GENERAL'
                    """, connection);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            return result;
        }
    }

    private sealed class Env : IAsyncDisposable
    {
        public required PostgresDatabase Db { get; init; }
        public required ApiFactory Factory { get; init; }
        public required HttpClient Client { get; init; }
        public required FakeExchange Central { get; init; }
        public string? AccessCookie { get; private set; }
        public string? RefreshCookie { get; private set; }

        // Double-submit CSRF: basta con que cookie y cabecera coincidan.
        public async Task<HttpResponseMessage> RefreshAsync()
        {
            var csrf = Guid.NewGuid().ToString("N");
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/refresh");
            request.Headers.Add("Cookie", $"{RefreshCookie}; tecnm_csrf={csrf}");
            request.Headers.Add("X-CSRF-Token", csrf);
            var response = await Client.SendAsync(request);
            // El refresh rota el token: la siguiente renovación usa el nuevo.
            if (response.Headers.TryGetValues("Set-Cookie", out var values)
                && values.FirstOrDefault(v => v.StartsWith("tecnm_rt=", StringComparison.Ordinal)) is { } rt)
                RefreshCookie = rt.Split(';')[0];
            return response;
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await Factory.DisposeAsync();
            await Db.DisposeAsync();
        }

        public Task<long> InsertUserAsync(string username, string email, string role, string status = "activo", bool deleted = false)
            => Db.ScalarAsync<long>($"""
                INSERT INTO inventario.app_users (username, email, password_hash, first_name, last_name, role_id, status, is_deleted, deleted_at)
                SELECT '{username}', '{email}', 'x', 'Usuario', 'Central', role_id, '{status}', {(deleted ? "true" : "false")}, {(deleted ? "now()" : "NULL")}
                FROM inventario.roles WHERE code = '{role}'
                RETURNING user_id
                """);

        public Task<string> RoleOfAsync(long userId) => Db.ScalarAsync<string>(
            $"SELECT r.code FROM inventario.app_users u JOIN inventario.roles r ON r.role_id = u.role_id WHERE u.user_id = {userId}");

        public Task<long> LinksAsync() => Db.ScalarAsync<long>(
            $"SELECT count(*) FROM inventario.user_external_logins WHERE provider = '{AuthService.Provider}'");

        public Task<long> UsersWithEmailAsync(string email) => Db.ScalarAsync<long>(
            $"SELECT count(*) FROM inventario.app_users WHERE lower(email) = '{email.ToLowerInvariant().Replace("'", "''")}'");

        /// <summary>Paso 1 (ticket) y paso 2 (code + state) como lo hace el navegador. Devuelve la redirección final.</summary>
        public async Task<(string Location, bool SessionCookie)> LoginAsync()
        {
            var step1 = await Client.GetAsync($"/auth/remote-login?ticket={Ticket}");
            Assert.Equal(HttpStatusCode.Redirect, step1.StatusCode);
            var authorize = step1.Headers.Location!.ToString();
            var state = QueryHelpers.ParseQuery(new Uri(authorize).Query)["state"].ToString();
            var cookie = step1.Headers.GetValues("Set-Cookie").First(c => c.StartsWith(AuthService.StateCookie + "=", StringComparison.Ordinal));
            var stateCookie = cookie.Split(';')[0];

            using var request = new HttpRequestMessage(HttpMethod.Get, $"/auth/remote-login?code={Code}&state={Uri.EscapeDataString(state)}");
            request.Headers.Add("Cookie", stateCookie);
            var step2 = await Client.SendAsync(request);
            Assert.Equal(HttpStatusCode.Redirect, step2.StatusCode);
            AccessCookie = step2.Headers.TryGetValues("Set-Cookie", out var values)
                ? values.FirstOrDefault(v => v.StartsWith("tecnm_at=", StringComparison.Ordinal))?.Split(';')[0] : null;
            RefreshCookie = values?.FirstOrDefault(v => v.StartsWith("tecnm_rt=", StringComparison.Ordinal))?.Split(';')[0];
            var session = AccessCookie is not null;
            return (step2.Headers.Location!.ToString(), session);
        }
    }

    private async Task<Env> CreateEnvAsync(string? raceEmail = null, string? adminEmail = null)
    {
        var db = await CreateDatabaseAsync();
        var central = new FakeExchange();
        var settings = new Dictionary<string, string?>
        {
            ["Auth:SpaBaseUrl"] = Spa,
            ["Auth:AllowedEmailDomains:0"] = Domain,
            ["Auth:LoginControl:BaseUrl"] = "https://login.test",
            ["Auth:LoginControl:ModuleId"] = Guid.NewGuid().ToString(),
            ["Auth:LoginControl:ApiKey"] = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
        };
        if (adminEmail is not null) settings["Auth:AdminEmails:0"] = adminEmail;

        var factory = new ApiFactory(db.ConnectionString, settings, configureTestServices: services =>
        {
            services.AddHttpClient("CentralLogin").ConfigurePrimaryHttpMessageHandler(() => central);
            if (raceEmail is not null)
            {
                services.ConfigureDbContext<TecnmInventarioDbContext>(o => o.AddInterceptors(new RaceInterceptor(db.ConnectionString, raceEmail)));
            }
        });
        return new Env { Db = db, Factory = factory, Client = Fase52PerimetroTests.NewClient(factory), Central = central };
    }

    private static void AssertRejected((string Location, bool SessionCookie) result)
    {
        Assert.Equal($"{Spa}/login?error={AuthService.ErrorNoAccess}", result.Location);
        Assert.False(result.SessionCookie);
    }

    // ── Cliente HTTP del canje ─────────────────────────────────────────────

    [Fact]
    public async Task ClienteDelCanje_NoSigueRedirecciones()
    {
        await using var factory = new ApiFactory();
        var handlers = factory.Services.GetRequiredService<IHttpMessageHandlerFactory>();

        HttpMessageHandler handler = handlers.CreateHandler("CentralLogin");
        while (handler is DelegatingHandler delegating) handler = delegating.InnerHandler!;

        var primary = Assert.IsType<SocketsHttpHandler>(handler);
        Assert.False(primary.AllowAutoRedirect);
    }

    // ── Vínculo por correo ─────────────────────────────────────────────────

    // El rol lo decide Auth:AdminEmails en cada login: una cuenta con rol mayor se liga y baja a USUARIO_GENERAL.
    [DockerFact]
    public async Task VincularPorCorreo_AdminFueraDeAdminEmails_Entra_Y_BajaAUsuarioGeneral()
    {
        const string role = "ADMIN";
        await using var env = await CreateEnvAsync();
        var userId = await env.InsertUserAsync("cl_alto", $"alto@{Domain}", role);
        env.Central.GoogleEmail = $"Alto@{Domain}";

        var result = await env.LoginAsync();

        Assert.Equal($"{Spa}/", result.Location);
        Assert.Equal(1, await env.LinksAsync());
        Assert.Equal("USUARIO_GENERAL", await env.RoleOfAsync(userId));
        Assert.Equal(1, await env.Db.ScalarAsync<long>(
            $"SELECT count(*) FROM inventario.audit_log WHERE table_name = 'app_users' AND action = 'UPDATE' AND record_id = {userId}"));
    }

    [DockerFact]
    public async Task CorreoEnAdminEmails_SuCuentaEntraComoAdmin()
    {
        await using var env = await CreateEnvAsync(adminEmail: $"Jefe@{Domain}");
        var userId = await env.InsertUserAsync("cl_jefe", $"jefe@{Domain}", "USUARIO_GENERAL");
        env.Central.MicrosoftEmail = $"jefe@{Domain}";

        Assert.Equal($"{Spa}/", (await env.LoginAsync()).Location);
        Assert.Equal("ADMIN", await env.RoleOfAsync(userId));
    }

    // Salir de AdminEmails cierra la sesión al renovar; seguir dentro la renueva normal.
    [DockerFact]
    public async Task Refresh_AdminFueraDeAdminEmails_CierraLaSesion()
    {
        await using var env = await CreateEnvAsync(adminEmail: $"jefa@{Domain}");
        var userId = await env.InsertUserAsync("cl_jefa", $"jefa@{Domain}", "USUARIO_GENERAL");
        env.Central.MicrosoftEmail = $"jefa@{Domain}";
        Assert.True((await env.LoginAsync()).SessionCookie);
        Assert.Equal("ADMIN", await env.RoleOfAsync(userId));

        Assert.Equal(HttpStatusCode.OK, (await env.RefreshAsync()).StatusCode);

        // Equivale a quitarla de la lista: ni su cuenta ni su vínculo coinciden ya.
        await env.Db.ScalarAsync<long>($"WITH u AS (UPDATE inventario.app_users SET email = 'otra@{Domain}' WHERE user_id = {userId} RETURNING 1), " +
            $"l AS (UPDATE inventario.user_external_logins SET email = 'otra@{Domain}' WHERE user_id = {userId} RETURNING 1) SELECT count(*) FROM u");
        Assert.Equal(HttpStatusCode.Unauthorized, (await env.RefreshAsync()).StatusCode);
        Assert.Equal(0, await env.Db.ScalarAsync<long>(
            $"SELECT count(*) FROM inventario.refresh_tokens WHERE user_id = {userId} AND revoked_at IS NULL"));
    }

    // 3FN: el id de LoginControl sale del vínculo (no del token); sin vínculo, renovar cierra la sesión.
    [DockerFact]
    public async Task Refresh_SinVinculoDeLoginControl_CierraLaSesion()
    {
        await using var env = await CreateEnvAsync();
        var userId = await env.InsertUserAsync("cl_sinvinculo", $"sinvinculo@{Domain}", "USUARIO_GENERAL");
        env.Central.MicrosoftEmail = $"sinvinculo@{Domain}";
        Assert.True((await env.LoginAsync()).SessionCookie);
        Assert.Equal(HttpStatusCode.OK, (await env.RefreshAsync()).StatusCode);

        await env.Db.ExecuteAsync($"DELETE FROM inventario.user_external_logins WHERE user_id = {userId}");

        Assert.Equal(HttpStatusCode.Unauthorized, (await env.RefreshAsync()).StatusCode);
        Assert.Equal(0, await env.Db.ScalarAsync<long>(
            $"SELECT count(*) FROM inventario.refresh_tokens WHERE user_id = {userId} AND revoked_at IS NULL"));
    }

    // Contrato sección 6: validate-session en la petición protegida; 401 central = 401 local.
    [DockerTheory]
    [InlineData(HttpStatusCode.NoContent, HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized)]
    public async Task PeticionProtegida_ValidaLaSesionCentral(HttpStatusCode central, HttpStatusCode expected)
    {
        await using var env = await CreateEnvAsync();
        env.Central.MicrosoftEmail = $"sesion@{Domain}";
        Assert.True((await env.LoginAsync()).SessionCookie);

        env.Central.ValidateSessionStatus = central;
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me");
        request.Headers.Add("Cookie", env.AccessCookie);
        var me = await env.Client.SendAsync(request);

        Assert.Equal(expected, me.StatusCode);
    }

    [DockerFact]
    public async Task VincularPorCorreo_UsuarioGeneralDeDominioPermitido_Vincula_Y_Audita()
    {
        await using var env = await CreateEnvAsync();
        var userId = await env.InsertUserAsync("cl_general", $"general@{Domain}", "USUARIO_GENERAL");
        env.Central.MicrosoftEmail = $"general@{Domain}";

        var result = await env.LoginAsync();

        Assert.Equal($"{Spa}/", result.Location);
        Assert.True(result.SessionCookie);
        Assert.Equal(userId, await env.Db.ScalarAsync<long>(
            $"SELECT user_id FROM inventario.user_external_logins WHERE provider = '{AuthService.Provider}'"));
        Assert.Equal(1, await env.Db.ScalarAsync<long>(
            "SELECT count(*) FROM inventario.audit_log WHERE table_name = 'user_external_logins' AND action = 'INSERT'"));
    }

    [DockerFact]
    public async Task VincularPorCorreo_DominioNoPermitido_Rechazado()
    {
        await using var env = await CreateEnvAsync();
        await env.InsertUserAsync("cl_ajeno", "ajeno@otro.test", "USUARIO_GENERAL");
        env.Central.GoogleEmail = "ajeno@otro.test";

        AssertRejected(await env.LoginAsync());
        Assert.Equal(0, await env.LinksAsync());
    }

    // ── Alta automática ────────────────────────────────────────────────────

    [DockerFact]
    public async Task SinCuenta_AltaAutomaticaSiempreActiva_CreaUsuarioGeneral()
    {
        await using var env = await CreateEnvAsync();
        env.Central.MicrosoftEmail = $"nuevo@{Domain}";

        var result = await env.LoginAsync();

        Assert.Equal($"{Spa}/", result.Location);
        Assert.Equal("USUARIO_GENERAL", await env.Db.ScalarAsync<string>($"""
            SELECT r.code FROM inventario.app_users u JOIN inventario.roles r ON r.role_id = u.role_id
            WHERE u.email = 'nuevo@{Domain}'
            """));
    }

    [DockerTheory]
    [InlineData("inactivo", false)]
    [InlineData("activo", true)]
    public async Task CuentaInactivaOBorradaConEseCorreo_Rechazado_SinCrearOtra(string status, bool deleted)
    {
        await using var env = await CreateEnvAsync();
        await env.InsertUserAsync("cl_baja", $"baja@{Domain}", "USUARIO_GENERAL", status, deleted);
        env.Central.MicrosoftEmail = $"baja@{Domain}";

        AssertRejected(await env.LoginAsync());
        Assert.Equal(1, await env.UsersWithEmailAsync($"baja@{Domain}"));
        Assert.Equal(0, await env.LinksAsync());
    }

    [DockerFact]
    public async Task UsernameDeUnaCuentaInactiva_Rechazado_SinCrear()
    {
        await using var env = await CreateEnvAsync();
        await env.InsertUserAsync("maria", "maria@otro.test", "USUARIO_GENERAL", "inactivo");
        env.Central.MicrosoftEmail = $"maria@{Domain}";

        AssertRejected(await env.LoginAsync());
        Assert.Equal(0, await env.UsersWithEmailAsync($"maria@{Domain}"));
    }

    // C2c (B2): el username derivado del correo cumple las mismas reglas que el alta manual
    // (RegisterValidator: ^[a-z0-9._-]+$ y como máximo DbFieldLengths.Users.Username); si no, rechazo sin filas.
    [DockerTheory]
    [InlineData("josé.pérez")]
    [InlineData("o'brien")]
    [InlineData("ana+inventario")]
    [InlineData("ñandú")]
    [InlineData("nombre-con-sesenta-y-un-caracteres-en-la-parte-local-xxxxxxxx")]
    public async Task AltaAutomatica_UsernameDerivadoInvalido_Rechazado_SinFilas(string localPart)
    {
        Assert.True(localPart.Length <= 64);
        var email = $"{localPart}@{Domain}";
        await using var env = await CreateEnvAsync();
        env.Central.MicrosoftEmail = email;

        AssertRejected(await env.LoginAsync());
        Assert.Equal(0, await env.UsersWithEmailAsync(email));
        Assert.Equal(0, await env.LinksAsync());
        Assert.Equal(0, await env.Db.ScalarAsync<long>(
            "SELECT count(*) FROM inventario.audit_log WHERE table_name IN ('app_users', 'user_external_logins')"));
    }

    [DockerFact]
    public async Task AltaAutomatica_UsernameDeUnaCuentaBorrada_Rechazado_SinCrear()
    {
        await using var env = await CreateEnvAsync();
        // Cuenta activa pero borrada (is_deleted): su username sigue ocupando el índice único.
        await env.InsertUserAsync("lucia", "lucia@otro.test", "USUARIO_GENERAL", "activo", deleted: true);
        env.Central.MicrosoftEmail = $"lucia@{Domain}";

        AssertRejected(await env.LoginAsync());
        Assert.Equal(0, await env.UsersWithEmailAsync($"lucia@{Domain}"));
        Assert.Equal(1, await env.Db.ScalarAsync<long>("SELECT count(*) FROM inventario.app_users WHERE lower(username) LIKE 'lucia%'"));
        Assert.Equal(0, await env.LinksAsync());
    }

    [DockerFact]
    public async Task AltaAutomatica_UsernameValidoConPuntoGuionYGuionBajo_Crea()
    {
        var email = $"ana.maria_lopez-1@{Domain}";
        await using var env = await CreateEnvAsync();
        env.Central.MicrosoftEmail = email;

        var result = await env.LoginAsync();

        Assert.Equal($"{Spa}/", result.Location);
        Assert.Equal("ana.maria_lopez-1", await env.Db.ScalarAsync<string>(
            $"SELECT username FROM inventario.app_users WHERE email = '{email}'"));
    }

    [DockerFact]
    public async Task CarreraEnElAlta_23505_RechazoLimpio_SinFilasAMedias()
    {
        var email = $"carrera@{Domain}";
        await using var env = await CreateEnvAsync(raceEmail: email);
        env.Central.MicrosoftEmail = email;

        AssertRejected(await env.LoginAsync());
        // Solo queda la cuenta que "ganó" la carrera; la del alta se revirtió completa.
        Assert.Equal(1, await env.UsersWithEmailAsync(email));
        Assert.Equal("carrera_ganadora", await env.Db.ScalarAsync<string>($"SELECT username FROM inventario.app_users WHERE email = '{email}'"));
        Assert.Equal(0, await env.LinksAsync());
        Assert.Equal(0, await env.Db.ScalarAsync<long>(
            "SELECT count(*) FROM inventario.audit_log WHERE table_name IN ('app_users', 'user_external_logins')"));
    }
}
