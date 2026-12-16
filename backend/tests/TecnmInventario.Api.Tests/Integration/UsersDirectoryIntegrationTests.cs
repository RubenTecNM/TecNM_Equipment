using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using TecnmInventario.Api.Modules.Auth;

namespace TecnmInventario.Api.Tests.Integration;

// Alta previa desde el directorio de LoginControl sobre la API real y PostgreSQL (LoginControl falso, datos ficticios).
[Trait("Category", "Integration")]
public sealed class UsersDirectoryIntegrationTests : PostgresTestBase
{
    private const string Domain = "tecnm.test";
    private const string Spa = "https://inv.test";
    private static readonly string Code = new('c', 64);
    private static readonly string Ticket = new('d', 64);
    private static readonly Guid LauraId = Guid.Parse("a1111111-1111-4111-8111-111111111111");
    private static readonly Guid AdminId = Guid.Parse("b2222222-2222-4222-8222-222222222222");
    private static readonly Guid GeneralId = Guid.Parse("c3333333-3333-4333-8333-333333333333");

    public UsersDirectoryIntegrationTests(PostgresContainerFixture fixture) : base(fixture) { }

    private sealed class FakeCentral : HttpMessageHandler
    {
        public (Guid Id, string Email) LoginAs { get; set; }
        public List<string> UserRequests { get; } = [];

        private static string Laura => JsonSerializer.Serialize(new
        {
            id = LauraId, firstNames = "Laura", paternalLastName = "Ramírez", maternalLastName = "Soto",
            googleEmail = $"laura@{Domain}", microsoftEmail = (string?)null,
            student = new { enrollmentNumber = "22050341", careerName = "ISC", semester = 6 },
        });

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/validate-session", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            if (path.EndsWith("/exchange", StringComparison.Ordinal))
                return Task.FromResult(Json(JsonSerializer.Serialize(new
                {
                    user = new { id = LoginAs.Id, firstNames = "Persona", paternalLastName = "Prueba", maternalLastName = (string?)null, googleEmail = LoginAs.Email, microsoftEmail = (string?)null },
                    session = new { id = Guid.NewGuid(), expiresAt = DateTimeOffset.UtcNow.AddHours(1) },
                })));

            UserRequests.Add(request.RequestUri.PathAndQuery);
            if (!request.Headers.Contains("X-Module-Id") || request.Headers.Authorization is null)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            if (path == "/api/modules/users/by-email")
                return Task.FromResult(request.RequestUri.Query.Contains($"laura@{Domain}")
                    ? Json(Laura) : new HttpResponseMessage(HttpStatusCode.NotFound));
            if (path == $"/api/modules/users/{LauraId}") return Task.FromResult(Json(Laura));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private sealed class Env(PostgresDatabase db, ApiFactory factory, HttpClient client, FakeCentral central) : IAsyncDisposable
    {
        public PostgresDatabase Db { get; } = db;
        public HttpClient Client { get; } = client;
        public FakeCentral Central { get; } = central;

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await factory.DisposeAsync();
            await Db.DisposeAsync();
        }

        // Login por LoginControl (pasos 1 y 2); devuelve la cookie de acceso.
        public async Task<string?> LoginAsync(Guid id, string email)
        {
            Central.LoginAs = (id, email);
            var step1 = await Client.GetAsync($"/auth/remote-login?ticket={Ticket}");
            var state = QueryHelpers.ParseQuery(new Uri(step1.Headers.Location!.ToString()).Query)["state"].ToString();
            var stateCookie = step1.Headers.GetValues("Set-Cookie").First(c => c.StartsWith(AuthService.StateCookie + "=", StringComparison.Ordinal)).Split(';')[0];
            using var request = new HttpRequestMessage(HttpMethod.Get, $"/auth/remote-login?code={Code}&state={Uri.EscapeDataString(state)}");
            request.Headers.Add("Cookie", stateCookie);
            var step2 = await Client.SendAsync(request);
            return step2.Headers.TryGetValues("Set-Cookie", out var values)
                ? values.FirstOrDefault(v => v.StartsWith("tecnm_at=", StringComparison.Ordinal))?.Split(';')[0] : null;
        }

        // Double-submit CSRF: cookie y cabecera iguales.
        public Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, string accessCookie)
        {
            var csrf = Guid.NewGuid().ToString("N");
            var request = new HttpRequestMessage(method, url);
            request.Headers.Add("Cookie", $"{accessCookie}; tecnm_csrf={csrf}");
            request.Headers.Add("X-CSRF-Token", csrf);
            return Client.SendAsync(request);
        }

