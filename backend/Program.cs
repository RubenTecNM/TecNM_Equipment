using System.Text;
using FluentValidation;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.IdentityModel.Tokens;
using TecnmInventario.Api.Common.Behaviors;
using TecnmInventario.Api.Common.Middleware;
using TecnmInventario.Api.Common.Notifications;
using TecnmInventario.Api.Common.Security;
using TecnmInventario.Api.Common.Storage;
using TecnmInventario.Api.Data;
using Microsoft.EntityFrameworkCore;
using TecnmInventario.Api.Common.Authorization;
using TecnmInventario.Api.Modules.Documents;
using TecnmInventario.Api.Common.Audit;
using TecnmInventario.Api.Common.Deletion;
using TecnmInventario.Api.Modules.Auth;

// QuestPDF Community: gratis para instituciones públicas/educativas y organizaciones con
// ingresos menores a 1 M USD (https://www.questpdf.com/license/). El TecNM califica.
QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers(o => o.Filters.Add<TecnmInventario.Api.Common.Idempotency.IdempotencyFilter>());
builder.Services.AddOpenApi();

// Notificaciones: SignalR del framework compartido + notificador scoped.
builder.Services.AddSignalR();
builder.Services.AddScoped<NotificationRecipients>();
builder.Services.AddScoped<INotifier, Notifier>();
builder.Services.AddScoped<TecnmInventario.Api.Modules.Notifications.NotificationsSweep>();
builder.Services.AddHostedService<TecnmInventario.Api.Modules.Notifications.NotificationsSweepService>();

builder.Services.AddDbContext<TecnmInventarioDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("DefaultConnection")));

builder.Services.AddValidatorsFromAssembly(typeof(Program).Assembly);
builder.Services.AddBusinessPipeline();

// Services de cada módulo (Modules/<F>/<F>Service.cs), por convención.
foreach (var t in typeof(Program).Assembly.GetTypes().Where(t => t is { IsClass: true, IsAbstract: false, Namespace: not null }
         && t.Namespace.StartsWith("TecnmInventario.Api.Modules.") && t.Name == t.Namespace[(t.Namespace.LastIndexOf('.') + 1)..] + "Service"))
    builder.Services.AddScoped(t);

builder.Services.Configure<JwtOptions>(builder.Configuration.GetSection(JwtOptions.SectionName));
builder.Services.AddScoped<IJwtTokenGenerator, JwtTokenGenerator>();

builder.Services.Configure<AuthOptions>(builder.Configuration.GetSection(AuthOptions.SectionName));
builder.Services.Configure<SessionValidationOptions>(builder.Configuration.GetSection(SessionValidationOptions.SectionName));
builder.Services.AddScoped<IAuthCookieWriter, AuthCookieWriter>();
builder.Services.AddScoped<IAuthSessionIssuer, AuthSessionIssuer>();

builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICurrentUserService, CurrentUserService>();

builder.Services.Configure<FileStorageOptions>(builder.Configuration.GetSection(FileStorageOptions.SectionName));
// Storage:LocalPath puede ser relativa (recomendado): se resuelve contra el
// ContentRoot de la API para no depender de rutas absolutas de la máquina.
builder.Services.PostConfigure<FileStorageOptions>(options =>
    options.LocalPath = StoragePathResolver.Resolve(
        options.LocalPath, builder.Environment.ContentRootPath));
builder.Services.AddSingleton<IFileStorageService, LocalDiskFileStorageService>();

var jwtSecret = builder.Configuration["Jwt:Secret"] ?? string.Empty;
var jwtIssuer = builder.Configuration["Jwt:Issuer"]
    ?? throw new InvalidOperationException("Falta configurar Jwt:Issuer en user-secrets.");
var jwtAudience = builder.Configuration["Jwt:Audience"]
    ?? throw new InvalidOperationException("Falta configurar Jwt:Audience en user-secrets.");

var authOptions = builder.Configuration.GetSection(AuthOptions.SectionName).Get<AuthOptions>() ?? new AuthOptions();

