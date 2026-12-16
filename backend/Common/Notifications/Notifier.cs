using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TecnmInventario.Api.Common.Behaviors;
using TecnmInventario.Api.Common.Security;
using TecnmInventario.Api.Core.Entities;
using TecnmInventario.Api.Data;

namespace TecnmInventario.Api.Common.Notifications;

public sealed class Notifier : INotifier
{
    private const string SystemUsername = "system";
    private const string NoAccessLink = "/my-assets";

    // Pantallas de detalle que el portador de un equipo puede no tener permitidas.
    private static readonly (string Prefix, string Permission)[] LinkPermissions =
    [
        ("/assets/", "assets.view"),
        ("/incidents/", "incidents.view"),
        ("/maintenance/", "maintenance.view"),
    ];

    private readonly TecnmInventarioDbContext _context;
    private readonly NotificationRecipients _recipients;
    private readonly IHubContext<NotificationsHub> _hub;
    private readonly ITransactionHooks _hooks;
    private readonly ITransactionScopeFactory _transactions;
    private readonly ICurrentUserService _currentUser;
    private readonly ILogger<Notifier> _logger;

    public Notifier(
        TecnmInventarioDbContext context,
        NotificationRecipients recipients,
        IHubContext<NotificationsHub> hub,
        ITransactionHooks hooks,
        ITransactionScopeFactory transactions,
        ICurrentUserService currentUser,
        ILogger<Notifier> logger)
    {
        _context = context;
        _recipients = recipients;
        _hub = hub;
        _hooks = hooks;
        _transactions = transactions;
        _currentUser = currentUser;
        _logger = logger;
    }

    public async Task<IReadOnlyList<long>> AddAsync(
        string type, NotificationContext ctx, string title, string? body, string? link,
        CancellationToken ct, bool ownTransaction = false)
    {
        IReadOnlyList<long> userIds;
        try
        {
            userIds = await _recipients.ForAsync(type, ctx, ct);
        }
        catch (Exception ex)
        {
            // Un fallo al calcular destinatarios no rompe la operación de negocio.
            _logger.LogError(ex, "No se pudieron calcular los destinatarios del aviso {Type}.", type);
            return [];
        }

        if (userIds.Count == 0)
            return [];

        var actorId = ctx.ActorId ?? _currentUser.UserId;
        // La inserción va en la transacción del llamador: si falla, falla la operación
        // como cualquier otra escritura (sin catch, para que se revierta todo).
        var withAccess = await UsersWhoCanOpenAsync(userIds, link, ct);
        InsertRows(withAccess, type, title, body, link, null, null, null, actorId);
        InsertRows(userIds.Except(withAccess), type, title, body, NoAccessLink, null, null, null, actorId);
        await _context.SaveChangesAsync(ct);

        if (!ownTransaction && _transactions.HasActiveTransaction)
        {
            var recipients = userIds.ToArray();
            _hooks.OnCommit(() => NudgeAsync(recipients, CancellationToken.None));
        }

        return userIds;
    }

    public async Task NudgeAsync(IEnumerable<long> userIds, CancellationToken ct)
    {
        foreach (var userId in userIds.Distinct())
        {
            try
            {
                var unread = await _context.Notifications
                    .CountAsync(n => n.UserId == userId && n.ReadAt == null && !n.IsDeleted, ct);

                await _hub.Clients.Group(NotificationsHub.UserGroup(userId))
                    .SendAsync("unread", new { unread }, ct);
            }
            catch (Exception ex)
            {
                // El hub caído (o el cliente) nunca rompe la operación de negocio.
                _logger.LogWarning(ex, "No se pudo empujar el aviso al usuario {UserId}.", userId);
            }
        }
    }

    public async Task<int> AddForUsersAsync(
        IEnumerable<long> userIds, string type, string title, string? body, string? link,
        string? entityType, long? entityId, string? dedupeKey, CancellationToken ct)
    {
        var ids = userIds.Distinct().ToList();
        if (ids.Count == 0)
            return 0;

        var valid = await _context.AppUsers.AsNoTracking()
            .Where(u => ids.Contains(u.UserId) && !u.IsDeleted && u.Status == "activo" && u.Username != SystemUsername)
            .Select(u => u.UserId)
            .ToListAsync(ct);
        if (valid.Count == 0)
            return 0;

        var toAdd = valid;
        if (!string.IsNullOrWhiteSpace(dedupeKey))
        {
            var existing = await _context.Notifications.AsNoTracking()
                .Where(n => valid.Contains(n.UserId) && n.DedupeKey == dedupeKey && !n.IsDeleted)
                .Select(n => n.UserId)
                .ToListAsync(ct);
            // También lo que ya se agregó al contexto en esta misma pasada sin guardar.
            var pending = _context.Notifications.Local
                .Where(n => n.DedupeKey == dedupeKey && !n.IsDeleted)
                .Select(n => n.UserId)
                .ToList();
            var skip = existing.Concat(pending).ToHashSet();
            toAdd = valid.Where(id => !skip.Contains(id)).ToList();
        }

        if (toAdd.Count == 0)
            return 0;

        InsertRows(toAdd, type, title, body, link, entityType, entityId, dedupeKey, null);
        try
        {
            await _context.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Otro proceso insertó el mismo dedupe_key: se descartan los agregados de esta pasada.
            foreach (var entry in _context.ChangeTracker.Entries<Notification>()
                         .Where(e => e.State == EntityState.Added).ToList())
            {
                entry.State = EntityState.Detached;
            }
            return 0;
        }
        return toAdd.Count;
    }

    /// <summary>Recorta al largo de la columna sin partir un emoji (un surrogate suelto no se puede guardar).</summary>
    public static string Fit(string text, int max)
    {
        if (text.Length <= max)
            return text;
        var cut = char.IsHighSurrogate(text[max - 2]) ? max - 2 : max - 1;
        return text[..cut] + "…";
    }

    private async Task<IReadOnlyList<long>> UsersWhoCanOpenAsync(
        IReadOnlyList<long> userIds, string? link, CancellationToken ct)
    {
        var permission = LinkPermissions
            .FirstOrDefault(p => link?.StartsWith(p.Prefix, StringComparison.Ordinal) == true).Permission;
        if (permission is null)
            return userIds;

        return await _context.AppUsers.AsNoTracking()
            .Where(u => userIds.Contains(u.UserId)
                        && u.Role.Permissions.Any(p => !p.IsDeleted && p.Code == permission))
            .Select(u => u.UserId)
            .ToListAsync(ct);
    }

    private void InsertRows(
        IEnumerable<long> userIds, string type, string title, string? body, string? link,
        string? entityType, long? entityId, string? dedupeKey, long? createdBy)
    {
        var now = DateTime.UtcNow;
        foreach (var userId in userIds)
        {
            _context.Notifications.Add(new Notification
            {
                UserId = userId,
                Type = type,
                Title = Fit(title, 160),
                Body = body is null ? null : Fit(body, 500),
                Link = link,
                EntityType = entityType,
                EntityId = entityId,
                DedupeKey = dedupeKey,
                CreatedAt = now,
                UpdatedAt = now,
                CreatedBy = createdBy,
                UpdatedBy = createdBy,
                IsActive = true,
                IsDeleted = false,
                Version = 1
            });
        }
    }
}
