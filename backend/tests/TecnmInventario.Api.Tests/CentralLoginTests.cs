using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TecnmInventario.Api.Common.Behaviors;
using TecnmInventario.Api.Common.Security;
using TecnmInventario.Api.Core.Entities;
using TecnmInventario.Api.Data;
using TecnmInventario.Api.Modules.Auth;

namespace TecnmInventario.Api.Tests;

// Receptor de LoginControl: state en cookie, canje desde el backend, vínculo por UUID o por correo único, alta siempre activa y rol por AdminEmails.
public class CentralLoginTests
{
    private static readonly Guid CentralId = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly string Code = new('a', 64);
    private static readonly Guid SessionId = Guid.Parse("33333333-3333-4333-8333-333333333333");
    private const string State = "estado-de-prueba-con-mas-de-32-caracteres_ok";

    private sealed class Sessions : IAuthSessionIssuer
    {
        public List<long> Issued { get; } = [];
        public List<long> CookiesWritten { get; } = [];
        public List<CentralSession?> Centrals { get; } = [];

        public Task<IssuedSession> IssueAsync(AppUser user, Guid? familyId, CancellationToken cancellationToken)
        {
            Issued.Add(user.UserId);
            return Task.FromResult(new IssuedSession(new RefreshToken { UserId = user.UserId }, null!, null!));
        }

        public Task<IssuedSession> IssueAsync(AppUser user, Guid? familyId, CentralSession? central, CancellationToken cancellationToken)
        {
            Centrals.Add(central);
            return IssueAsync(user, familyId, cancellationToken);
        }

        public void WriteCookies(IssuedSession session) => CookiesWritten.Add(session.RefreshToken.UserId);

