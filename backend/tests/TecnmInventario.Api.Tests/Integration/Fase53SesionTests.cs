using TecnmInventario.Api.Common.Authorization;
using Microsoft.Extensions.Caching.Memory;
using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TecnmInventario.Api.Common.Security;
using TecnmInventario.Api.Core.Entities;
using TecnmInventario.Api.Data;
using TecnmInventario.Api.Modules.Auth;

namespace TecnmInventario.Api.Tests.Integration;

// ═══════════════════════════════════════════════════════════════════════════
// Subcheckpoint 5.3: sesión. Todo por HTTP contra la API real (ApiFactory) y
// el PostgreSQL efímero. Los JWT salen del login real de la API: ningún test
// firma tokens a mano.
//
// Las cookies son Secure (entorno Testing): HttpClient no las reenviaría por
// http, así que se leen de Set-Cookie y se mandan a mano en la cabecera Cookie.
// ═══════════════════════════════════════════════════════════════════════════

[Trait("Category", "Integration")]
public sealed class Fase53SesionTests : PostgresTestBase
{
    private const string Password = "Sd53Correcta!";

    public Fase53SesionTests(PostgresContainerFixture fixture)
        : base(fixture) { }

    // ── S0: login (receptor de LoginControl, con un LoginControl falso) ───

