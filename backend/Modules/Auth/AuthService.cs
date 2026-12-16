using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TecnmInventario.Api.Common.Audit;
using TecnmInventario.Api.Common.Behaviors;
using TecnmInventario.Api.Common.Domain;
using TecnmInventario.Api.Common.Errors;
using TecnmInventario.Api.Common.Security;
using TecnmInventario.Api.Core.Entities;
using TecnmInventario.Api.Data;
using TecnmInventario.Api.Modules.Auth;

namespace TecnmInventario.Api.Modules.Auth;

public sealed partial class AuthService
{
    private readonly TecnmInventarioDbContext _context;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly IHttpClientFactory _httpClients;
    private readonly IAuthSessionIssuer _sessions;
    private readonly IAuditLogService _auditLog;
    private readonly AuthOptions _options;
    private readonly ILogger<AuthService> _logger;
    private readonly ITransactionHooks _hooks;
    private readonly ICurrentUserService _currentUser;
    private readonly IHostEnvironment _environment;
    private readonly IAuthCookieWriter _cookies;
    private readonly TimeSpan _rotationGrace;
    private readonly HashSet<string> _adminEmails;
    private readonly IValidationRunner _validation;
    private readonly ITransactionRunner _transactions;
    private readonly LocalAdminAccess _localAdmin;

    public AuthService(
        TecnmInventarioDbContext context,
        IHttpContextAccessor httpContextAccessor,
        IHttpClientFactory httpClients,
        IAuthSessionIssuer sessions,
        IAuditLogService auditLog,
        IOptions<AuthOptions> options,
        ILogger<AuthService> logger,
        ITransactionHooks hooks,
        ICurrentUserService currentUser,
        IHostEnvironment environment,
        IAuthCookieWriter cookies,
        IValidationRunner validation,
        ITransactionRunner transactions,
        LocalAdminAccess localAdmin)
    {
        _context = context;
        _httpContextAccessor = httpContextAccessor;
        _httpClients = httpClients;
        _sessions = sessions;
        _auditLog = auditLog;
        _options = options.Value;
        _logger = logger;
        _hooks = hooks;
        _currentUser = currentUser;
        _environment = environment;
        _cookies = cookies;
        _rotationGrace = TimeSpan.FromSeconds(Math.Max(0, options.Value.RefreshReuseGraceSeconds));
        _adminEmails = options.Value.AdminEmails.ToHashSet(); // AuthOptions ya los deja con trim y en minúsculas
        _validation = validation;
        _transactions = transactions;
        _localAdmin = localAdmin;
    }

    public const string Provider = "logincontrol";

    public const string StateCookie = "tecnm_lc_state";

    public const string CookiePath = "/auth/remote-login";

    // Códigos que la SPA traduce en /login?error=...
    public const string ErrorNotConfigured = "central_no_configurado";

    public const string ErrorFailed = "central_fallido";

    public const string ErrorNoAccess = "central_sin_acceso";

    public const string ErrorUnavailable = "central_no_disponible";

    public const string ErrorLocalBlocked = "local_bloqueado";

    public const string ErrorLocalCode = "local_vencido";

    /// <summary>Cuenta que crea la CLI (TecnmCli.Deployment.LocalAdminSql). El ":" impide que un correo genere el mismo usuario.</summary>
    public const string LocalAdminUsername = "admin:local";

    private const string AdminRole = "ADMIN";

    private const string GeneralRole = "USUARIO_GENERAL";

    private const string UniqueViolation = "23505";

    private static readonly TimeSpan StateLifetime = TimeSpan.FromMinutes(2);

 // guía de integración: Max-Age=120; el ticket vive 60 s
    private static readonly TimeSpan ExchangeTimeout = TimeSpan.FromSeconds(10);

