using System.Security.Cryptography;
using System.Text;
using TecnmInventario.Api.Common.Security;

namespace TecnmInventario.Api.Common.Middleware;

/// <summary>
/// Protección CSRF double-submit para la sesión por cookies: en métodos que
/// escriben, el header X-CSRF-Token debe coincidir con la cookie tecnm_csrf.
/// Solo aplica cuando la petición trae cookies de sesión. S2: una cabecera
/// Authorization ya NO basta para saltarla; solo un "Bearer ..." SIN cookies de
/// sesión (curl, integraciones), que el navegador no puede forjar.
/// </summary>
public class CsrfMiddleware
{
    // Solo el arnés de pruebas (ApiFactory) abre sesión con POST /api/auth/login; el login real es por LoginControl.
    private static readonly string[] ExemptPrefixes =
    [
        "/api/auth/login",
        // El negotiate del hub no escribe datos; el hub solo empuja { unread }.
        "/api/hubs/notifications/negotiate"
    ];

    private readonly RequestDelegate _next;
    private readonly ILogger<CsrfMiddleware> _logger;

    public CsrfMiddleware(RequestDelegate next, ILogger<CsrfMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (RequiresCheck(context) && !TokensMatch(context))
        {
            _logger.LogWarning("Token CSRF ausente o inválido en {Path}", context.Request.Path);
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new
            {
                title = "Acceso prohibido",
                status = StatusCodes.Status403Forbidden,
                detail = "Token CSRF ausente o inválido. Recarga la página e intenta de nuevo."
            });
            return;
        }

        await _next(context);
    }

    private static bool RequiresCheck(HttpContext context)
    {
        var request = context.Request;

        if (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) ||
            HttpMethods.IsOptions(request.Method))
            return false;

        var hasSessionCookie = request.Cookies.ContainsKey(AuthCookies.AccessToken) ||
                               request.Cookies.ContainsKey(AuthCookies.RefreshToken);

        if (IsBearer(request.Headers.Authorization.ToString()) && !hasSessionCookie)
            return false;

        var path = request.Path.Value ?? string.Empty;
        if (ExemptPrefixes.Any(p => path.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            return false;

        // Con cookie de sesión siempre se exige el token, venga o no otra
        // cabecera Authorization ("Basic ...", "Bearer ..." + cookie, etc.).
        return hasSessionCookie;
    }

    private static bool IsBearer(string authorization)
        => authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase);

    private static bool TokensMatch(HttpContext context)
    {
        var cookie = context.Request.Cookies[AuthCookies.Csrf];
        var header = context.Request.Headers[AuthCookies.CsrfHeader].ToString();

        if (string.IsNullOrEmpty(cookie) || string.IsNullOrEmpty(header))
            return false;

        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(cookie), Encoding.UTF8.GetBytes(header));
    }
}
