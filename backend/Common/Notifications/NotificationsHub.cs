using System.IdentityModel.Tokens.Jwt;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace TecnmInventario.Api.Common.Notifications;

/// <summary>
/// Hub de solo empuje: al conectarse, el servidor asigna al usuario a su grupo
/// user:{id}. No expone métodos para unirse a otros grupos.
/// </summary>
[Authorize]
public sealed class NotificationsHub : Hub
{
    // Bajo /api: la cookie de sesión se emite con Path=/api y el navegador no la manda a otras rutas.
    public const string Path = "/api/hubs/notifications";

    public static string UserGroup(long userId) => $"user:{userId}";

    public override async Task OnConnectedAsync()
    {
        var sub = Context.User?.FindFirst(JwtRegisteredClaimNames.Sub)?.Value
            ?? Context.User?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        if (long.TryParse(sub, out var userId))
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, UserGroup(userId));
        }

        await base.OnConnectedAsync();
    }
}
