using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using TecnmInventario.Api.Common.Security;
using TecnmInventario.Api.Modules.Auth;

namespace TecnmInventario.Api.Modules.Auth;

/// <summary>
/// La sesión viaja en cookies HttpOnly (tecnm_at / tecnm_rt) que escriben los
/// Handlers vía IAuthCookieWriter; ningún endpoint devuelve tokens en el cuerpo.
/// </summary>
[ApiController]
[Route("api/[controller]")]
public class AuthController : ControllerBase
{
    private readonly AuthService _service;

    public AuthController(AuthService service)
    {
        _service = service;
    }

    [HttpPost("refresh")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.Refresh)]
    public async Task<ActionResult<AuthUserResponse>> Refresh(CancellationToken cancellationToken)
    {
        var result = await _service.RefreshSessionAsync(new RefreshSessionCommand(), cancellationToken);
        return Ok(result);
    }

    // Anónimo: el JWT de acceso puede haber expirado y aun así hay que
    // revocar el refresh y borrar las cookies.
    [HttpPost("logout")]
    [AllowAnonymous]
    public async Task<IActionResult> Logout(CancellationToken cancellationToken)
    {
        await _service.LogoutAsync(new LogoutCommand(), cancellationToken);
        return NoContent();
    }

    [HttpGet("me")]
    public async Task<ActionResult<AuthUserResponse>> Me(CancellationToken cancellationToken)
    {
        var result = await _service.GetMeAsync(new GetMeQuery(), cancellationToken);
        return Ok(result);
    }

    [HttpGet("providers")]
    [AllowAnonymous]
    public async Task<ActionResult<GetProvidersResponse>> Providers(CancellationToken cancellationToken)
    {
        var result = await _service.GetProvidersAsync(new GetProvidersQuery(), cancellationToken);
        return Ok(result);
    }

    // Enlace que abre `tecnm` (sección Admin) en el servidor; se rechaza en cuanto LoginControl está configurado.
    [HttpGet("local-admin")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.Login)]
    public async Task<IActionResult> LocalAdmin([FromQuery] string? code, CancellationToken cancellationToken)
    {
        var result = await _service.LocalAdminLoginAsync(new LocalAdminLoginCommand(code), cancellationToken);
        return Redirect(result.RedirectUrl);
    }

    /// <summary>Contraseña del administrador local: solo sin LoginControl configurado o mientras no responde.</summary>
    [HttpPost("local-login")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.Login)]
    public async Task<ActionResult<AuthUserResponse>> LocalLogin(LocalPasswordLoginCommand command, CancellationToken cancellationToken)
        => Ok(await _service.LocalPasswordLoginAsync(command, cancellationToken));

    // Ruta fija que LoginControl resuelve sobre la URL del sitio: ?ticket= (paso 1) o ?code=&state= (paso 2).
    // El "/" inicial la saca del prefijo api/auth: nginx y el proxy de Vite la mandan a la API en el origen de la SPA.
    [HttpGet("/auth/remote-login")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.Login)]
    public async Task<IActionResult> CentralLogin(
        [FromQuery] string? ticket,
        [FromQuery] string? code,
        [FromQuery] string? state,
        CancellationToken cancellationToken)
    {
        var result = await _service.CentralLoginAsync(new CentralLoginCommand(ticket, code, state), cancellationToken);
        return Redirect(result.RedirectUrl);
    }
}