    private sealed class FakeCentral : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    user = new
                    {
                        id = Guid.NewGuid(), firstNames = "Persona", paternalLastName = "Prueba", maternalLastName = (string?)null,
                        googleEmail = "sd53_central@tecnm.test", microsoftEmail = (string?)null,
                    },
                    session = new { id = Guid.NewGuid(), expiresAt = DateTimeOffset.UtcNow.AddHours(1) },
                }),
            });
    }

    private static ApiFactory CentralFactory(PostgresDatabase db, IInterceptor failure) => new(db.ConnectionString,
        new Dictionary<string, string?>
        {
            ["Auth:SpaBaseUrl"] = "https://inv.test",
            ["Auth:AllowedEmailDomains:0"] = "tecnm.test",
            ["Auth:LoginControl:BaseUrl"] = "https://login.test",
            ["Auth:LoginControl:ModuleId"] = Guid.NewGuid().ToString(),
            ["Auth:LoginControl:ApiKey"] = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
        },
        configureTestServices: services =>
        {
            services.AddHttpClient("CentralLogin").ConfigurePrimaryHttpMessageHandler(() => new FakeCentral());
            services.ConfigureDbContext<TecnmInventarioDbContext>(o => o.AddInterceptors(failure));
        });

    /// <summary>Paso 1 (ticket) sin fallos; arma el fallo y hace el paso 2 (code + state).</summary>
    private static async Task<HttpResponseMessage> RemoteLoginWithFailureAsync(HttpClient client, Action arm)
    {
        var step1 = await client.GetAsync($"/auth/remote-login?ticket={new string('d', 64)}");
        Assert.Equal(HttpStatusCode.Redirect, step1.StatusCode);
        var state = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(step1.Headers.Location!.Query)["state"].ToString();
        var stateCookie = step1.Headers.GetValues("Set-Cookie").First(c => c.StartsWith(AuthService.StateCookie + "=", StringComparison.Ordinal)).Split(';')[0];

        arm();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/auth/remote-login?code={new string('c', 64)}&state={Uri.EscapeDataString(state)}");
        request.Headers.Add("Cookie", stateCookie);
        return await client.SendAsync(request);
    }

    private static async Task AssertNoSessionAsync(PostgresDatabase db, HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.DoesNotContain(SetCookies(response), c => c.StartsWith("tecnm_at=", StringComparison.Ordinal) || c.StartsWith("tecnm_rt=", StringComparison.Ordinal));
        // Rollback completo: ni la cuenta del alta automática, ni su vínculo, ni la sesión, ni su auditoría.
        Assert.Equal(0, await db.CountAsync("app_users", "email = 'sd53_central@tecnm.test'"));
        Assert.Equal(0, await db.CountAsync("user_external_logins"));
        Assert.Equal(0, await db.CountAsync("refresh_tokens"));
        Assert.Equal(0, await db.CountAsync("audit_log", "table_name IN ('app_users', 'user_external_logins')"));
    }

    [DockerFact]
    public async Task RemoteLogin_FallaElCommit_NoEnviaCookiesDeSesion_NiDejaFilas()
    {
        await using var db = await CreateDatabaseAsync();
        var failure = new FailingCommitInterceptor();
        await using var factory = CentralFactory(db, failure);
        using var client = Fase52PerimetroTests.NewClient(factory);

        var response = await RemoteLoginWithFailureAsync(client, () => failure.Armed = true);

        await AssertNoSessionAsync(db, response);
    }

    // Falla el ÚLTIMO guardado (la sesión), después de crear la cuenta, su vínculo y su auditoría:
    // todo el alta se revierte porque va en una sola transacción.
    [DockerFact]
    public async Task RemoteLogin_FallaUnSaveChanges_NoEnviaCookiesDeSesion_NiDejaFilas()
    {
        await using var db = await CreateDatabaseAsync();
        var failure = new FailingSaveChangesInterceptor
        {
            When = context => context.ChangeTracker.Entries<RefreshToken>().Any(e => e.State == EntityState.Added),
        };
        await using var factory = CentralFactory(db, failure);
        using var client = Fase52PerimetroTests.NewClient(factory);

        var response = await RemoteLoginWithFailureAsync(client, () => failure.Armed = true);

        await AssertNoSessionAsync(db, response);
    }

    // ── S1: cookies solo después de confirmar ──────────────────────────────

    [DockerFact]
    public async Task Refresh_FallaElCommit_NoEnviaSetCookieYElTokenAnteriorSigueValido()
    {
        await using var db = await CreateDatabaseAsync();
        await InsertUserAsync(db, "sd53_commit");
        var failure = new FailingCommitInterceptor();
        await using var factory = new ApiFactory(db.ConnectionString, configureTestServices: services =>
            services.ConfigureDbContext<TecnmInventarioDbContext>(o => o.AddInterceptors(failure)));
        using var client = Fase52PerimetroTests.NewClient(factory);
        var session = await LoginAsync(client, "sd53_commit");

        failure.Armed = true;
        var failed = await PostRefreshAsync(client, session.RefreshToken);
        failure.Armed = false;

        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.False(failed.Headers.Contains("Set-Cookie"),
            "Un 500 no debe dejar cookies: " + string.Join(" | ", SetCookies(failed)));

        // El rollback dejó el token anterior sin revocar: el cliente puede reintentar.
        var retry = await PostRefreshAsync(client, session.RefreshToken);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
    }

    // A1b: sin pasar por HTTP. ExceptionHandlingMiddleware borra Set-Cookie en
    // los 500 (defensa en profundidad) y eso tapa en A1 unas cookies escritas
    // antes del commit; aquí se comprueba el orden del handler por sí solo.
    [DockerFact]
    public async Task Refresh_FallaElCommit_ElHandlerNoEscribeCookies()
    {
        await using var db = await CreateDatabaseAsync();
        var userId = await InsertUserAsync(db, "sd53_orden");
        var rawToken = $"sd53-raw-{Guid.NewGuid():N}";
        await db.ExecuteAsync($"""
            INSERT INTO inventario.refresh_tokens (user_id, token_hash, family_id, expires_at)
            VALUES ({userId}, '{AuthSessionIssuer.HashToken(rawToken)}', '{Guid.NewGuid()}', now() + interval '7 days')
            """);

        var failure = new FailingCommitInterceptor { Armed = true };
        await using var context = new TecnmInventarioDbContext(
            new DbContextOptionsBuilder<TecnmInventarioDbContext>()
                .UseNpgsql(db.ConnectionString).AddInterceptors(failure).Options);
        var cookies = new RecordingCookieWriter(rawToken);
        var issuer = new AuthSessionIssuer(
            context, new FakeTokenGenerator(), cookies, new NoCurrentUser(),
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() }, Options.Create(new AuthOptions()));
        var handler = new AuthService(
            context, null!, null!, issuer, null!, Options.Create(new AuthOptions()), NullLogger<AuthService>.Instance, null!, null!, null!, cookies,
            TestRunners.NoValidators, TestRunners.Inline, null!);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => handler.RefreshSessionAsync(new RefreshSessionCommand(), CancellationToken.None));

        Assert.Equal(0, cookies.Writes);
    }

    // ── S2: CSRF ───────────────────────────────────────────────────────────

    [DockerFact]
    public async Task Csrf_AuthorizationNoBearerConCookieDeSesionSinToken_Rechaza()
    {
        await using var db = await CreateDatabaseAsync();
        await InsertUserAsync(db, "sd53_csrf");
        await using var factory = new ApiFactory(db.ConnectionString);
        using var client = Fase52PerimetroTests.NewClient(factory);
        var session = await LoginAsync(client, "sd53_csrf");

        // Cookie de sesión + Authorization que no es Bearer + sin token CSRF.
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/refresh");
        request.Headers.TryAddWithoutValidation("Authorization", "Basic c2Q1Mzp4");
        request.Headers.Add("Cookie", $"tecnm_rt={session.RefreshToken}");

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [DockerFact]
    public async Task Csrf_BearerSinCookiesDeSesion_NoExigeToken()
    {
        await using var db = await CreateDatabaseAsync();
        await InsertUserAsync(db, "sd53_bearer");
        await using var factory = new ApiFactory(db.ConnectionString);
        using var client = Fase52PerimetroTests.NewClient(factory);
        var session = await LoginAsync(client, "sd53_bearer");

        // POST autenticado solo con Bearer (curl, integraciones): sin CSRF.
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/logout");
        request.Headers.Authorization = new AuthenticationHeaderValue("bearer", session.AccessToken);

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    // ── S3: gracia de reúso del refresh ────────────────────────────────────

    [DockerFact]
    public async Task Refresh_ReusoFueraDeLaGracia_RevocaLaFamilia()
    {
        await using var db = await CreateDatabaseAsync();
        var userId = await InsertUserAsync(db, "sd53_reuso");
        await using var factory = new ApiFactory(db.ConnectionString, new Dictionary<string, string?>
        {
            ["Auth:RefreshReuseGraceSeconds"] = "1"
        });
        using var client = Fase52PerimetroTests.NewClient(factory);
        var first = await LoginAsync(client, "sd53_reuso");

        var rotated = await PostRefreshAsync(client, first.RefreshToken);
        Assert.Equal(HttpStatusCode.OK, rotated.StatusCode);
        var second = ReadCookie(rotated, "tecnm_rt");

        await Task.Delay(TimeSpan.FromMilliseconds(1500));

        // Reúso del token ya rotado fuera de la gracia: posible robo.
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostRefreshAsync(client, first.RefreshToken)).StatusCode);

        // Toda la familia queda revocada, incluido el token vigente.
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostRefreshAsync(client, second)).StatusCode);
        Assert.Equal(0, await db.CountAsync("refresh_tokens", $"user_id = {userId} AND revoked_at IS NULL"));
    }

    // ── S4: el estado del usuario se comprueba en cada petición ────────────

    [DockerFact]
    public async Task TokenVigente_UsuarioDesactivado_Devuelve401()
    {
        await using var db = await CreateDatabaseAsync();
        var userId = await InsertUserAsync(db, "sd53_desactivado");
        await using var factory = NoSessionCache(db);
        using var client = Fase52PerimetroTests.NewClient(factory);
        var session = await LoginAsync(client, "sd53_desactivado");

        await db.ExecuteAsync($"UPDATE inventario.app_users SET status = 'inactivo' WHERE user_id = {userId}");

        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAssetsWithBearerAsync(client, session)).StatusCode);
    }

    [DockerFact]
    public async Task TokenVigente_UsuarioBorradoLogicamente_Devuelve401()
    {
        await using var db = await CreateDatabaseAsync();
        var userId = await InsertUserAsync(db, "sd53_borrado");
        await using var factory = NoSessionCache(db);
        using var client = Fase52PerimetroTests.NewClient(factory);
        var session = await LoginAsync(client, "sd53_borrado");

        await db.ExecuteAsync($"UPDATE inventario.app_users SET is_deleted = true WHERE user_id = {userId}");

        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAssetsWithBearerAsync(client, session)).StatusCode);
    }

    // El refresh carga el token sin el filtro de AppUser (H4): un usuario borrado lógicamente no renueva,
    // su token queda revocado y no se emiten cookies nuevas.
    [DockerFact]
    public async Task Refresh_UsuarioBorradoLogicamente_Devuelve401_YRevocaElToken()
    {
        await using var db = await CreateDatabaseAsync();
        var userId = await InsertUserAsync(db, "sd53_refresh_borrado");
        await using var factory = new ApiFactory(db.ConnectionString);
        using var client = Fase52PerimetroTests.NewClient(factory);
        var session = await LoginAsync(client, "sd53_refresh_borrado");

        await db.ExecuteAsync($"UPDATE inventario.app_users SET is_deleted = true WHERE user_id = {userId}");
        var response = await PostRefreshAsync(client, session.RefreshToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        // Solo puede borrar cookies (tecnm_at=; ...), nunca emitir una con valor.
        Assert.DoesNotContain(SetCookies(response), c =>
            (c.StartsWith("tecnm_at=", StringComparison.Ordinal) || c.StartsWith("tecnm_rt=", StringComparison.Ordinal))
            && c.Split(';')[0].Split('=', 2)[1].Length > 0);
        Assert.Equal(0, await db.CountAsync("refresh_tokens", $"user_id = {userId} AND revoked_at IS NULL"));
    }

    [DockerFact]
    public async Task TokenVigente_RolCambiado_Devuelve401()
    {
        await using var db = await CreateDatabaseAsync();
        var userId = await InsertUserAsync(db, "sd53_rol");
        await using var factory = NoSessionCache(db);
        using var client = Fase52PerimetroTests.NewClient(factory);
        var session = await LoginAsync(client, "sd53_rol");

        // Sin la comprobación, el claim ADMIN viejo seguiría abriendo la petición.
        await db.ExecuteAsync($"""
            UPDATE inventario.app_users
            SET role_id = (SELECT role_id FROM inventario.roles WHERE code = 'USUARIO_GENERAL')
            WHERE user_id = {userId}
            """);

        // Esta vez por la cookie tecnm_at (S4 aplica igual que con Bearer).
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/assets");
        request.Headers.Add("Cookie", $"tecnm_at={session.AccessToken}");

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(request)).StatusCode);
    }

    [DockerFact]
    public async Task TokenVigente_UsuarioSinCambios_Devuelve200()
    {
        await using var db = await CreateDatabaseAsync();
        await InsertUserAsync(db, "sd53_igual");
        await using var factory = NoSessionCache(db);
        using var client = Fase52PerimetroTests.NewClient(factory);
        var session = await LoginAsync(client, "sd53_igual");

        Assert.Equal(HttpStatusCode.OK, (await GetAssetsWithBearerAsync(client, session)).StatusCode);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/assets");
        request.Headers.Add("Cookie", $"tecnm_at={session.AccessToken}");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(request)).StatusCode);
    }


    // ── Helpers ────────────────────────────────────────────────────────────

    private sealed record Session(string AccessToken, string RefreshToken);

    private static ApiFactory NoSessionCache(PostgresDatabase db)
        => new(db.ConnectionString, new Dictionary<string, string?>
        {
            ["Security:SessionValidation:CacheSeconds"] = "0"
        });

    private static async Task<long> InsertRoleAsync(PostgresDatabase db, string code)
        => await db.ScalarAsync<long>(
            $"INSERT INTO inventario.roles (code, name) VALUES ('{code}', 'Rol {code}') RETURNING role_id");

    private static async Task<long> InsertUserAsync(
        PostgresDatabase db, string username, long? roleId = null, string password = Password)
    {
        var hash = BCrypt.Net.BCrypt.HashPassword(password, 4);
        var role = roleId?.ToString() ?? "(SELECT role_id FROM inventario.roles WHERE code = 'ADMIN')";
        return await db.ScalarAsync<long>($"""
            INSERT INTO inventario.app_users
                (username, email, password_hash, first_name, last_name, role_id, status)
            VALUES ('{username}', '{username}@test.local', '{hash}', 'Usuario', 'Sesion', {role}, 'activo')
            RETURNING user_id
            """);
    }

    private static Task<HttpResponseMessage> PostLoginAsync(HttpClient client, string usernameOrEmail, string password)
        => client.PostAsJsonAsync("/api/auth/login", new { usernameOrEmail, password });

    private static async Task<Session> LoginAsync(HttpClient client, string username)
    {
        var response = await PostLoginAsync(client, username, Password);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return new Session(ReadCookie(response, "tecnm_at"), ReadCookie(response, "tecnm_rt"));
    }

    // Double-submit: basta con que cookie y cabecera CSRF coincidan.
    private static Task<HttpResponseMessage> PostRefreshAsync(HttpClient client, string refreshToken)
    {
        var csrf = Guid.NewGuid().ToString("N");
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/refresh");
        request.Headers.Add("Cookie", $"tecnm_rt={refreshToken}; tecnm_csrf={csrf}");
        request.Headers.Add("X-CSRF-Token", csrf);
        return client.SendAsync(request);
    }

    private static Task<HttpResponseMessage> GetAssetsWithBearerAsync(HttpClient client, Session session)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/assets");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        return client.SendAsync(request);
    }

    private static IEnumerable<string> SetCookies(HttpResponseMessage response)
        => response.Headers.TryGetValues("Set-Cookie", out var values) ? values : [];

    private static string ReadCookie(HttpResponseMessage response, string name)
    {
        var header = SetCookies(response).FirstOrDefault(c => c.StartsWith(name + "=", StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"La respuesta no trae la cookie {name}.");
        return header[(name.Length + 1)..].Split(';')[0];
    }

    private sealed class RecordingCookieWriter : IAuthCookieWriter
    {
        private readonly string _refreshToken;

        public RecordingCookieWriter(string refreshToken) => _refreshToken = refreshToken;

        public int Writes { get; private set; }

        public void Write(string accessToken, DateTime accessExpiresAt, string refreshToken, DateTime refreshExpiresAt)
            => Writes++;

        public void Clear() { }

        public string? ReadRefreshToken() => _refreshToken;
    }

    // No firma nada: el orden de las cookies no depende del contenido del JWT.
    private sealed class FakeTokenGenerator : IJwtTokenGenerator
    {
        public (string Token, DateTime ExpiresAt) GenerateToken(AppUser user)
            => ("token-de-prueba-sin-firma", DateTime.UtcNow.AddMinutes(15));
    }

    private sealed class NoCurrentUser : ICurrentUserService
    {
        public long? UserId => null;
        public string? Username => null;
        public string? RoleCode => null;
        public System.Net.IPAddress? IpAddress => null;
    }

    // Fallos de BD simulados SOLO en tests (se registran desde ApiFactory).
    private sealed class FailingCommitInterceptor : DbTransactionInterceptor
    {
        public volatile bool Armed;

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
            CancellationToken cancellationToken = default)
            => Armed
                ? throw new InvalidOperationException("Fallo de commit simulado (test 5.3).")
                : ValueTask.FromResult(result);
    }

    private sealed class FailingSaveChangesInterceptor : SaveChangesInterceptor
    {
        public volatile bool Armed;

        /// <summary>Si se define, solo falla el SaveChanges que cumple la condición (p. ej. el último de un flujo).</summary>
        public Func<DbContext, bool>? When { get; init; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
            => Armed && (When is null || When(eventData.Context!))
                ? throw new InvalidOperationException("Fallo de SaveChanges simulado (test 5.3).")
                : ValueTask.FromResult(result);
    }
}
