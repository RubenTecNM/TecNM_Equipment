namespace TecnmInventario.Api.Common.Security;

/// <summary>
/// Límites de intentos (sección "Security:RateLimiting"). Los valores por
/// defecto son los aprobados para producción; cada uno se puede ajustar por
/// configuración (p. ej. Security__RateLimiting__LoginPermitLimit).
/// </summary>
public sealed class RateLimitingOptions
{
    public const string SectionName = "Security:RateLimiting";

    /// <summary>Peticiones de inicio de sesión por IP y ventana.</summary>
    public int LoginPermitLimit { get; set; } = 300;

    public int LoginWindowSeconds { get; set; } = 60;

    /// <summary>Peticiones a /api/auth/refresh por IP y ventana.</summary>
    public int RefreshPermitLimit { get; set; } = 300;

    public int RefreshWindowSeconds { get; set; } = 60;

    /// <summary>
    /// Altas de ticket por persona y ventana (por IP no: con NAT o Docker Desktop toda la escuela llega con la misma).
    /// Solo frena un script, también de quien tiene tickets.manage; el límite fino es Tickets:MaxPerUserPerDay.
    /// </summary>
    public int TicketCreatePermitLimit { get; set; } = 20;

    public int TicketCreateWindowSeconds { get; set; } = 3600;

    /// <summary>Fallos de login permitidos por identificador dentro de la ventana.</summary>
    public int AccountMaxFailures { get; set; } = 5;

    public int AccountFailureWindowMinutes { get; set; } = 15;

    /// <summary>Duración del bloqueo por identificador al alcanzar el máximo de fallos.</summary>
    public int AccountLockoutMinutes { get; set; } = 15;
}
