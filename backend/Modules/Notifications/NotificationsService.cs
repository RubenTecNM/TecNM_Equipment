using Microsoft.EntityFrameworkCore;
using TecnmInventario.Api.Common.Audit;
using TecnmInventario.Api.Common.Behaviors;
using TecnmInventario.Api.Common.Security;
using TecnmInventario.Api.Data;

namespace TecnmInventario.Api.Modules.Notifications;

/// <summary>Avisos propios del usuario autenticado. Cada quien solo ve y marca los suyos.</summary>
public sealed class NotificationsService
{
    private const int MaxPageSize = 100;

    private readonly TecnmInventarioDbContext _context;
    private readonly ICurrentUserService _currentUser;
    private readonly IAuditLogService _auditLog;
    private readonly IValidationRunner _validation;
    private readonly ITransactionRunner _transactions;

    public NotificationsService(
        TecnmInventarioDbContext context,
        ICurrentUserService currentUser,
        IAuditLogService auditLog,
        IValidationRunner validation,
        ITransactionRunner transactions)
    {
        _context = context;
        _currentUser = currentUser;
        _auditLog = auditLog;
        _validation = validation;
        _transactions = transactions;
    }

    public async Task<GetNotificationsResponse> GetNotificationsAsync(GetNotificationsQuery query, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(query, cancellationToken);
        var userId = _currentUser.UserId ?? throw new UnauthorizedAccessException();

        var pageNumber = Math.Max(1, query.PageNumber);
        var pageSize = query.PageSize < 1 ? 20 : Math.Min(query.PageSize, MaxPageSize);

        var q = _context.Notifications.AsNoTracking()
            .Where(n => n.UserId == userId && !n.IsDeleted);

        if (!string.IsNullOrWhiteSpace(query.Type))
        {
            var type = query.Type.Trim();
            q = q.Where(n => n.Type == type);
        }

        if (query.Unread == true)
            q = q.Where(n => n.ReadAt == null);

        var total = await q.CountAsync(cancellationToken);
        var items = await q
            .OrderByDescending(n => n.CreatedAt)
            .ThenByDescending(n => n.NotificationId)
            .Skip((pageNumber - 1) * pageSize)
            .Take(pageSize)
            .Select(n => new NotificationItem(
                n.NotificationId, n.Type, n.Title, n.Body, n.Link, n.CreatedAt, n.ReadAt))
            .ToListAsync(cancellationToken);

        var groups = await _context.Notifications.AsNoTracking()
            .Where(n => n.UserId == userId && !n.IsDeleted && n.ReadAt == null)
            .GroupBy(n => n.Type)
            .Select(g => new { Type = g.Key, Unread = g.Count() })
            .OrderByDescending(g => g.Unread)
            .ThenBy(g => g.Type)
            .ToListAsync(cancellationToken);

        return new GetNotificationsResponse(
            items,
            pageNumber,
            pageSize,
            total,
            groups.Select(g => new NotificationGroup(g.Type, g.Unread)).ToList());
    }

    public async Task<UnreadCountResponse> GetUnreadCountAsync(GetUnreadCountQuery query, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(query, cancellationToken);
        var userId = _currentUser.UserId ?? throw new UnauthorizedAccessException();
        var unread = await _context.Notifications
            .CountAsync(n => n.UserId == userId && !n.IsDeleted && n.ReadAt == null, cancellationToken);
        return new UnreadCountResponse(unread);
    }

    public async Task<bool> MarkReadAsync(MarkNotificationReadCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        var userId = _currentUser.UserId ?? throw new UnauthorizedAccessException();

        return await _transactions.RunAsync(async () =>
        {
            // Aviso ajeno o inexistente: el controller responde 404 sin revelar cuál.
            var notification = await _context.Notifications
                .FirstOrDefaultAsync(n => n.NotificationId == command.NotificationId
                    && n.UserId == userId && !n.IsDeleted, cancellationToken);
            if (notification is null)
                return false;

            if (notification.ReadAt is not null)
                return true;

            var now = DateTime.UtcNow;
            notification.ReadAt = now;
            notification.UpdatedAt = now;
            notification.UpdatedBy = userId;

            await _context.SaveChangesAsync(cancellationToken);

            await _auditLog.LogAsync(
                tableName: "notifications",
                recordId: notification.NotificationId,
                action: "UPDATE",
                oldData: new { ReadAt = (DateTime?)null },
                newData: new { notification.ReadAt },
                cancellationToken);

            return true;
        }, cancellationToken);
    }

    public async Task<ReadAllResponse> ReadAllAsync(ReadAllNotificationsCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        var userId = _currentUser.UserId ?? throw new UnauthorizedAccessException();

        return await _transactions.RunAsync(async () =>
        {
            var q = _context.Notifications
                .Where(n => n.UserId == userId && !n.IsDeleted && n.ReadAt == null);

            if (!string.IsNullOrWhiteSpace(command.Type))
            {
                var type = command.Type.Trim();
                q = q.Where(n => n.Type == type);
            }

            var pending = await q.ToListAsync(cancellationToken);
            if (pending.Count == 0)
                return new ReadAllResponse(0);

            var now = DateTime.UtcNow;
            foreach (var notification in pending)
            {
                notification.ReadAt = now;
                notification.UpdatedAt = now;
                notification.UpdatedBy = userId;
            }

            await _context.SaveChangesAsync(cancellationToken);

            foreach (var notification in pending)
            {
                await _auditLog.LogAsync(
                    tableName: "notifications",
                    recordId: notification.NotificationId,
                    action: "UPDATE",
                    oldData: new { ReadAt = (DateTime?)null },
                    newData: new { notification.ReadAt },
                    cancellationToken);
            }

            return new ReadAllResponse(pending.Count);
        }, cancellationToken);
    }
}
