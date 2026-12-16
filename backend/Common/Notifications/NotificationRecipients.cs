using Microsoft.EntityFrameworkCore;
using TecnmInventario.Api.Common.Domain;
using TecnmInventario.Api.Data;

namespace TecnmInventario.Api.Common.Notifications;

/// <summary>Datos del evento que los destinatarios necesitan para resolver a quién avisar.</summary>
public sealed record NotificationContext(
    long? ActorId,
    long? TicketId = null,
    long? IncidentId = null,
    long? MaintenanceId = null,
    long? AssetId = null,
    long? VoucherId = null,
    long? CheckedById = null,
    bool InternalComment = false);

/// <summary>
/// Calcula los destinatarios de un aviso en el servidor, con los permisos reales
/// de role_permissions. Nunca avisa a la cuenta "system" ni al actor.
/// </summary>
public sealed class NotificationRecipients
{
    private const string SystemUsername = "system";
    private const string AdminRole = "ADMIN";
    private const string TicketsManagePermission = "tickets.manage";

    private readonly TecnmInventarioDbContext _db;

    public NotificationRecipients(TecnmInventarioDbContext db)
    {
        _db = db;
    }

    public async Task<IReadOnlyList<long>> ForAsync(string type, NotificationContext ctx, CancellationToken ct)
    {
        var raw = type switch
        {
            NotificationTypes.TicketCreated => await ActiveWithPermissionAsync(TicketsManagePermission, AdminRole, ctx.ActorId, ct),
            NotificationTypes.TicketAssigned => await TicketPartiesAsync(ctx, includeRequester: true, includeAssigned: true, includeRequesterOnly: false, ct),
            NotificationTypes.TicketCommented => await TicketPartiesAsync(ctx, includeRequester: !ctx.InternalComment, includeAssigned: true, includeRequesterOnly: false, ct),
            NotificationTypes.TicketResolved => await TicketPartiesAsync(ctx, includeRequester: true, includeAssigned: false, includeRequesterOnly: true, ct),
            NotificationTypes.TicketAutoclosed => await TicketPartiesAsync(ctx, includeRequester: true, includeAssigned: false, includeRequesterOnly: true, ct),
            NotificationTypes.TicketUnassigned => await ActiveRoleAsync(AdminRole, ctx.ActorId, ct),

            NotificationTypes.IncidentCreated => await HolderOnlyAsync(ctx, ct),
            NotificationTypes.IncidentAssigned => await IncidentAssignedAsync(ctx, ct),
            NotificationTypes.IncidentStatus => await HolderOnlyAsync(ctx, ct),
            NotificationTypes.IncidentResolved => await IncidentResolvedAsync(ctx, ct),
            NotificationTypes.IncidentUnassigned => await ActiveRoleAsync(AdminRole, ctx.ActorId, ct),

            NotificationTypes.MaintenanceScheduled => await MaintenanceScheduledAsync(ctx, ct),
            NotificationTypes.MaintenanceCompleted => await MaintenanceHolderAsync(ctx, ct),
            NotificationTypes.MaintenanceCancelled => await MaintenanceAssignedAsync(ctx, ct),
            NotificationTypes.MaintenanceOverdue => await MaintenanceOverdueAsync(ctx, ct),

            NotificationTypes.AssetAssigned => await AssetAssignedAsync(ctx, ct),
            NotificationTypes.AssetReturned => await AssetReturnedAsync(ctx, ct),

            NotificationTypes.VoucherPending => await VoucherPendingAsync(ctx, ct),
            NotificationTypes.VoucherSigned => await VoucherSignedAsync(ctx, ct),

            NotificationTypes.InventoryDifferences => ctx.CheckedById is { } checker ? [checker] : await ActiveRoleAsync(AdminRole, ctx.ActorId, ct),

            NotificationTypes.UserImported => await ActiveRoleAsync(AdminRole, ctx.ActorId, ct),
            NotificationTypes.UserRoleChanged => await ActiveRoleAsync(AdminRole, ctx.ActorId, ct),
            NotificationTypes.WarrantyExpiring => await ActiveRoleAsync(AdminRole, ctx.ActorId, ct),
            NotificationTypes.DisposalActaPending => await ActiveRoleAsync(AdminRole, ctx.ActorId, ct),

            _ => []
        };

        return await CleanAsync(raw, ctx.ActorId, ct);
    }

    private async Task<List<long>> ActiveBaseAsync(long? actorId, CancellationToken ct)
        => await BaseQuery(actorId).Select(u => u.UserId).ToListAsync(ct);