    // ¿Alguno de estos correos está en AdminEmails (igualdad exacta, minúsculas, trim)? Solo cuentan los correos
    // de un dominio de AllowedEmailDomains: un correo secundario de otro dominio nunca da ADMIN (M1).
    private bool IsAdminEmail(IEnumerable<string> emails)
    {
        var admins = _options.AdminEmails.Where(e => !string.IsNullOrWhiteSpace(e)).Select(e => e.Trim().ToLowerInvariant()).ToHashSet();
        return emails.Select(e => e.Trim().ToLowerInvariant()).Where(IsAllowedEmailDomain).Any(admins.Contains);
    }

    // D2. AdminEmails solo decide ADMIN: en la lista -> ADMIN; era ADMIN y ya no está -> USUARIO_GENERAL;
    // cualquier otro rol (TECNICO o USUARIO_GENERAL, asignado por un ADMIN) se respeta. Audita el cambio.
    // false = el rol destino no existe.
    private async Task<bool> SyncRoleAsync(AppUser user, List<string> emails, CancellationToken cancellationToken)
    {
        var code = IsAdminEmail(emails) ? AdminRole
            : user.Role.Code == AdminRole ? GeneralRole
            : user.Role.Code;
        if (user.Role.Code == code) return true;
        var role = await _context.Roles.FirstOrDefaultAsync(r => r.Code == code && !r.IsDeleted, cancellationToken);
        if (role is null)
        {
            _logger.LogError("LoginControl: no existe el rol {Role}", code);
            return false;
        }

        var before = new { Role = user.Role.Code };
        user.RoleId = role.RoleId;
        user.Role = role;
        await _context.SaveChangesAsync(cancellationToken);
        await _auditLog.LogAsync("app_users", user.UserId, "UPDATE", before, new { Role = code }, cancellationToken);
        _logger.LogInformation("LoginControl: rol de user_id {UserId} ajustado a {Role}", user.UserId, code);
        return true;
    }

