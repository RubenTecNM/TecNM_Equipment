using TecnmInventario.Api.Common.Behaviors;
using TecnmInventario.Api.Modules.Auth;

namespace TecnmInventario.Api.Modules.Auth;

/// <summary>
/// Receptor del inicio de sesión central (LoginControl). Una sola URL registrada, dos pasos:
/// con <c>ticket</c> manda al navegador a confirmar en LoginControl; con <c>code</c> + <c>state</c> canjea
/// el código desde el backend y abre la sesión del inventario. Siempre termina en redirección.
/// </summary>
public sealed record CentralLoginCommand(string? Ticket, string? Code, string? State);

public sealed record CentralLoginResponse(string RedirectUrl);

/// <summary>Entrada del administrador local con el código de un solo uso de la CLI; solo mientras LoginControl no esté configurado.</summary>
public sealed record LocalAdminLoginCommand(string? Code);

/// <summary>Entrada del administrador local con la contraseña que se fija con <c>tecnm admin password</c>.</summary>
public sealed record LocalPasswordLoginCommand(string? Password)
{
    // Un record imprime sus propiedades: la contraseña nunca debe llegar a un log.
    public override string ToString() => nameof(LocalPasswordLoginCommand);
}

/// <summary>Perfil y permisos efectivos del usuario autenticado.</summary>
public sealed record GetMeQuery;

/// <summary>URL del portal LoginControl para el botón de entrada.</summary>
public sealed record GetProvidersQuery;

/// <param name="CentralLoginUrl">Portal de LoginControl si está configurado (el acceso empieza allí: el usuario abre el inventario desde su panel); null si no.</param>
/// <param name="DevLogins">Entradas de prueba del simulador de LoginControl; solo en Development con DevStub, null en cualquier otro caso.</param>
/// <param name="LocalAdmin">El administrador local puede entrar ahora con su contraseña (la tiene y LoginControl no está o no responde).</param>
public sealed record GetProvidersResponse(string? CentralLoginUrl = null, IReadOnlyList<DevLogin>? DevLogins = null, bool LocalAdmin = false);

public sealed record DevLogin(string Label, string Email);

/// <summary>Revoca el refresh token de la cookie y borra las cookies de sesión.</summary>
public sealed record LogoutCommand;

/// <summary>
/// Rota el refresh token de la cookie tecnm_rt y emite un JWT de acceso nuevo.
/// Sin parámetros: todo viaja en cookies.
/// </summary>
public sealed record RefreshSessionCommand;

/// <summary>
/// Perfil de la sesión: lo devuelven login, refresh y me. El token ya no
/// viaja en el cuerpo (va en cookie HttpOnly); los permisos efectivos del
/// rol se resuelven en servidor para que la UI filtre por permiso.
/// </summary>
public sealed record AuthUserResponse(
    long UserId,
    string Username,
    string Email,
    string FirstName,
    string LastName,
    string RoleCode,
    string RoleName,
    IReadOnlyList<string> Permissions);