// Falla al arrancar (no en la primera petición) si la configuración de
// seguridad es insegura: secreto JWT débil o de ejemplo, o cookies sin Secure
// fuera de Development.
SecurityStartupValidator.Validate(jwtSecret, builder.Environment.IsDevelopment(), authOptions.CookieSecure, authOptions);
SecurityStartupValidator.ValidateAllowedHosts(builder.Environment.IsDevelopment(), builder.Configuration["AllowedHosts"]);

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.MapInboundClaims = false;
        // La SPA manda el JWT en la cookie HttpOnly; el header Bearer se
        // conserva para curl y tests.
        options.Events = new JwtBearerEvents
        {
            OnMessageReceived = context =>
            {
                if (string.IsNullOrEmpty(context.Request.Headers.Authorization) &&
                    context.Request.Cookies.TryGetValue(AuthCookies.AccessToken, out var token))
                {
                    context.Token = token;
                }
                return Task.CompletedTask;
            },
            // S4: el token vale solo si el usuario sigue activo y con el mismo rol.
            OnTokenValidated = SessionPrincipalValidator.ValidateAsync
        };
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = jwtIssuer,
            ValidateAudience = true,
            ValidAudience = jwtAudience,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSecret)),
            ClockSkew = TimeSpan.FromMinutes(1)
        };
    });

builder.Services.AddMemoryCache();
builder.Services.AddSingleton<IAuthorizationPolicyProvider, PermissionPolicyProvider>();
builder.Services.AddScoped<IRolePermissionService, RolePermissionService>();
builder.Services.AddScoped<IDocumentAccessAuthorizer, DocumentAccessAuthorizer>();
builder.Services.AddScoped<IAuditLogService, AuditLogService>();
builder.Services.AddScoped<ISoftDeleteAuditor, SoftDeleteAuditor>();
builder.Services.AddScoped<TecnmInventario.Api.Modules.Assets.IAssetStatusChanger, TecnmInventario.Api.Modules.Assets.AssetStatusChanger>();
builder.Services.AddScoped<TecnmInventario.Api.Modules.BulkImport.AssetImportChecker>();
// Asistente IA local (servicio "ia"): conversión de archivos para la carga masiva.
builder.Services.Configure<TecnmInventario.Api.Common.Ai.AiOptions>(
    builder.Configuration.GetSection(TecnmInventario.Api.Common.Ai.AiOptions.SectionName));
// 5 min es el tope de la carga masiva (una imagen); el asistente pone su propio límite por petición.
builder.Services.AddHttpClient<TecnmInventario.Api.Common.Ai.IAiClient,
    TecnmInventario.Api.Common.Ai.AiClient>(c => c.Timeout = TimeSpan.FromMinutes(5));
// LoginControl (canje del código con la API key): nunca sigue redirecciones, para que la
// cabecera Authorization no termine en otro origen.
builder.Services.AddHttpClient("CentralLogin")
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
builder.Services.AddScoped<TecnmInventario.Api.Modules.Auth.CentralSessionValidator>();
builder.Services.AddSingleton<TecnmInventario.Api.Modules.Auth.LocalAdminAccess>();
builder.Services.AddScoped<TecnmInventario.Api.Modules.Users.LoginControlDirectoryClient>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<TecnmInventario.Api.Modules.BulkImport.AiImportJobs>();
builder.Services.AddScoped<TecnmInventario.Api.Modules.BulkImport.AiImportProcessor>();
builder.Services.AddHostedService<TecnmInventario.Api.Modules.BulkImport.AiImportWorker>();
// Asistente ("Pregúntale a la IA"): herramientas de solo lectura sobre queries existentes.
builder.Services.AddSingleton<TecnmInventario.Api.Modules.Assistant.ConversationStore>();
builder.Services.AddSingleton<TecnmInventario.Api.Modules.Assistant.ManualIndex>();
builder.Services.AddScoped<TecnmInventario.Api.Modules.Assistant.AssistantOrchestrator>();
builder.Services.AddScoped<TecnmInventario.Api.Modules.Assistant.AssistantSessionLoader>();
foreach (var tool in typeof(Program).Assembly.GetTypes().Where(t => t is { IsClass: true, IsAbstract: false }
             && typeof(TecnmInventario.Api.Modules.Assistant.IAssistantTool).IsAssignableFrom(t)))
    builder.Services.AddScoped(typeof(TecnmInventario.Api.Modules.Assistant.IAssistantTool), tool);