        public Task<AuthUserResponse> BuildProfileAsync(AppUser user, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    // LoginControl falso: cuenta los canjes y responde lo que la prueba indique.
    private sealed class FakeCentral(HttpStatusCode status, string body) : HttpMessageHandler, IHttpClientFactory
    {
        public int Exchanges { get; private set; }
        public string? Authorization { get; private set; }
        public string? Accept { get; private set; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Exchanges++;
            Authorization = request.Headers.Authorization?.ToString();
            Accept = request.Headers.Accept.ToString();
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private sealed class Harness
    {
        public TecnmInventarioDbContext Context { get; } = TestDb.Create();
        public Sessions Sessions { get; } = new();
        public RecordingAuditLogService Audit { get; } = new();
        public DefaultHttpContext Http { get; } = new();
        public FakeCentral Central { get; }
        public TransactionHooks Hooks { get; } = new(NullLogger<TransactionHooks>.Instance);

        public Harness(string? googleEmail, string? microsoftEmail = null, HttpStatusCode status = HttpStatusCode.OK, bool noSession = false)
        {
            Central = new FakeCentral(status, status == HttpStatusCode.OK
                ? "{\"user\":{\"id\":\"" + CentralId + "\",\"firstNames\":\"Juan\",\"paternalLastName\":\"Pérez\",\"maternalLastName\":null,\"googleEmail\":"
                    + Json(googleEmail) + ",\"microsoftEmail\":" + Json(microsoftEmail) + "}"
                    + (noSession ? "" : ",\"session\":{\"id\":\"" + SessionId + "\",\"expiresAt\":\"2030-01-01T00:00:00+00:00\"}") + "}"
                : """{"message":"No fue posible autorizar el acceso."}""");
            var now = DateTime.UtcNow;
            Context.AddRange(
                new Role { RoleId = 1, Code = "ADMIN", Name = "Admin", CreatedAt = now, UpdatedAt = now, Version = 1 },
                new Role { RoleId = 3, Code = "TECNICO", Name = "Técnico", CreatedAt = now, UpdatedAt = now, Version = 1 },
                new Role { RoleId = 4, Code = "USUARIO_GENERAL", Name = "Usuario", CreatedAt = now, UpdatedAt = now, Version = 1 },
                User(1, "juan", "juan.perez@tecnm.mx"), User(2, "ana", "ana@tecnm.mx"), User(3, "ana2", "ANA@tecnm.mx"));
            Context.SaveChanges();

            AppUser User(long id, string username, string email) => new()
            {
                UserId = id, Username = username, Email = email, PasswordHash = "x", FirstName = username, LastName = "Prueba",
                RoleId = 4, Status = "activo", CreatedAt = now, UpdatedAt = now, Version = 1
            };
        }

        public Task<CentralLoginResponse> Run(string? ticket, string? code, string? state, string? cookie = State,
            string[]? allowedDomains = null, string[]? admins = null)
        {
            if (cookie is not null) Http.Request.Headers.Cookie = $"{AuthService.StateCookie}={cookie}";
            var options = Options.Create(new AuthOptions
            {
                SpaBaseUrl = "https://inv.test",
                AllowedEmailDomains = allowedDomains ?? [],
                AdminEmails = admins ?? [],
                LoginControl = new() { BaseUrl = "https://login.test", ModuleId = Guid.NewGuid().ToString(), ApiKey = new string('k', 64) },
            });
            return new AuthService(Context, new HttpContextAccessor { HttpContext = Http }, Central, Sessions, Audit, options,
                    NullLogger<AuthService>.Instance, Hooks, null!, null!, null!, TestRunners.NoValidators, TestRunners.Inline, null!)
                .CentralLoginAsync(new CentralLoginCommand(ticket, code, state), default);
        }

        private static string Json(string? value) => value is null ? "null" : $"\"{value}\"";
    }

    private const string Domain = "monclova.tecnm.mx";
    private string RoleOf(Harness h, string email) => h.Context.AppUsers.Where(u => u.Email == email).Select(u => u.Role.Code).Single();

    [Fact]
    public async Task Paso1_guarda_state_en_cookie_de_remote_login_y_manda_a_autorizar()
    {
        var h = new Harness("juan.perez@tecnm.mx");
        var result = await h.Run(new string('b', 64), null, null, cookie: null);

        Assert.StartsWith("https://login.test/api/modules/authorize?ticket=", result.RedirectUrl);
        var setCookie = h.Http.Response.Headers.SetCookie.ToString();
        Assert.Contains(AuthService.StateCookie, setCookie);
        Assert.Contains("path=/auth/remote-login", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("no-referrer", h.Http.Response.Headers["Referrer-Policy"]);
        Assert.Equal(0, h.Central.Exchanges);
    }

    [Fact]
    public async Task State_distinto_no_canjea()
    {
        var h = new Harness("juan.perez@tecnm.mx");
        var result = await h.Run(null, Code, State, cookie: "otro-estado-que-no-coincide-con-el-recibido");

        Assert.EndsWith($"/login?error={AuthService.ErrorFailed}", result.RedirectUrl);
        Assert.Equal(0, h.Central.Exchanges);
        Assert.Empty(h.Sessions.Issued);
    }

    [Fact]
    public async Task Correo_unico_crea_vinculo_auditado_guarda_sesion_central_y_la_siguiente_vez_entra_por_UUID()
    {
        var h = new Harness("Juan.Perez@tecnm.mx");
        var result = await h.Run(null, Code, State, allowedDomains: ["tecnm.mx"]);

        Assert.Equal("https://inv.test/", result.RedirectUrl);
        Assert.Equal([1L], h.Sessions.Issued);
        Assert.Equal(new CentralSession(CentralId, SessionId, DateTimeOffset.Parse("2030-01-01T00:00:00+00:00")), h.Sessions.Centrals.Single());
        // Las cookies se escriben solo al confirmar la transacción, no antes.
        Assert.Empty(h.Sessions.CookiesWritten);
        await h.Hooks.RunCommitAsync();
        Assert.Equal([1L], h.Sessions.CookiesWritten);
        Assert.StartsWith("Bearer ", h.Central.Authorization);
        var link = Assert.Single(h.Context.UserExternalLogins);
        Assert.Equal((AuthService.Provider, CentralId.ToString(), 1L), (link.Provider, link.Subject, link.UserId));
        Assert.Equal(("user_external_logins", "INSERT"), (h.Audit.Entries.Single().TableName, h.Audit.Entries.Single().Action));

        // Ya ligado: entra aunque LoginControl ya no traiga un correo que coincida, y no se vuelve a auditar.
        var again = new Harness("otro@correo.mx");
        again.Context.UserExternalLogins.Add(new UserExternalLogin
            { UserId = 2, Provider = AuthService.Provider, Subject = CentralId.ToString(), Email = "ana@tecnm.mx", LinkedAt = DateTime.UtcNow });
        again.Context.SaveChanges();
        await again.Run(null, Code, State, allowedDomains: ["tecnm.mx"]);
        Assert.Equal([2L], again.Sessions.Issued);
        Assert.Empty(again.Audit.Entries);
    }

    [Fact]
    public async Task Sin_sesion_central_en_el_canje_no_inicia_sesion()
    {
        // Mismo escenario pero la respuesta no trae "session": no hay cómo validar la vigencia central.
        var result = await new Harness("juan.perez@tecnm.mx", noSession: true).Run(null, Code, State, allowedDomains: ["tecnm.mx"]);

        Assert.EndsWith($"/login?error={AuthService.ErrorFailed}", result.RedirectUrl);
    }

    [Fact]
    public async Task Correo_en_AdminEmails_crea_la_cuenta_como_ADMIN()
    {
        var h = new Harness("Javier.MC@monclova.tecnm.mx");
        var result = await h.Run(null, Code, State, allowedDomains: [Domain], admins: [" JAVIER.mc@monclova.tecnm.mx "]);

        Assert.Equal("https://inv.test/", result.RedirectUrl);
        Assert.Equal("ADMIN", RoleOf(h, "javier.mc@monclova.tecnm.mx"));
        Assert.Equal("sso", h.Context.AppUsers.Single(u => u.Email == "javier.mc@monclova.tecnm.mx").AuthSource);
    }

    [Fact]
    public async Task Correo_normal_nuevo_se_crea_como_USUARIO_GENERAL_sin_pantalla_de_bienvenida()
    {
        var h = new Harness("i22050341@monclova.tecnm.mx");
        var result = await h.Run(null, Code, State, allowedDomains: [Domain], admins: ["otro@monclova.tecnm.mx"]);

        Assert.Equal("https://inv.test/", result.RedirectUrl);
        var nuevo = Assert.Single(h.Context.AppUsers.Where(u => u.Email == "i22050341@monclova.tecnm.mx"));
        Assert.Equal(("sso", null, 4L, "i22050341"), (nuevo.AuthSource, nuevo.PasswordHash, nuevo.RoleId, nuevo.Username));
        Assert.Equal([nuevo.UserId], h.Sessions.Issued);
        // Dos auditorías INSERT: la cuenta y el vínculo.
        Assert.Equal(2, h.Audit.Entries.Count);
        Assert.All(h.Audit.Entries, e => Assert.Equal("INSERT", e.Action));
    }

    [Fact]
    public async Task Usuario_que_deja_de_estar_en_AdminEmails_baja_a_USUARIO_GENERAL_en_el_siguiente_login()
    {
        var h = new Harness("juan.perez@tecnm.mx");
        h.Context.UserExternalLogins.Add(new UserExternalLogin
            { UserId = 1, Provider = AuthService.Provider, Subject = CentralId.ToString(), Email = "juan.perez@tecnm.mx", LinkedAt = DateTime.UtcNow });
        h.Context.SaveChanges();

        await h.Run(null, Code, State, allowedDomains: ["tecnm.mx"], admins: ["juan.perez@tecnm.mx"]);
        Assert.Equal("ADMIN", RoleOf(h, "juan.perez@tecnm.mx"));
        var subida = Assert.Single(h.Audit.Entries);
        Assert.Equal(("app_users", "UPDATE"), (subida.TableName, subida.Action));

        await h.Run(null, Code, State, allowedDomains: ["tecnm.mx"], admins: ["otro@tecnm.mx"]);
        Assert.Equal("USUARIO_GENERAL", RoleOf(h, "juan.perez@tecnm.mx"));
        Assert.Equal(2, h.Audit.Entries.Count);   // la bajada también se audita

        await h.Run(null, Code, State, allowedDomains: ["tecnm.mx"], admins: ["otro@tecnm.mx"]);
        Assert.Equal(2, h.Audit.Entries.Count);   // sin cambio de rol no hay auditoría
    }

    // D2: el rol TECNICO lo asigna un ADMIN desde la app; el login solo decide ADMIN (por AdminEmails).
    private void Link(Harness h, long userId, string email, long? roleId = null)
    {
        if (roleId is { } r) h.Context.AppUsers.Single(u => u.UserId == userId).RoleId = r;
        h.Context.UserExternalLogins.Add(new UserExternalLogin
            { UserId = userId, Provider = AuthService.Provider, Subject = CentralId.ToString(), Email = email, LinkedAt = DateTime.UtcNow });
        h.Context.SaveChanges();
    }

    [Fact]
    public async Task Tecnico_fuera_de_AdminEmails_conserva_su_rol_en_cada_login()
    {
        var h = new Harness("juan.perez@tecnm.mx");
        Link(h, 1, "juan.perez@tecnm.mx", roleId: 3);

        await h.Run(null, Code, State, allowedDomains: ["tecnm.mx"], admins: ["otro@tecnm.mx"]);
        await h.Run(null, Code, State, allowedDomains: ["tecnm.mx"]);

        Assert.Equal("TECNICO", RoleOf(h, "juan.perez@tecnm.mx"));
        Assert.Empty(h.Audit.Entries);
        Assert.Equal(2, h.Sessions.Issued.Count);
    }

    [Fact]
    public async Task Tecnico_en_AdminEmails_sube_a_ADMIN_y_al_salir_baja_a_USUARIO_GENERAL()
    {
        var h = new Harness("juan.perez@tecnm.mx");
        Link(h, 1, "juan.perez@tecnm.mx", roleId: 3);

        await h.Run(null, Code, State, allowedDomains: ["tecnm.mx"], admins: ["juan.perez@tecnm.mx"]);
        Assert.Equal("ADMIN", RoleOf(h, "juan.perez@tecnm.mx"));

        await h.Run(null, Code, State, allowedDomains: ["tecnm.mx"], admins: []);
        Assert.Equal("USUARIO_GENERAL", RoleOf(h, "juan.perez@tecnm.mx"));
        Assert.Equal(2, h.Audit.Entries.Count(e => e is { TableName: "app_users", Action: "UPDATE" }));
    }

    [Fact]
    public async Task Usuario_general_fuera_de_AdminEmails_sigue_igual_sin_auditoria()
    {
        var h = new Harness("juan.perez@tecnm.mx");
        Link(h, 1, "juan.perez@tecnm.mx");

        await h.Run(null, Code, State, allowedDomains: ["tecnm.mx"], admins: ["otro@tecnm.mx"]);

        Assert.Equal("USUARIO_GENERAL", RoleOf(h, "juan.perez@tecnm.mx"));
        Assert.Empty(h.Audit.Entries);
    }

    [Fact]
    public async Task Correo_secundario_fuera_de_dominio_en_AdminEmails_no_da_ADMIN()
    {
        // M1: el correo de Microsoft es de un dominio no permitido; aunque esté en AdminEmails no cuenta.
        var h = new Harness("juan.perez@tecnm.mx", microsoftEmail: "juan@ajeno.test");
        Link(h, 1, "juan.perez@tecnm.mx");

        var result = await h.Run(null, Code, State, allowedDomains: ["tecnm.mx"], admins: ["juan@ajeno.test"]);

        Assert.Equal("https://inv.test/", result.RedirectUrl);
        Assert.Equal("USUARIO_GENERAL", RoleOf(h, "juan.perez@tecnm.mx"));
        Assert.Empty(h.Audit.Entries);
    }

    [Fact]
    public async Task Dominio_no_institucional_no_crea_y_rechaza()
    {
        var h = new Harness("ajeno@gmail.com");
        var result = await h.Run(null, Code, State, allowedDomains: [Domain], admins: ["ajeno@gmail.com"]);

        Assert.EndsWith($"/login?error={AuthService.ErrorNoAccess}", result.RedirectUrl);
        Assert.Equal(3, h.Context.AppUsers.Count());
        Assert.Empty(h.Context.UserExternalLogins);
        Assert.Empty(h.Sessions.Issued);
    }

    [Fact]
    public async Task Sin_dominios_configurados_nadie_entra()
    {
        var h = new Harness("nuevo@monclova.tecnm.mx");
        var result = await h.Run(null, Code, State);

        Assert.EndsWith($"/login?error={AuthService.ErrorNoAccess}", result.RedirectUrl);
        Assert.Equal(3, h.Context.AppUsers.Count());
    }

    [Fact]
    public async Task Dos_usuarios_con_el_mismo_correo_rechaza()
    {
        var h = new Harness("ana@tecnm.mx");
        var result = await h.Run(null, Code, State, allowedDomains: ["tecnm.mx"]);

        Assert.EndsWith($"/login?error={AuthService.ErrorNoAccess}", result.RedirectUrl);
        Assert.Empty(h.Sessions.Issued);
    }

    [Fact]
    public async Task Cuenta_inactiva_no_entra_ni_se_revive()
    {
        var h = new Harness("juan.perez@tecnm.mx");
        h.Context.AppUsers.Single(u => u.UserId == 1).Status = "inactivo";
        h.Context.SaveChanges();
        var result = await h.Run(null, Code, State, allowedDomains: ["tecnm.mx"]);

        Assert.EndsWith($"/login?error={AuthService.ErrorNoAccess}", result.RedirectUrl);
        Assert.Equal(3, h.Context.AppUsers.Count());
        Assert.Empty(h.Sessions.Issued);
    }

    [Fact]
    public async Task LoginControl_caido_se_distingue_de_un_canje_rechazado()
    {
        var h = new Harness("juan.perez@tecnm.mx", status: HttpStatusCode.BadGateway);
        var result = await h.Run(null, Code, State);

        Assert.EndsWith($"/login?error={AuthService.ErrorUnavailable}", result.RedirectUrl);
        Assert.Empty(h.Sessions.Issued);
    }

    [Fact]
    public async Task Canje_rechazado_por_LoginControl_da_error_generico()
    {
        var h = new Harness("juan.perez@tecnm.mx", status: HttpStatusCode.BadRequest);
        var result = await h.Run(null, Code, State);

        Assert.EndsWith($"/login?error={AuthService.ErrorFailed}", result.RedirectUrl);
        Assert.Equal(1, h.Central.Exchanges);
        Assert.Empty(h.Sessions.Issued);
        Assert.DoesNotContain("autorizar", result.RedirectUrl);
    }

    [Fact]
    public async Task Canje_403_dice_central_sin_acceso_y_pide_json()
    {
        var h = new Harness("juan.perez@tecnm.mx", status: HttpStatusCode.Forbidden);
        var result = await h.Run(null, Code, State);

        Assert.EndsWith($"/login?error={AuthService.ErrorNoAccess}", result.RedirectUrl);
        Assert.Equal("application/json", h.Central.Accept);
        Assert.Empty(h.Sessions.Issued);
    }
}

// Sesión central (contrato sección 6): validate-session en cada petición protegida, con caché corta.
public class CentralSessionValidationTests
{
    private static readonly CentralSession Central = new(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow.AddHours(1));

    private sealed class FakeCentral(Func<HttpStatusCode> status) : HttpMessageHandler, IHttpClientFactory
    {
        public int Calls { get; private set; }
        public string? Body { get; private set; }
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Assert.EndsWith("/api/modules/validate-session", request.RequestUri!.AbsolutePath);
            Assert.StartsWith("Bearer ", request.Headers.Authorization?.ToString());
            return new HttpResponseMessage(status());
        }
    }

    private static async Task<(AuthenticationFailure, FakeCentral, TecnmInventarioDbContext)> RunAsync(
        Func<HttpStatusCode> status, int requests = 1, CentralSession? central = null)
    {
        var c = central ?? Central;
        var db = TestDb.Create();
        var now = DateTime.UtcNow;
        db.Roles.Add(new Role { RoleId = 4, Code = "USUARIO_GENERAL", Name = "Usuario", CreatedAt = now, UpdatedAt = now, Version = 1 });
        db.AppUsers.Add(new AppUser { UserId = 1, Username = "u", Email = "u@tecnm.mx", FirstName = "U", LastName = "P", RoleId = 4, Status = "activo", CreatedAt = now, UpdatedAt = now, Version = 1 });
        db.RefreshTokens.Add(new RefreshToken { UserId = 1, TokenHash = "h", FamilyId = Guid.NewGuid(), ExpiresAt = now.AddDays(1), CreatedAt = now, CentralSessionId = c.SessionId });
        db.SaveChanges();

        var fake = new FakeCentral(status);
        var services = new ServiceCollection()
            .AddMemoryCache().AddLogging().AddSingleton(db).AddSingleton<IHttpClientFactory>(fake)
            .AddSingleton(Options.Create(new SessionValidationOptions()))
            .AddSingleton(Options.Create(new AuthOptions { LoginControl = new() { BaseUrl = "https://login.test", ModuleId = Guid.NewGuid().ToString(), ApiKey = "k" } }))
            .AddScoped<CentralSessionValidator>().BuildServiceProvider();

        AuthenticationFailure? last = null;
        for (var i = 0; i < requests; i++)
        {
            var http = new DefaultHttpContext { RequestServices = services.CreateScope().ServiceProvider };
            var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new(JwtRegisteredClaimNames.Sub, "1"), new(ClaimTypes.Role, "USUARIO_GENERAL"),
                new(CentralSession.UserClaim, c.UserId.ToString()), new(CentralSession.SessionClaim, c.SessionId.ToString()),
                new(CentralSession.ExpiresClaim, c.ExpiresAt.ToString("O")),
            ], "test"));
            var ctx = new TokenValidatedContext(http, new AuthenticationScheme("Bearer", null, typeof(JwtBearerHandler)), new JwtBearerOptions())
                { Principal = principal };
            await SessionPrincipalValidator.ValidateAsync(ctx);
            last = new AuthenticationFailure(ctx.Result?.Failure is not null);
        }
        return (last!, fake, db);
    }

