using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using TecnmInventario.Api.Data;
using TecnmInventario.Api.Modules.Auth;

namespace TecnmInventario.Api.Common.Security;

/// <summary>Sección "Security:SessionValidation".</summary>
public sealed class SessionValidationOptions
{
    public const string SectionName = "Security:SessionValidation";

    /// <summary>
    /// Segundos que se reutiliza el estado leído de un usuario. Es la ventana
    /// máxima en la que un JWT vigente sigue abriendo peticiones tras desactivar,
    /// borrar o cambiar de rol al usuario. 0 = consulta en cada petición.
    /// </summary>
    public int CacheSeconds { get; set; } = 30;
}

/// <summary>
/// S4: JwtBearer valida firma y caducidad, pero no si el usuario sigue activo.
/// En cada petición autenticada (cabecera Bearer o cookie tecnm_at) se compara
/// el token con el estado actual del usuario: inexistente, borrado lógicamente,
/// no activo o con un rol distinto al del claim -> 401.
/// </summary>
public static class SessionPrincipalValidator
{
    public const string ActiveStatus = "activo";

    /// <summary>Clave del estado en caché de un usuario; quien cambia su rol la borra al confirmar.</summary>
    public static string CacheKey(long userId) => $"session-user:{userId}";

    public static async Task ValidateAsync(TokenValidatedContext context)
    {
        var principal = context.Principal;
        var sub = principal?.FindFirst(JwtRegisteredClaimNames.Sub)?.Value;
        var roleClaim = principal?.FindFirst(ClaimTypes.Role)?.Value;

        if (!long.TryParse(sub, out var userId) || string.IsNullOrEmpty(roleClaim))
        {
            context.Fail("El token no identifica al usuario.");
            return;
        }

        var services = context.HttpContext.RequestServices;
        var cacheSeconds = services.GetRequiredService<IOptions<SessionValidationOptions>>().Value.CacheSeconds;

        var state = cacheSeconds > 0
            ? await services.GetRequiredService<IMemoryCache>().GetOrCreateAsync(
                CacheKey(userId),
                entry =>
                {
                    entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(cacheSeconds);
                    return LoadAsync(services, userId, context.HttpContext.RequestAborted);
                })
            : await LoadAsync(services, userId, context.HttpContext.RequestAborted);

        if (state is null || state.IsDeleted || state.Status != ActiveStatus ||
            !string.Equals(state.RoleCode, roleClaim, StringComparison.Ordinal))
        {
            // Sin datos personales en el log: solo el user_id.
            services.GetRequiredService<ILoggerFactory>()
                .CreateLogger(typeof(SessionPrincipalValidator))
                .LogInformation("Token rechazado: el usuario {UserId} ya no está activo o cambió de rol", userId);
            context.Fail("La sesión ya no es válida.");
            return;
        }

        // El administrador local solo existe mientras LoginControl no esté configurado o no responda.
        if (state.Username == AuthService.LocalAdminUsername
            && !await services.GetRequiredService<LocalAdminAccess>().IsAllowedAsync(context.HttpContext.RequestAborted))
        {
            context.Fail("El acceso local está bloqueado.");
            return;
        }

        // Sesión nacida en LoginControl: sigue vigente solo mientras la central lo diga (caché de 60 s).
        if (CentralSession.FromClaims(type => principal!.FindFirst(type)?.Value) is { } central
            && !await services.GetRequiredService<CentralSessionValidator>().IsValidAsync(central, context.HttpContext.RequestAborted))
        {
            context.Fail("La sesión central ya no es válida.");
        }
    }

    // IgnoreQueryFilters: sin él, un usuario borrado lógicamente se vería como
    // "no existe"; así se distinguen ambos casos (y se rechazan los dos).
    private static Task<UserSessionState?> LoadAsync(IServiceProvider services, long userId, CancellationToken cancellationToken)
        => services.GetRequiredService<TecnmInventarioDbContext>().AppUsers
            .IgnoreQueryFilters(["SoftDelete"])
            .AsNoTracking()
            .Where(u => u.UserId == userId)
            .Select(u => new UserSessionState(u.Status, u.IsDeleted, u.Role.Code, u.Username))
            .FirstOrDefaultAsync(cancellationToken);

    private sealed record UserSessionState(string Status, bool IsDeleted, string RoleCode, string Username);
}