builder.Services.AddScoped<IAuthorizationHandler, PermissionAuthorizationHandler>();
builder.Services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationMiddlewareResultHandler, ProblemDetailsAuthorizationResultHandler>();

builder.Services.Configure<TecnmInventario.Api.Modules.Tickets.TicketOptions>(
    builder.Configuration.GetSection(TecnmInventario.Api.Modules.Tickets.TicketOptions.SectionName));
builder.Services.AddHostedService<TecnmInventario.Api.Modules.Tickets.TicketAutoCloseService>();
builder.Services.AddHostedService<RefreshTokenCleanupService>();

// Avisos por correo (apagados hasta que `tecnm mail setup` configure el buzón).
builder.Services.Configure<TecnmInventario.Api.Common.Mail.MailOptions>(
    builder.Configuration.GetSection(TecnmInventario.Api.Common.Mail.MailOptions.SectionName));
builder.Services.AddScoped<TecnmInventario.Api.Common.Mail.MailQueue>();
builder.Services.AddScoped<TecnmInventario.Api.Modules.Tickets.TicketMail>();
builder.Services.AddHostedService<TecnmInventario.Api.Common.Mail.MailOutboxSender>();

// Producción: pantallas (nginx, :6010) y API (nginx -> api, :6011) en orígenes distintos.
// Solo los orígenes listados pueden llamar con cookies; Content-Disposition se expone
// para que las descargas conserven el nombre del archivo.
var corsOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
if (corsOrigins.Length > 0)
{
    builder.Services.AddCors(options => options.AddDefaultPolicy(policy => policy
        .WithOrigins(corsOrigins)
        .AllowCredentials()
        .WithHeaders("Content-Type", AuthCookies.CsrfHeader, "Idempotency-Key", "X-Requested-With", "X-SignalR-User-Agent")
        .WithMethods("GET", "POST", "PUT", "PATCH", "DELETE")
        .WithExposedHeaders("Content-Disposition")));
}

builder.Services.AddAuthorization(options =>
{
    options.FallbackPolicy = new AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .Build();
});

// IP real detrás del proxy + límites de intentos por IP y por cuenta.
builder.Services.AddPerimeterSecurity(builder.Configuration);

var app = builder.Build();

// Primero: todo lo que sigue (límites por IP, created_ip, esquema HTTPS) debe
// ver la IP y el esquema del cliente, no los del proxy.
app.UseForwardedHeaders();
app.UseMiddleware<SecurityHeadersMiddleware>();
app.UseMiddleware<ExceptionHandlingMiddleware>();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}
else
{
    app.UseHsts();
}

app.UseHttpsRedirection();
if (corsOrigins.Length > 0)
{
    app.UseCors();
}
app.UseMiddleware<CsrfMiddleware>();
app.UseAuthentication();
// Después de autenticar: el límite de altas de ticket es por persona.
app.UseRateLimiter();
app.UseAuthorization();
app.MapControllers();
app.MapHub<NotificationsHub>(NotificationsHub.Path, o => o.CloseOnAuthenticationExpiration = true);
// Solo Development + Auth:LoginControl:DevStub (el validador de arranque lo impide en cualquier otro entorno).
if (app.Environment.IsDevelopment() && authOptions.LoginControl.DevStub)
{
    TecnmInventario.Api.Modules.Auth.DevLoginControlStub.Map(app, authOptions);
}

// Salud para el CLI y Docker: API arriba y BD alcanzable. Sin datos del inventario.
app.MapGet("/api/health", async (TecnmInventarioDbContext db, CancellationToken ct) =>
{
    var databaseUp = await db.Database.CanConnectAsync(ct);
    return databaseUp
        ? Results.Ok(new { status = "ok", database = "ok" })
        : Results.Json(new { status = "degradado", database = "sin conexión" }, statusCode: StatusCodes.Status503ServiceUnavailable);
}).AllowAnonymous();

// Ruta de API inexistente: 404 (contrato del template TecNM), no 401 de la política por omisión.
app.MapFallback("/api/{**rest}", () => Results.Problem(title: "Recurso no encontrado", statusCode: StatusCodes.Status404NotFound))
    .AllowAnonymous();

app.Run();

// Expuesto para WebApplicationFactory<Program> en los tests de integración HTTP.
public partial class Program { }
