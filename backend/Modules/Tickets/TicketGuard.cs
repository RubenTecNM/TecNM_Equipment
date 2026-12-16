using Microsoft.EntityFrameworkCore;
using TecnmInventario.Api.Common.Domain;
using TecnmInventario.Api.Data;

namespace TecnmInventario.Api.Modules.Tickets;

/// <summary>
/// Freno a tickets repetidos o en exceso (specs/tickets.spec.md, "Duplicados y exceso"). Lo usan
/// POST /api/tickets (pantalla y tarjeta de Tecsito) y el borrador de Tecsito, con la misma regla.
/// </summary>
public static class TicketGuard
{
    public static readonly string[] OpenStatuses =
        [TicketStatusCodes.Abierto, TicketStatusCodes.EnAtencion, TicketStatusCodes.EsperandoUsuario];

    public sealed record OpenTicket(long TicketId, string Title);

    /// <summary>
    /// Ticket abierto del mismo solicitante sobre el mismo problema: mismo equipo; sin equipo, misma
    /// categoría y mismo título (sin distinguir mayúsculas ni espacios de los extremos).
    /// </summary>
    public static Task<OpenTicket?> FindDuplicateAsync(
        TecnmInventarioDbContext context, long requesterId, long categoryId, long? assetId, string title,
        CancellationToken ct)
    {
        var open = context.Tickets.AsNoTracking()
            .Where(t => t.RequesterId == requesterId && OpenStatuses.Contains(t.Status));
        if (assetId is { } id)
        {
            open = open.Where(t => t.AssetId == id);
        }
        else
        {
            var normalized = title.Trim().ToLower();
            open = open.Where(t => t.AssetId == null && t.TicketCategoryId == categoryId && t.Title.Trim().ToLower() == normalized);
        }

        return open.OrderBy(t => t.TicketId).Select(t => new OpenTicket(t.TicketId, t.Title)).FirstOrDefaultAsync(ct);
    }

    public static string DuplicateMessage(OpenTicket t)
        => $"Ya tienes abierto el ticket {TicketMail.Number(t.TicketId)} «{t.Title}» sobre este problema. Agrega ahí un comentario en lugar de levantar otro.";

    /// <summary>Tickets que el solicitante levantó en las últimas 24 horas.</summary>
    public static Task<int> CreatedLastDayAsync(TecnmInventarioDbContext context, long requesterId, DateTime nowUtc, CancellationToken ct)
    {
        var since = nowUtc.AddHours(-24);
        return context.Tickets.CountAsync(t => t.RequesterId == requesterId && t.CreatedAt >= since, ct);
    }

    public const string LimitMessage =
        "Ya levantaste el máximo de tickets permitido en 24 horas. Si es urgente, comenta en uno abierto o habla con soporte.";

    /// <summary>
    /// Serializa las altas de un mismo solicitante dentro de la transacción, para que dos clics
    /// simultáneos no pasen juntos las comprobaciones. InMemory no tiene locks.
    /// </summary>
    public static async Task LockRequesterAsync(TecnmInventarioDbContext context, long requesterId, CancellationToken ct)
    {
        if (!context.Database.IsRelational())
        {
            return;
        }

        await context.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtext('tickets.create'), {(int)(requesterId % int.MaxValue)})", ct);
    }
}