        public Task<long> Count(string sql) => Db.ScalarAsync<long>(sql);
    }

    private async Task<Env> CreateEnvAsync(Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor? interceptor = null)
    {
        var db = await CreateDatabaseAsync();
        var central = new FakeCentral();
        var settings = new Dictionary<string, string?>
        {
            ["Auth:SpaBaseUrl"] = Spa,
            ["Auth:AllowedEmailDomains:0"] = Domain,
            ["Auth:AdminEmails:0"] = $"admin@{Domain}",
            ["Auth:LoginControl:BaseUrl"] = "https://login.test",
            ["Auth:LoginControl:ModuleId"] = Guid.NewGuid().ToString(),
            ["Auth:LoginControl:ApiKey"] = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
        };
        var factory = new ApiFactory(db.ConnectionString, settings, configureTestServices: services =>
        {
            services.AddHttpClient("CentralLogin").ConfigurePrimaryHttpMessageHandler(() => central);
            if (interceptor is not null)
                services.ConfigureDbContext<TecnmInventario.Api.Data.TecnmInventarioDbContext>(o => o.AddInterceptors(interceptor));
        });
        return new Env(db, factory, Fase52PerimetroTests.NewClient(factory), central);
    }

    private static async Task<JsonElement> BodyAsync(HttpResponseMessage r)
    {
        using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
        return doc.RootElement.Clone();
    }

    [DockerFact]
    public async Task AltaPrevia_BuscaImportaEsIdempotenteYElLoginEntraALaMismaCuenta()
    {
        await using var env = await CreateEnvAsync();
        var admin = await env.LoginAsync(AdminId, $"admin@{Domain}");
        Assert.NotNull(admin);
        var search = $"/api/users/directory?q=laura@{Domain}";
        var otherAdminId = await env.Db.ScalarAsync<long>("""
            INSERT INTO inventario.app_users (username, email, first_name, last_name, role_id, status, auth_source)
            SELECT 'otro_admin', 'otro_admin@test.local', 'Otro', 'Ficticio', role_id, 'activo', 'sso'
            FROM inventario.roles WHERE code = 'ADMIN'
            RETURNING user_id
            """);

        // 1. Búsqueda: aún sin cuenta local.
        var found = await env.SendAsync(HttpMethod.Get, search, admin!);
        Assert.Equal(HttpStatusCode.OK, found.StatusCode);
        var first = (await BodyAsync(found)).EnumerateArray().Single();
        Assert.Equal(LauraId, first.GetProperty("centralUserId").GetGuid());
        Assert.Equal("Laura Ramírez Soto", first.GetProperty("fullName").GetString());
        Assert.Equal(JsonValueKind.Null, first.GetProperty("localUserId").ValueKind);
        var usersBefore = await env.Count("SELECT count(*) FROM inventario.app_users");
        var auditBefore = await env.Count("SELECT count(*) FROM inventario.audit_log");

        // 2. Importar: crea cuenta sso sin contraseña y su vínculo, con 2 filas de auditoría INSERT.
        var import = await env.SendAsync(HttpMethod.Post, $"/api/users/directory/{LauraId}/import", admin!);
        Assert.Equal(HttpStatusCode.OK, import.StatusCode);
        var body = await BodyAsync(import);
        Assert.True(body.GetProperty("created").GetBoolean());
        var userId = body.GetProperty("userId").GetInt64();
        Assert.Equal(("sso", true, "USUARIO_GENERAL"), (
            await env.Db.ScalarAsync<string>($"SELECT auth_source FROM inventario.app_users WHERE user_id = {userId}"),
            await env.Db.ScalarAsync<bool>($"SELECT password_hash IS NULL FROM inventario.app_users WHERE user_id = {userId}"),
            await env.Db.ScalarAsync<string>($"SELECT r.code FROM inventario.app_users u JOIN inventario.roles r ON r.role_id = u.role_id WHERE u.user_id = {userId}")));
        Assert.Equal(userId, await env.Db.ScalarAsync<long>(
            $"SELECT user_id FROM inventario.user_external_logins WHERE provider = '{AuthService.Provider}' AND subject = '{LauraId}'"));
        Assert.Equal(2, await env.Count("SELECT count(*) FROM inventario.audit_log") - auditBefore);
        Assert.Equal(1, await env.Count($"SELECT count(*) FROM inventario.audit_log WHERE table_name = 'app_users' AND action = 'INSERT' AND record_id = {userId}"));
        Assert.Equal(1, await env.Count("SELECT count(*) FROM inventario.audit_log WHERE table_name = 'user_external_logins' AND action = 'INSERT' "
            + $"AND new_data->>'Subject' = '{LauraId}'"));
        Assert.Equal(0, await env.Count("SELECT count(*) FROM inventario.audit_log WHERE new_data::text ILIKE '%password%' OR new_data::text ILIKE '%token%'"));

        // Aviso a los demás ADMIN, nunca a quien importó.
        Assert.Equal(otherAdminId, await env.Db.ScalarAsync<long>(
            "SELECT user_id FROM inventario.notifications WHERE type = 'user.imported'"));
        Assert.Equal(1, await env.Count("SELECT count(*) FROM inventario.notifications"));

        // 3. Repetir: idempotente, sin filas nuevas.
        var again = await env.SendAsync(HttpMethod.Post, $"/api/users/directory/{LauraId}/import", admin!);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        var repeat = await BodyAsync(again);
        Assert.False(repeat.GetProperty("created").GetBoolean());
        Assert.Equal(userId, repeat.GetProperty("userId").GetInt64());
        Assert.Equal(usersBefore + 1, await env.Count("SELECT count(*) FROM inventario.app_users"));
        Assert.Equal(auditBefore + 2, await env.Count("SELECT count(*) FROM inventario.audit_log"));

        // 4. La búsqueda ya muestra la cuenta local.
        var after = (await BodyAsync(await env.SendAsync(HttpMethod.Get, search, admin!))).EnumerateArray().Single();
        Assert.Equal(userId, after.GetProperty("localUserId").GetInt64());

        // 5. Su primer login entra a la misma cuenta, sin crear otra.
        Assert.NotNull(await env.LoginAsync(LauraId, $"laura@{Domain}"));
        Assert.Equal(1, await env.Count($"SELECT count(*) FROM inventario.app_users WHERE email = 'laura@{Domain}'"));
        Assert.Equal(1, await env.Count($"SELECT count(*) FROM inventario.user_external_logins WHERE subject = '{LauraId}'"));
        Assert.Equal(userId, await env.Db.ScalarAsync<long>($"SELECT user_id FROM inventario.user_external_logins WHERE subject = '{LauraId}'"));
    }

    [DockerFact]
    public async Task UsuarioGeneral_NoPuedeBuscarNiImportar_403()
    {
        await using var env = await CreateEnvAsync();
        var general = await env.LoginAsync(GeneralId, $"general@{Domain}");
        Assert.NotNull(general);

        Assert.Equal(HttpStatusCode.Forbidden,
            (await env.SendAsync(HttpMethod.Get, $"/api/users/directory?q=laura@{Domain}", general!)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await env.SendAsync(HttpMethod.Post, $"/api/users/directory/{LauraId}/import", general!)).StatusCode);
        Assert.Empty(env.Central.UserRequests);
    }

    // Carrera del alta: otra transacción inserta la misma identidad en OTRAS mayúsculas justo antes del INSERT.
    // Los índices únicos sobre lower(...) la detectan (23505) y la API responde 409 con un texto propio, sin filtrar
    // nada de PostgreSQL.
    [DockerTheory]
    [InlineData("username", "Ya existe un usuario con ese nombre.")]
    [InlineData("email", "Ya existe un usuario con ese correo.")]
    public async Task AltaPrevia_Violacion23505DeIndiceLower_SeTraduceA409(string column, string expectedDetail)
    {
        var race = new RivalInsertInterceptor();
        await using var env = await CreateEnvAsync(race);
        race.ConnectionString = env.Db.ConnectionString;
        var admin = await env.LoginAsync(AdminId, $"admin@{Domain}");
        Assert.NotNull(admin);

        race.Rival = column == "username" ? ("LAURA", "rival1@test.local") : ("rival_2", $"LAURA@{Domain.ToUpperInvariant()}");
        var response = await env.SendAsync(HttpMethod.Post, $"/api/users/directory/{LauraId}/import", admin!);
        var body = await response.Content.ReadAsStringAsync();

        Assert.True(race.Fired, "El interceptor no llegó a insertar la fila rival.");
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(expectedDetail, JsonDocument.Parse(body).RootElement.GetProperty("detail").GetString());
        foreach (var leak in new[] { "ux_app_users", "duplicate key", "23505", "violates", "Npgsql", "inventario." })
            Assert.DoesNotContain(leak, body, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, await env.Count($"SELECT count(*) FROM inventario.user_external_logins WHERE subject = '{LauraId}'"));
    }

    private sealed class RivalInsertInterceptor : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public string ConnectionString { get; set; } = "";
        public (string Username, string Email)? Rival { get; set; }
        public bool Fired { get; private set; }

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var adding = eventData.Context!.ChangeTracker.Entries<TecnmInventario.Api.Core.Entities.AppUser>()
                .Any(e => e.State == Microsoft.EntityFrameworkCore.EntityState.Added);
            if (adding && Rival is { } r)
            {
                Rival = null;
                await using var connection = new Npgsql.NpgsqlConnection(ConnectionString);
                await connection.OpenAsync(cancellationToken);
                await using var command = new Npgsql.NpgsqlCommand("""
                    INSERT INTO inventario.app_users (username, email, first_name, last_name, role_id, status, auth_source)
                    SELECT @u, @e, 'Rival', 'Carrera', role_id, 'activo', 'sso'
                    FROM inventario.roles WHERE code = 'USUARIO_GENERAL'
                    """, connection);
                command.Parameters.AddWithValue("u", r.Username);
                command.Parameters.AddWithValue("e", r.Email);
                await command.ExecuteNonQueryAsync(cancellationToken);
                Fired = true;
            }

            return result;
        }
    }
}