    // Crea la cuenta del primer ingreso. Devuelve null si no hay correo usable o el dominio no es institucional.
    // Nace como USUARIO_GENERAL; SyncRoleAsync la sube a ADMIN si su correo (de un dominio permitido) está en AdminEmails.
    private async Task<AppUser?> AutoProvisionAsync(
        CentralIdentity identity, List<string> emails, string subject, CancellationToken cancellationToken)
    {
        // Prefiere el correo de Microsoft; ambos ya vienen normalizados en 'emails'.
        var email = (identity.MicrosoftEmail ?? identity.GoogleEmail)?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(email) || !emails.Contains(email)) email = emails.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(email) || !IsAllowedEmailDomain(email)) return null;

        try
        {
            return await CentralAccounts.CreateAsync(_context, _auditLog, _logger,
                identity.FirstNames, identity.PaternalLastName, email, emails, subject, cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: UniqueViolation })
        {
            // Carrera: otra alta ganó el correo o el usuario. La transacción quedó abortada, así que no se
            // sigue dentro de ella: se lanza para que TransactionRunner revierta y el middleware redirija
            // con el mismo rechazo genérico. Quien reintente desde LoginControl ya encuentra la cuenta.
            throw new RedirectRejectionException(
                Fail(ErrorNoAccess).RedirectUrl, $"Alta automática en conflicto (probable carrera): {ex.GetType().Name}");
        }
    }

    private bool IsAllowedEmailDomain(string email) => CentralAccounts.IsAllowedEmailDomain(_options.AllowedEmailDomains, email);

    private async Task<(ExchangeResponse? Exchange, string Error)> ExchangeAsync(AuthOptions.LoginControlOptions central, string code, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ExchangeTimeout);
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{central.BaseUrl.TrimEnd('/')}/api/modules/exchange")
            {
                Content = JsonContent.Create(new { moduleId = Guid.Parse(central.ModuleId), code }),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", central.ApiKey);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var response = await _httpClients.CreateClient("CentralLogin").SendAsync(request, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("LoginControl rechazó el canje ({Status})", (int)response.StatusCode);
                return (null, response.StatusCode == System.Net.HttpStatusCode.Forbidden ? ErrorNoAccess
                    : (int)response.StatusCode >= 500 ? ErrorUnavailable : ErrorFailed);
            }
            var body = await response.Content.ReadFromJsonAsync<ExchangeResponse>(cancellationToken: timeout.Token);
            // Sin session no hay cómo validar la vigencia central después: se trata como canje fallido.
            return (body is { User.Id: var id, Session.Id: var sid } && id != Guid.Empty && sid != Guid.Empty ? body : null, ErrorFailed);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or NotSupportedException)
        {
            // Sin detalles al navegador: solo si LoginControl no respondió o si el canje falló.
            _logger.LogWarning("No se pudo canjear el código con LoginControl: {Error}", ex.GetType().Name);
            return (null, ex is HttpRequestException or TaskCanceledException ? ErrorUnavailable : ErrorFailed);
        }
    }

    private CookieOptions StateCookieOptions(DateTimeOffset? expires) => new()
    {
        HttpOnly = true,
        Secure = _options.CookieSecure,
        SameSite = SameSiteMode.Lax,
        Path = CookiePath,
        Expires = expires,
        IsEssential = true,
    };

    private CentralLoginResponse Fail(string code) => new(SpaUrl($"/login?error={code}"));

    private string SpaUrl(string path) => $"{_options.SpaBaseUrl.TrimEnd('/')}{path}";

    // ticket y code de LoginControl: 32 bytes en hexadecimal (64 caracteres).
    [GeneratedRegex("^[0-9a-fA-F]{64}$")]
    private static partial Regex Secret();

    private sealed record ExchangeResponse(CentralIdentity? User, ExchangeSession? Session);

    private sealed record ExchangeSession(Guid Id, DateTimeOffset ExpiresAt);

    private sealed record CentralIdentity(
        Guid Id, string? FirstNames, string? PaternalLastName, string? MaternalLastName, string? GoogleEmail, string? MicrosoftEmail);

    private async Task<bool> StillAdminAsync(AppUser user, CancellationToken cancellationToken)
    {
        if (_adminEmails.Count == 0) return false;
        var linked = await _context.UserExternalLogins.Where(l => l.UserId == user.UserId)
            .Select(l => l.Email).ToListAsync(cancellationToken);
        return IsAdminEmail(linked.Append(user.Email));
    }

    
    public async Task<CentralLoginResponse> CentralLoginAsync(
        CentralLoginCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        return await _transactions.RunAsync<CentralLoginResponse>(async () =>
        {
            var http = _httpContextAccessor.HttpContext ?? throw new InvalidOperationException("No hay una petición HTTP activa.");
            http.Response.Headers["Referrer-Policy"] = "no-referrer";

            var central = _options.LoginControl;
            if (!central.IsConfigured) return Fail(ErrorNotConfigured);

            // Paso 1: ticket preliminar -> confirmar el navegador en LoginControl con un state nuestro.
            if (command.Code is null && command.Ticket is not null)
            {
                if (!Secret().IsMatch(command.Ticket)) return Fail(ErrorFailed);
                var state = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
                http.Response.Cookies.Append(StateCookie, state, StateCookieOptions(DateTimeOffset.UtcNow.Add(StateLifetime)));
                var authorize = QueryHelpers.AddQueryString(
                    $"{central.BaseUrl.TrimEnd('/')}/api/modules/authorize",
                    new Dictionary<string, string?> { ["ticket"] = command.Ticket, ["state"] = state });
                return new CentralLoginResponse(authorize);
            }

            // Paso 2: code + state. La correlación se elimina antes de canjear, coincida o no.
            var expected = http.Request.Cookies[StateCookie];
            http.Response.Cookies.Delete(StateCookie, StateCookieOptions(null));
            if (command.Code is null || command.State is null || expected is null || !Secret().IsMatch(command.Code)
                || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(command.State)))
                return Fail(ErrorFailed);

            var (exchange, error) = await ExchangeAsync(central, command.Code, cancellationToken);
            // 403 = módulo deshabilitado o persona sin asignación vigente; red, timeout o 5xx = no disponible; lo demás (400/401/409) = reintentar desde LoginControl.
            if (exchange is null) return Fail(error);
            var identity = exchange.User!;
            var centralSession = new CentralSession(identity.Id, exchange.Session!.Id, exchange.Session.ExpiresAt);

            var subject = identity.Id.ToString();
            var link = await _context.UserExternalLogins
                .Include(l => l.User).ThenInclude(u => u.Role)
                .FirstOrDefaultAsync(l => l.Provider == Provider && l.Subject == subject, cancellationToken);

            var allEmails = new[] { identity.GoogleEmail, identity.MicrosoftEmail }
                .Where(e => !string.IsNullOrWhiteSpace(e)).Select(e => e!.Trim().ToLowerInvariant()).Distinct().ToList();
            var user = link?.User;
            if (user is null)
            {
                // Solo correos de los dominios institucionales (Auth:AllowedEmailDomains, igualdad exacta).
                // Sin dominios configurados nadie se liga por correo: falla cerrado.
                var emails = allEmails.Where(IsAllowedEmailDomain).ToList();
                if (emails.Count == 0)
                {
                    _logger.LogInformation("LoginControl sin correo de un dominio permitido");
                    return Fail(ErrorNoAccess);
                }

                var candidates = await _context.AppUsers.Include(u => u.Role)
                    .Where(u => !u.IsDeleted && u.Status == "activo" && emails.Contains(u.Email.ToLower()))
                    .Take(2)
                    .ToListAsync(cancellationToken);
                // Ambiguo (Google y Microsoft apuntan a cuentas distintas): no se adivina ni se crea.
                if (candidates.Count > 1)
                {
                    _logger.LogInformation("LoginControl con correo ambiguo ({Count} coincidencias)", candidates.Count);
                    return Fail(ErrorNoAccess);
                }

                if (candidates.Count == 0)
                {
                    // Nuevo: alta automática (el rol se fija abajo según AdminEmails).
                    user = await AutoProvisionAsync(identity, emails, subject, cancellationToken);
                    if (user is null) return Fail(ErrorNoAccess);
                }
                else
                {
                    user = candidates[0];
                    // La cuenta ya está ligada a otra identidad de LoginControl: no se reemplaza en silencio.
                    if (await _context.UserExternalLogins.AnyAsync(l => l.UserId == user.UserId && l.Provider == Provider, cancellationToken))
                        return Fail(ErrorNoAccess);

                    var newLink = new UserExternalLogin
                    {
                        UserId = user.UserId,
                        Provider = Provider,
                        Subject = subject,
                        Email = user.Email,
                        LinkedAt = DateTime.UtcNow,
                    };
                    _context.UserExternalLogins.Add(newLink);
                    await _context.SaveChangesAsync(cancellationToken);
                    await _auditLog.LogAsync(
                        "user_external_logins", newLink.UserExternalLoginId, "INSERT", null,
                        new { newLink.UserId, newLink.Provider, newLink.Subject, newLink.Email }, cancellationToken);
                }
            }

            if (user.IsDeleted || user.Status != "activo") return Fail(ErrorNoAccess);

            if (!await SyncRoleAsync(user, allEmails, cancellationToken)) return Fail(ErrorNoAccess);

            var session = await _sessions.IssueAsync(user, familyId: null, centralSession, cancellationToken);
            // Cookies solo con la sesión ya confirmada (TransactionRunner es dueño de la transacción).
            _hooks.OnCommit(() =>
            {
                _sessions.WriteCookies(session);
                return Task.CompletedTask;
            });
            return new CentralLoginResponse(SpaUrl("/"));
    
        }, cancellationToken);
    }

    /// <summary>Canjea el código de la CLI por una sesión del administrador local. Con LoginControl configurado siempre se rechaza.</summary>
    public async Task<CentralLoginResponse> LocalAdminLoginAsync(
        LocalAdminLoginCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        return await _transactions.RunAsync<CentralLoginResponse>(async () =>
        {
            var http = _httpContextAccessor.HttpContext ?? throw new InvalidOperationException("No hay una petición HTTP activa.");
            http.Response.Headers["Referrer-Policy"] = "no-referrer";
            if (_options.LoginControl.IsConfigured) return Fail(ErrorLocalBlocked);
            if (command.Code is null || !Secret().IsMatch(command.Code)) return Fail(ErrorLocalCode);

            var user = await _context.AppUsers.Include(u => u.Role).FirstOrDefaultAsync(
                u => u.Username == LocalAdminUsername && !u.IsDeleted && u.Status == "activo", cancellationToken);
            if (user is null) return Fail(ErrorLocalCode);

            var hash = AuthSessionIssuer.HashToken(command.Code);
            var now = DateTime.UtcNow;
            var codes = _context.CliAuthCodes.Where(c => c.CodeHash == hash && c.UserId == user.UserId);
            // UPDATE condicionado: de dos peticiones simultáneas con el mismo código solo una entra.
            if (await codes.Where(c => c.UsedAt == null && c.ExpiresAt > now)
                    .ExecuteUpdateAsync(s => s.SetProperty(c => c.UsedAt, now), cancellationToken) != 1)
                return Fail(ErrorLocalCode);

            await _auditLog.LogAsync("cli_auth_codes", await codes.Select(c => c.CliAuthCodeId).SingleAsync(cancellationToken), "UPDATE",
                new { Used = false }, new { Used = true, user.UserId, Source = "acceso local" }, cancellationToken);
            _logger.LogWarning("Entrada del administrador local (LoginControl sin configurar)");

            var session = await _sessions.IssueAsync(user, familyId: null, cancellationToken);
            _hooks.OnCommit(() =>
            {
                _sessions.WriteCookies(session);
                return Task.CompletedTask;
            });
            return new CentralLoginResponse(SpaUrl("/"));
        }, cancellationToken);
    }

    // Intentos fallidos en la ventana: por IP, y en total por si se reparten entre varias. Un bloqueo no se audita otra
    // vez, así que un atacante no puede llenar audit_log.
    private static readonly TimeSpan LockWindow = TimeSpan.FromMinutes(15);
    private const int MaxFailuresPerIp = 5;
    private const int MaxFailures = 20;
    private const string LocalLoginFailed = """{"LocalLogin":"failed"}""";

    /// <summary>Entrada de admin:local con contraseña; LoginControl configurado y en línea la rechaza siempre.</summary>
    public async Task<AuthUserResponse> LocalPasswordLoginAsync(
        LocalPasswordLoginCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        if (!await _localAdmin.IsAllowedAsync(cancellationToken))
            throw new BusinessRuleViolationException("LoginControl está disponible: entra con tu cuenta institucional.");

        // El intento fallido se confirma en la base; el error se lanza después, fuera de la transacción.
        var (profile, error) = await _transactions.RunAsync<(AuthUserResponse?, string)>(async () =>
        {
            const string wrong = "Contraseña incorrecta.";
            var id = await _context.AppUsers.Where(u => u.Username == LocalAdminUsername).Select(u => u.UserId)
                .FirstOrDefaultAsync(cancellationToken);
            // Un intento a la vez: peticiones simultáneas no pueden pasar del límite.
            await _context.Database.ExecuteSqlAsync(
                $"SELECT 1 FROM inventario.app_users WHERE user_id = {id} FOR NO KEY UPDATE", cancellationToken);
            var user = await _context.AppUsers.Include(u => u.Role).FirstOrDefaultAsync(
                u => u.UserId == id && !u.IsDeleted && u.Status == "activo", cancellationToken);
            if (user?.PasswordHash is null) return (null, wrong);

            var since = DateTime.UtcNow - LockWindow;
            var ip = _currentUser.IpAddress;
            var failures = _context.AuditLogs.Where(a => a.TableName == "app_users" && a.RecordId == id && a.PerformedAt > since
                && EF.Functions.JsonContains(a.NewData!, LocalLoginFailed));
            if (await failures.CountAsync(a => a.ClientIp == ip, cancellationToken) >= MaxFailuresPerIp
                || await failures.CountAsync(cancellationToken) >= MaxFailures)
                return (null, "Demasiados intentos fallidos. Espera 15 minutos y vuelve a intentarlo.");

            if (!LocalAdminAccess.VerifyPassword(command.Password!, user.PasswordHash))
            {
                await _auditLog.LogAsync("app_users", id, "UPDATE", null, new { LocalLogin = "failed" }, cancellationToken);
                _logger.LogWarning("Contraseña incorrecta del administrador local");
                return (null, wrong);
            }

            await _auditLog.LogAsync("app_users", id, "UPDATE", null, new { LocalLogin = "ok" }, cancellationToken);
            _logger.LogWarning("Entrada del administrador local con contraseña");
            var session = await _sessions.IssueAsync(user, familyId: null, cancellationToken);
            _hooks.OnCommit(() =>
            {
                _sessions.WriteCookies(session);
                return Task.CompletedTask;
            });
            return (session.Profile, "");
        }, cancellationToken);
        return profile ?? throw new BusinessRuleViolationException(error);
    }

    public async Task<AuthUserResponse> GetMeAsync(
        GetMeQuery query, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(query, cancellationToken);
        var user = await _context.AppUsers
            .AsNoTracking()
            .Include(u => u.Role)
            .FirstOrDefaultAsync(u => u.UserId == _currentUser.UserId && !u.IsDeleted, cancellationToken);

        // Un JWT vigente de una cuenta desactivada no debe seguir abriendo la UI.
        if (user is null || user.Status != "activo")
        {
            throw new UnauthorizedAccessException("La cuenta no está activa.");
        }

        return await _sessions.BuildProfileAsync(user, cancellationToken);
    
    }

    
    public async Task<GetProvidersResponse> GetProvidersAsync(
        GetProvidersQuery query, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(query, cancellationToken);
        var central = _options.LoginControl;
        // Solo el simulador (Development + DevStub; el validador de arranque lo impide en cualquier otro entorno).
        var dev = _environment.IsDevelopment() && central.DevStub
            ? new List<DevLogin>
            {
                new("Administrador (prueba)", central.DevAdminEmail),
                new("Usuario general (prueba)", central.DevUserEmail),
            }.Where(d => d.Email.Length > 0).ToList()
            : null;

        var localAdmin = await _context.AppUsers.AnyAsync(
                u => u.Username == LocalAdminUsername && !u.IsDeleted && u.Status == "activo" && u.PasswordHash != null, cancellationToken)
            && await _localAdmin.IsAllowedAsync(cancellationToken);

        return new GetProvidersResponse(central.IsConfigured ? central.BaseUrl : null, dev, localAdmin);
    
    }

    
    public async Task LogoutAsync(
        LogoutCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        var raw = _cookies.ReadRefreshToken();
        if (!string.IsNullOrEmpty(raw))
        {
            var hash = AuthSessionIssuer.HashToken(raw);
            await _context.RefreshTokens
                .Where(t => t.TokenHash == hash && t.RevokedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, DateTime.UtcNow), cancellationToken);
        }

        // Idempotente: sin cookie (o ya revocada) solo se limpian las cookies.
        _cookies.Clear();
    
    }

    
    public async Task<AuthUserResponse> RefreshSessionAsync(
        RefreshSessionCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        var raw = _cookies.ReadRefreshToken();
        if (string.IsNullOrEmpty(raw))
        {
            throw new UnauthorizedAccessException("La sesión expiró. Inicia sesión de nuevo.");
        }

        var hash = AuthSessionIssuer.HashToken(raw);
        var now = DateTime.UtcNow;

        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);

        // H4: la carga del refresh token no debe depender del filtro de
        // AppUser (RefreshToken.UserId es una FK requerida); sin esto, un
        // usuario borrado lógicamente haría desaparecer la fila entera del
        // token y nunca se llegaría a la comprobación explícita de abajo
        // (línea ~90) que revoca el token y responde con un mensaje claro.
        // RefreshToken no tiene columna is_deleted (backend/Core/Entities/
        // RefreshToken.cs:1-32), así que no hace falta un Where sobre la raíz.
        var current = await _context.RefreshTokens
            .IgnoreQueryFilters(["SoftDelete"])
            .Include(t => t.User).ThenInclude(u => u.Role)
            .FirstOrDefaultAsync(t => t.TokenHash == hash, cancellationToken);

        if (current is null || current.ExpiresAt <= now)
        {
            _cookies.Clear();
            throw new UnauthorizedAccessException("La sesión expiró. Inicia sesión de nuevo.");
        }

        if (current.RevokedAt is not null)
        {
            var benignRace = current.ReplacedById is not null && now - current.RevokedAt.Value < _rotationGrace;
            if (!benignRace)
            {
                // Reutilización de un token ya rotado: posible robo. Se cierra
                // toda la cadena de sesiones derivadas de ese login.
                _logger.LogWarning(
                    "Reutilización de refresh token revocado (usuario {UserId}, familia {FamilyId}); se revoca la familia",
                    current.UserId, current.FamilyId);

                await _context.RefreshTokens
                    .Where(t => t.FamilyId == current.FamilyId && t.RevokedAt == null)
                    .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now), cancellationToken);
                await transaction.CommitAsync(cancellationToken);

                _cookies.Clear();
            }

            // En la carrera benigna no se borran cookies: la otra pestaña ya
            // dejó las nuevas y el cliente reintenta con ellas.
            throw new UnauthorizedAccessException("La sesión ya fue renovada o revocada.");
        }

        var user = current.User;
        if (user.IsDeleted || user.Status != "activo"
            || (user.Username == LocalAdminUsername && !await _localAdmin.IsAllowedAsync(cancellationToken)))
        {
            current.RevokedAt = now;
            await _context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            _cookies.Clear();
            throw new UnauthorizedAccessException("La cuenta no está activa.");
        }

        // Un ADMIN que salió de Auth:AdminEmails no lo conserva renovando: se cierra su sesión y el
        // siguiente login recalcula el rol con los correos reales de LoginControl (aquí solo hay los de la cuenta).
        if (current.CentralSessionId is not null && user.Role.Code == "ADMIN"
            && !await StillAdminAsync(user, cancellationToken))
        {
            _logger.LogInformation("Usuario {UserId} ya no está en AdminEmails; se cierra su sesión", user.UserId);
            await _context.RefreshTokens
                .Where(t => t.FamilyId == current.FamilyId && t.RevokedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now), cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            _cookies.Clear();
            throw new UnauthorizedAccessException("Tus permisos cambiaron. Inicia sesión de nuevo.");
        }

        CentralSession? central = null;
        if (current.CentralSessionId is { } sid)
        {
            // 3FN: el id del usuario en LoginControl vive en su login ligado (UNIQUE user_id + provider).
            var subject = await _context.UserExternalLogins
                .Where(l => l.UserId == user.UserId && l.Provider == Provider)
                .Select(l => l.Subject).FirstOrDefaultAsync(cancellationToken);
            if (!Guid.TryParse(subject, out var centralUserId))
            {
                _logger.LogInformation("Usuario {UserId} sin login de LoginControl ligado; se cierra su sesión", user.UserId);
                await _context.RefreshTokens
                    .Where(t => t.FamilyId == current.FamilyId && t.RevokedAt == null)
                    .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now), cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                _cookies.Clear();
                throw new UnauthorizedAccessException("Inicia sesión de nuevo.");
            }

            central = new CentralSession(centralUserId, sid,
                new DateTimeOffset(DateTime.SpecifyKind(current.CentralSessionExpiresAt!.Value, DateTimeKind.Utc)));
        }

        var issued = await _sessions.IssueAsync(user, current.FamilyId, central, cancellationToken);

        current.RevokedAt = now;
        current.ReplacedById = issued.RefreshToken.RefreshTokenId;
        await _context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        // S1: cookies solo con la rotación ya confirmada. Si el commit falla,
        // el cliente conserva su cookie y el token anterior sigue válido.
        _sessions.WriteCookies(issued);

        return issued.Profile;
    
    }

}