    private IQueryable<Core.Entities.AppUser> BaseQuery(long? actorId)
    {
        var query = _db.AppUsers.AsNoTracking()
            .Where(u => !u.IsDeleted && u.Status == "activo" && u.Username != SystemUsername && !u.Role.IsDeleted);
        if (actorId.HasValue)
            query = query.Where(u => u.UserId != actorId.Value);
        return query;
    }

    private async Task<List<long>> ActiveRoleAsync(string roleCode, long? actorId, CancellationToken ct)
        => await BaseQuery(actorId).Where(u => u.Role.Code == roleCode).Select(u => u.UserId).ToListAsync(ct);

    private async Task<List<long>> ActiveWithPermissionAsync(string permissionCode, string? excludeRoleCode, long? actorId, CancellationToken ct)
    {
        var query = BaseQuery(actorId)
            .Where(u => u.Role.Permissions.Any(p => !p.IsDeleted && p.Code == permissionCode));
        if (excludeRoleCode is not null)
            query = query.Where(u => u.Role.Code != excludeRoleCode);
        return await query.Select(u => u.UserId).Distinct().ToListAsync(ct);
    }

    private async Task<List<long>> CleanAsync(IEnumerable<long> raw, long? actorId, CancellationToken ct)
    {
        var ids = raw.Where(id => id > 0).Distinct().ToList();
        if (ids.Count == 0)
            return [];

        return await BaseQuery(actorId)
            .Where(u => ids.Contains(u.UserId))
            .Select(u => u.UserId)
            .ToListAsync(ct);
    }

    private async Task<List<long>> TicketPartiesAsync(
        NotificationContext ctx, bool includeRequester, bool includeAssigned, bool includeRequesterOnly, CancellationToken ct)
    {
        if (!ctx.TicketId.HasValue)
            return [];

        var ticket = await _db.Tickets.AsNoTracking()
            .Where(t => t.TicketId == ctx.TicketId.Value)
            .Select(t => new { t.RequesterId, t.AssignedTo })
            .FirstOrDefaultAsync(ct);
        if (ticket is null)
            return [];

        var ids = new List<long>();
        if (includeRequester)
            ids.Add(ticket.RequesterId);
        if (!includeRequesterOnly && includeAssigned && ticket.AssignedTo.HasValue)
            ids.Add(ticket.AssignedTo.Value);
        return ids;
    }

    private async Task<long?> HolderOfAssetAsync(long assetId, CancellationToken ct)
        => await _db.AssetAssignments.AsNoTracking()
            .Where(a => a.AssetId == assetId && a.ReturnedAt == null)
            .OrderByDescending(a => a.AssignedAt)
            .Select(a => (long?)a.AssignedTo)
            .FirstOrDefaultAsync(ct);

    private async Task<List<long>> HolderOnlyAsync(NotificationContext ctx, CancellationToken ct)
    {
        var assetId = ctx.AssetId;
        if (!assetId.HasValue && ctx.IncidentId.HasValue)
        {
            assetId = await _db.Incidents.AsNoTracking()
                .Where(i => i.IncidentId == ctx.IncidentId.Value)
                .Select(i => (long?)i.AssetId)
                .FirstOrDefaultAsync(ct);
        }

        if (!assetId.HasValue)
            return [];

        var holder = await HolderOfAssetAsync(assetId.Value, ct);
        return holder.HasValue ? [holder.Value] : [];
    }

    private async Task<List<long>> IncidentAssignedAsync(NotificationContext ctx, CancellationToken ct)
    {
        if (!ctx.IncidentId.HasValue)
            return [];
        var assigned = await _db.Incidents.AsNoTracking()
            .Where(i => i.IncidentId == ctx.IncidentId.Value)
            .Select(i => i.AssignedTo)
            .FirstOrDefaultAsync(ct);
        return assigned.HasValue ? [assigned.Value] : [];
    }

    private async Task<List<long>> IncidentResolvedAsync(NotificationContext ctx, CancellationToken ct)
    {
        if (!ctx.IncidentId.HasValue)
            return [];
        var incident = await _db.Incidents.AsNoTracking()
            .Where(i => i.IncidentId == ctx.IncidentId.Value)
            .Select(i => new { i.AssetId, i.AssignedTo })
            .FirstOrDefaultAsync(ct);
        if (incident is null)
            return [];

        var ids = new List<long>();
        var holder = await HolderOfAssetAsync(incident.AssetId, ct);
        if (holder.HasValue)
            ids.Add(holder.Value);
        if (incident.AssignedTo.HasValue)
            ids.Add(incident.AssignedTo.Value);
        return ids;
    }

