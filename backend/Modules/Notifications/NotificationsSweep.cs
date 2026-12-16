using Microsoft.EntityFrameworkCore;
using TecnmInventario.Api.Common.Audit;
using TecnmInventario.Api.Common.Domain;
using TecnmInventario.Api.Common.Notifications;
using TecnmInventario.Api.Common.Security;
using TecnmInventario.Api.Data;
using TecnmInventario.Api.Modules.Documents;
using TecnmInventario.Api.Modules.Maintenance;

namespace TecnmInventario.Api.Modules.Notifications;

/// <summary>
/// Avisos por tiempo (revisor horario): tickets/incidentes sin asignar, mantenimientos
/// vencidos, garantías por vencer y bajas sin acta; además oculta avisos leídos viejos.
/// Separado de NotificationsSweepService para poder probarlo sin temporizador.
/// </summary>
public sealed class NotificationsSweep
{
    public const int UnassignedHours = 4;
    public const int WarrantyDays = 30;
    public const int ActaDays = 7;
    public const int CleanupDays = 90;
    public const string SystemUsername = "system";
    private const int CleanupBatch = 200;

    private readonly TecnmInventarioDbContext _db;
    private readonly INotifier _notifier;
    private readonly NotificationRecipients _recipients;
    private readonly ILogger<NotificationsSweep> _logger;

    public NotificationsSweep(
        TecnmInventarioDbContext db,
        INotifier notifier,
        NotificationRecipients recipients,
        ILogger<NotificationsSweep> logger)
    {
        _db = db;
        _notifier = notifier;
        _recipients = recipients;
        _logger = logger;
    }

    public async Task<int> RunOnceAsync(DateTimeOffset now, CancellationToken ct)
    {
        var nowUtc = now.UtcDateTime;
        var created = 0;
        created += await SafeAsync("ticket.unassigned", () => TicketUnassignedAsync(nowUtc, ct));
        created += await SafeAsync("incident.unassigned", () => IncidentUnassignedAsync(nowUtc, ct));
        created += await SafeAsync("maintenance.overdue", () => MaintenanceOverdueAsync(nowUtc, ct));
        created += await SafeAsync("warranty.expiring", () => WarrantyExpiringAsync(nowUtc, ct));
        created += await SafeAsync("disposal.acta_pending", () => DisposalActaPendingAsync(nowUtc, ct));
        await SafeAsync("limpieza", () => CleanupAsync(nowUtc, ct));
        return created;
    }

    private async Task<int> SafeAsync(string rule, Func<Task<int>> action)
    {
        try
        {
            return await action();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Una regla rota no detiene a las demás.
            _logger.LogError(ex, "Falló la regla {Rule} del revisor de avisos.", rule);
            return 0;
        }
    }

    private async Task<int> TicketUnassignedAsync(DateTime nowUtc, CancellationToken ct)
    {
        var cutoff = nowUtc.AddHours(-UnassignedHours);
        var tickets = await _db.Tickets.AsNoTracking()
            .Where(t => t.AssignedTo == null && t.Status == TicketStatusCodes.Abierto && t.CreatedAt < cutoff)
            .OrderBy(t => t.CreatedAt)
            .Select(t => new { t.TicketId, t.Title })
            .ToListAsync(ct);

        var created = 0;
        foreach (var t in tickets)
        {
            var users = await _recipients.ForAsync(
                NotificationTypes.TicketUnassigned, new NotificationContext(null, TicketId: t.TicketId), ct);
            var added = await _notifier.AddForUsersAsync(
                users, NotificationTypes.TicketUnassigned,
                "Ticket sin asignar", t.Title, $"/tickets/{t.TicketId}",
                "ticket", t.TicketId, $"ticket:{t.TicketId}:unassigned", ct);
            if (added > 0)
            {
                await _notifier.NudgeAsync(users, ct);
                created += added;
            }
        }
        return created;
    }

    private async Task<int> IncidentUnassignedAsync(DateTime nowUtc, CancellationToken ct)
    {
        var cutoff = nowUtc.AddHours(-UnassignedHours);
        var openCodes = IncidentStatusCodes.Open.ToArray();
        var incidents = await _db.Incidents.AsNoTracking()
            .Where(i => i.AssignedTo == null && openCodes.Contains(i.IncidentStatus.Code) && i.ReportedAt < cutoff)
            .OrderBy(i => i.ReportedAt)
            .Select(i => new { i.IncidentId, i.Title })
            .ToListAsync(ct);

        var created = 0;
        foreach (var i in incidents)
        {
            var users = await _recipients.ForAsync(
                NotificationTypes.IncidentUnassigned,
                new NotificationContext(null, IncidentId: i.IncidentId), ct);
            var added = await _notifier.AddForUsersAsync(
                users, NotificationTypes.IncidentUnassigned,
                "Incidente sin asignar", i.Title, $"/incidents/{i.IncidentId}",
                "incident", i.IncidentId, $"incident:{i.IncidentId}:unassigned", ct);
            if (added > 0)
            {
                await _notifier.NudgeAsync(users, ct);
                created += added;
            }
        }
        return created;
    }