    private sealed record AuthenticationFailure(bool Failed);

    [Fact]
    public async Task ValidateSession_401_la_peticion_falla_y_se_revoca_la_sesion_local()
    {
        var (result, fake, db) = await RunAsync(() => HttpStatusCode.Unauthorized);

        Assert.True(result.Failed);
        Assert.Contains($"\"sessionId\":\"{Central.SessionId}\"", fake.Body);
        Assert.NotNull(db.RefreshTokens.Single().RevokedAt);
    }

    // Decisión D1: solo un rechazo explícito de LoginControl (401/403/404) cierra la sesión local.
    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task ValidateSession_rechazo_explicito_falla_y_revoca(HttpStatusCode status)
    {
        var (result, _, db) = await RunAsync(() => status);

        Assert.True(result.Failed);
        Assert.NotNull(db.RefreshTokens.Single().RevokedAt);
    }

    public static TheoryData<string> Caidas => ["red", "timeout", "500", "503", "429"];

    private static Func<HttpStatusCode> Caida(string kind) => kind switch
    {
        "red" => () => throw new HttpRequestException("sin red"),
        "timeout" => () => throw new TaskCanceledException("timeout"),
        _ => () => (HttpStatusCode)int.Parse(kind),
    };

    [Theory]
    [MemberData(nameof(Caidas))]
    public async Task ValidateSession_LoginControl_caido_conserva_la_sesion_y_no_revoca(string kind)
    {
        var (result, _, db) = await RunAsync(Caida(kind));

        Assert.False(result.Failed);
        Assert.Null(db.RefreshTokens.Single().RevokedAt);
    }

    [Fact]
    public async Task ValidateSession_LoginControl_caido_no_lo_llama_en_cada_peticion()
    {
        var (result, fake, _) = await RunAsync(Caida("red"), requests: 3);

        Assert.False(result.Failed);
        Assert.Equal(1, fake.Calls);
    }

    [Fact]
    public async Task ValidateSession_LoginControl_caido_y_sesion_central_vencida_deniega_sin_revocar()
    {
        var expired = new CentralSession(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(-1));

        var (result, _, db) = await RunAsync(Caida("red"), central: expired);

        Assert.True(result.Failed);
        Assert.Null(db.RefreshTokens.Single().RevokedAt);
    }

    [Fact]
    public async Task ValidateSession_204_pasa_y_la_cache_evita_llamar_en_cada_peticion()
    {
        var (result, fake, db) = await RunAsync(() => HttpStatusCode.NoContent, requests: 3);

        Assert.False(result.Failed);
        Assert.Equal(1, fake.Calls);
        Assert.Null(db.RefreshTokens.Single().RevokedAt);
    }
}