    private async Task<(long AssetId, long? PerformedBy)> MaintenanceAsync(NotificationContext ctx, CancellationToken ct)
    {
        if (!ctx.MaintenanceId.HasValue)
            return (0, null);
        var m = await _db.MaintenanceRecords.AsNoTracking()
            .Where(x => x.MaintenanceRecordId == ctx.MaintenanceId.Value)
            .Select(x => new { x.AssetId, x.PerformedBy })
            .FirstOrDefaultAsync(ct);
        return m is null ? (0, null) : (m.AssetId, m.PerformedBy);
    }

    private async Task<List<long>> MaintenanceScheduledAsync(NotificationContext ctx, CancellationToken ct)
    {
        var (assetId, performedBy) = await MaintenanceAsync(ctx, ct);
        var ids = new List<long>();
        if (performedBy.HasValue)
            ids.Add(performedBy.Value);
        if (assetId > 0)
        {
            var holder = await HolderOfAssetAsync(assetId, ct);
            if (holder.HasValue)
                ids.Add(holder.Value);
        }
        return ids;
    }

    private async Task<List<long>> MaintenanceHolderAsync(NotificationContext ctx, CancellationToken ct)
    {
        var (assetId, _) = await MaintenanceAsync(ctx, ct);
        if (assetId == 0)
            return [];
        var holder = await HolderOfAssetAsync(assetId, ct);
        return holder.HasValue ? [holder.Value] : [];
    }

    private async Task<List<long>> MaintenanceAssignedAsync(NotificationContext ctx, CancellationToken ct)
    {
        var (_, performedBy) = await MaintenanceAsync(ctx, ct);
        return performedBy.HasValue ? [performedBy.Value] : [];
    }

    private async Task<List<long>> MaintenanceOverdueAsync(NotificationContext ctx, CancellationToken ct)
    {
        var (_, performedBy) = await MaintenanceAsync(ctx, ct);
        if (performedBy.HasValue)
            return [performedBy.Value];
        return await ActiveRoleAsync(AdminRole, ctx.ActorId, ct);
    }

    private async Task<List<long>> AssetAssignedAsync(NotificationContext ctx, CancellationToken ct)
    {
        if (!ctx.AssetId.HasValue)
            return [];
        var holder = await HolderOfAssetAsync(ctx.AssetId.Value, ct);
        return holder.HasValue ? [holder.Value] : [];
    }

    private async Task<List<long>> AssetReturnedAsync(NotificationContext ctx, CancellationToken ct)
    {
        if (!ctx.AssetId.HasValue)
            return [];
        var returnedBy = await _db.AssetAssignments.AsNoTracking()
            .Where(a => a.AssetId == ctx.AssetId.Value && a.ReturnedAt != null)
            .OrderByDescending(a => a.ReturnedAt)
            .ThenByDescending(a => a.AssetAssignmentId)
            .Select(a => (long?)a.AssignedTo)
            .FirstOrDefaultAsync(ct);
        return returnedBy.HasValue ? [returnedBy.Value] : [];
    }

    private async Task<List<long>> VoucherPendingAsync(NotificationContext ctx, CancellationToken ct)
    {
        if (!ctx.VoucherId.HasValue)
            return [];
        var assignee = await _db.CustodyVouchers.AsNoTracking()
            .Where(v => v.CustodyVoucherId == ctx.VoucherId.Value)
            .Select(v => (long?)v.AssetAssignment.AssignedTo)
            .FirstOrDefaultAsync(ct);
        return assignee.HasValue ? [assignee.Value] : [];
    }

    private async Task<List<long>> VoucherSignedAsync(NotificationContext ctx, CancellationToken ct)
    {
        if (!ctx.VoucherId.HasValue)
            return [];
        var voucher = await _db.CustodyVouchers.AsNoTracking()
            .Where(v => v.CustodyVoucherId == ctx.VoucherId.Value)
            .Select(v => new { v.CreatedBy, v.WitnessedBy })
            .FirstOrDefaultAsync(ct);
        if (voucher is null)
            return [];
        var ids = new List<long>();
        if (voucher.CreatedBy.HasValue)
            ids.Add(voucher.CreatedBy.Value);
        if (voucher.WitnessedBy.HasValue)
            ids.Add(voucher.WitnessedBy.Value);
        return ids;
    }
}