    private async Task<int> MaintenanceOverdueAsync(DateTime nowUtc, CancellationToken ct)
    {
        var records = await _db.MaintenanceRecords.AsNoTracking()
            .Where(m => m.Status == MaintenanceStatusCodes.Programado
                        && m.ScheduledAt != null && m.ScheduledAt < nowUtc)
            .OrderBy(m => m.ScheduledAt)
            .Select(m => new { m.MaintenanceRecordId, m.Description })
            .ToListAsync(ct);

        var created = 0;
        foreach (var m in records)
        {
            var users = await _recipients.ForAsync(
                NotificationTypes.MaintenanceOverdue,
                new NotificationContext(null, MaintenanceId: m.MaintenanceRecordId), ct);
            var added = await _notifier.AddForUsersAsync(
                users, NotificationTypes.MaintenanceOverdue,
                "Mantenimiento vencido",
                m.Description ?? $"Mantenimiento #{m.MaintenanceRecordId}",
                $"/maintenance/{m.MaintenanceRecordId}",
                "maintenance", m.MaintenanceRecordId, $"maintenance:{m.MaintenanceRecordId}:overdue", ct);
            if (added > 0)
            {
                await _notifier.NudgeAsync(users, ct);
                created += added;
            }
        }
        return created;
    }

    private async Task<int> WarrantyExpiringAsync(DateTime nowUtc, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(nowUtc);
        var limit = today.AddDays(WarrantyDays);
        var warranties = await _db.AssetWarranties.AsNoTracking()
            .Where(w => w.EndsOn != null && w.EndsOn >= today && w.EndsOn <= limit)
            .OrderBy(w => w.EndsOn)
            .Select(w => new { w.WarrantyId, w.AssetId, w.EndsOn, w.Asset.InventoryCode })
            .ToListAsync(ct);

        var users = await _recipients.ForAsync(
            NotificationTypes.WarrantyExpiring, new NotificationContext(null), ct);
        var created = 0;
        foreach (var w in warranties)
        {
            var added = await _notifier.AddForUsersAsync(
                users, NotificationTypes.WarrantyExpiring,
                "Garantía por vencer",
                $"{w.InventoryCode}: vence el {w.EndsOn:yyyy-MM-dd}.",
                $"/assets/{w.AssetId}",
                "warranty", w.WarrantyId, $"warranty:{w.WarrantyId}:expiring", ct);
            if (added > 0)
            {
                await _notifier.NudgeAsync(users, ct);
                created += added;
            }
        }
        return created;
    }

    private async Task<int> DisposalActaPendingAsync(DateTime nowUtc, CancellationToken ct)
    {
        var cutoff = nowUtc.AddDays(-ActaDays);
        var disposals = await _db.AssetDisposals.AsNoTracking()
            .Where(d => d.CreatedAt < cutoff
                        && !_db.Documents.Any(doc => doc.OwnerType == DocumentOwnerTypes.AssetDisposal
                                                     && doc.OwnerId == d.AssetDisposalId && !doc.IsDeleted))
            .OrderBy(d => d.CreatedAt)
            .Select(d => new { d.AssetDisposalId, d.Folio })
            .ToListAsync(ct);

        var users = await _recipients.ForAsync(
            NotificationTypes.DisposalActaPending, new NotificationContext(null), ct);
        var created = 0;
        foreach (var d in disposals)
        {
            var added = await _notifier.AddForUsersAsync(
                users, NotificationTypes.DisposalActaPending,
                "Acta de baja pendiente",
                $"La baja con folio {d.Folio} no tiene acta adjunta.",
                "/disposals",
                "disposal", d.AssetDisposalId, $"disposal:{d.AssetDisposalId}:acta", ct);
            if (added > 0)
            {
                await _notifier.NudgeAsync(users, ct);
                created += added;
            }
        }
        return created;
    }

    private async Task<int> CleanupAsync(DateTime nowUtc, CancellationToken ct)
    {
        var cutoff = nowUtc.AddDays(-CleanupDays);
        var ids = await _db.Notifications.AsNoTracking()
            .Where(n => n.ReadAt != null && n.ReadAt < cutoff)
            .OrderBy(n => n.NotificationId)
            .Select(n => n.NotificationId)
            .Take(CleanupBatch)
            .ToListAsync(ct);
        if (ids.Count == 0)
            return 0;

        var systemId = await _db.AppUsers.AsNoTracking()
            .Where(u => u.Username == SystemUsername)
            .Select(u => (long?)u.UserId)
            .FirstOrDefaultAsync(ct);

        await using var transaction = await _db.Database.BeginTransactionAsync(ct);
        var audit = new AuditLogService(_db, new SystemCurrentUser(systemId));
        foreach (var id in ids)
        {
            var notification = await _db.Notifications.FirstOrDefaultAsync(n => n.NotificationId == id, ct);
            if (notification is null || notification.ReadAt is null || notification.ReadAt >= cutoff)
                continue;

            notification.IsDeleted = true;
            notification.IsActive = false;
            notification.DeletedAt = nowUtc;
            notification.DeletedBy = systemId;
            notification.UpdatedAt = nowUtc;
            notification.UpdatedBy = systemId;
            await _db.SaveChangesAsync(ct);

            await audit.LogAsync(
                tableName: "notifications",
                recordId: notification.NotificationId,
                action: "DELETE",
                oldData: new { notification.NotificationId, notification.UserId, notification.ReadAt },
                newData: new { notification.IsDeleted, notification.DeletedAt, Reason = "Retención de avisos leídos" },
                ct);
        }
        await transaction.CommitAsync(ct);
        return 0;
    }

    private sealed class SystemCurrentUser(long? userId) : ICurrentUserService
    {
        public long? UserId => userId;
        public string? Username => SystemUsername;
        public string? RoleCode => null;
        public System.Net.IPAddress? IpAddress => null;
    }
}
