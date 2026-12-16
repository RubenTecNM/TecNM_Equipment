using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TecnmInventario.Api.Common.Audit;
using TecnmInventario.Api.Common.Authorization;
using TecnmInventario.Api.Common.Behaviors;
using TecnmInventario.Api.Common.Domain;
using TecnmInventario.Api.Common.Errors;
using TecnmInventario.Api.Common.Notifications;
using TecnmInventario.Api.Common.Pagination;
using TecnmInventario.Api.Common.Persistence;
using TecnmInventario.Api.Common.Security;
using TecnmInventario.Api.Core.Entities;
using TecnmInventario.Api.Data;
using TecnmInventario.Api.Modules.History;
using TecnmInventario.Api.Modules.Tickets;

namespace TecnmInventario.Api.Modules.Tickets;

public sealed class TicketsService
{
    private readonly TecnmInventarioDbContext _context;
    private readonly ICurrentUserService _currentUser;
    private readonly IAuditLogService _auditLog;
    private readonly TicketMail? _mail;
    private readonly IRolePermissionService _permissions;
    private readonly TicketOptions _options;
    private readonly IValidationRunner _validation;
    private readonly ITransactionRunner _transactions;
    private readonly INotifier? _notifier;

    public TicketsService(
        TecnmInventarioDbContext context,
        ICurrentUserService currentUser,
        IAuditLogService auditLog,
        TicketMail? mail,
        IRolePermissionService permissions,
        IOptions<TicketOptions> options,
        IValidationRunner validation,
        ITransactionRunner transactions,
        INotifier? notifier = null)
    {
        _context = context;
        _currentUser = currentUser;
        _auditLog = auditLog;
        _mail = mail;
        _permissions = permissions;
        _options = options.Value;
        _validation = validation;
        _transactions = transactions;
        _notifier = notifier;
    }

    private const int MaxEvents = 100;

    private static string Preview(string text, int max = 120)
        => Notifier.Fit(text, max);

    
    public async Task<AddTicketCommentResponse> AddTicketCommentAsync(
        AddTicketCommentCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        return await _transactions.RunAsync<AddTicketCommentResponse>(async () =>
        {
            var userId = _currentUser.UserId ?? throw new UnauthorizedAccessException();
            var isManager = await TicketAccess.IsManagerAsync(_permissions, _currentUser, cancellationToken);
            var ticket = await TicketAccess.GetVisibleAsync(_context, command.TicketId, userId, isManager, cancellationToken);

            if (command.IsInternal && !isManager)
                throw new ForbiddenAccessException("Solo el personal de soporte puede dejar notas internas.");

            if (TicketStatusCodes.Terminal.Contains(ticket.Status))
                throw new BusinessRuleViolationException("No se puede comentar un ticket cerrado o cancelado.");

            // El solicitante respondió lo que se le pidió: vuelve a la cola del técnico.
            var previousStatus = ticket.Status;
            var reactivate = ticket.RequesterId == userId
                && !command.IsInternal
                && ticket.Status == TicketStatusCodes.EsperandoUsuario;

            var comment = new TicketComment
            {
                TicketId = ticket.TicketId,
                AuthorId = userId,
                Body = command.Body.Trim(),
                IsInternal = command.IsInternal,
                CreatedAt = DateTime.UtcNow
            };
            _context.TicketComments.Add(comment);

            if (reactivate)
            {
                ticket.Status = TicketStatusCodes.EnAtencion;
                ticket.UpdatedBy = userId;
            }

            await _context.SaveChangesAsync(cancellationToken);
            if (reactivate)
                await _context.Entry(ticket).ReloadAsync(cancellationToken);

            await _auditLog.LogAsync(
                tableName: "ticket_comments",
                recordId: comment.TicketCommentId,
                action: "INSERT",
                oldData: null,
                newData: new { comment.TicketCommentId, comment.TicketId, comment.AuthorId, comment.IsInternal },
                cancellationToken);

            if (reactivate)
            {
                await _auditLog.LogAsync(
                    tableName: "tickets",
                    recordId: ticket.TicketId,
                    action: "UPDATE",
                    oldData: new { Status = previousStatus },
                    newData: new { ticket.Status, Reason = "Respuesta del solicitante" },
                    cancellationToken);
            }

            if (_mail is not null && !comment.IsInternal)
                await _mail.ToRequesterAsync(ticket, userId, "Nuevo comentario en tu ticket", comment.Body, cancellationToken);

            if (_notifier is not null)
            await _notifier.AddAsync(
                NotificationTypes.TicketCommented,
                new NotificationContext(userId, TicketId: ticket.TicketId, InternalComment: comment.IsInternal),
                "Nuevo comentario en el ticket",
                Preview($"{ticket.Title}: {comment.Body.Trim()}"),
                $"/tickets/{ticket.TicketId}",
                cancellationToken);

            return new AddTicketCommentResponse(
                comment.TicketCommentId, ticket.TicketId, comment.IsInternal, comment.CreatedAt,
                ticket.Status, ticket.Version);
    
        }, cancellationToken);
    }

    
    public async Task<AssignTicketResponse> AssignTicketAsync(
        AssignTicketCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        return await _transactions.RunAsync<AssignTicketResponse>(async () =>
        {
            var userId = _currentUser.UserId ?? throw new UnauthorizedAccessException();

            // El endpoint ya exige tickets.manage: el técnico ve cualquier ticket.
            var ticket = await TicketAccess.GetVisibleAsync(_context, command.TicketId, userId, isManager: true, cancellationToken);

            if (!TicketStatusCodes.Open.Contains(ticket.Status))
                throw new BusinessRuleViolationException(
                    "Solo se pueden asignar tickets abiertos, en atención o esperando al usuario.");

            if (ticket.AssignedTo == command.AssignedToUserId)
                throw new BusinessRuleViolationException("El ticket ya está asignado a ese técnico.");

            // Mensaje único para "no existe" e "inactivo": no revela qué usuarios existen.
            var technician = await _context.AppUsers
                .Where(u => u.UserId == command.AssignedToUserId && !u.IsDeleted && u.Status == "activo")
                .Select(u => new { u.UserId, u.Username, RoleCode = u.Role.Code })
                .FirstOrDefaultAsync(cancellationToken)
                ?? throw new BusinessRuleViolationException(
                    "El técnico especificado no existe o no está activo.");

            if (!await _permissions.UserHasPermissionAsync(technician.UserId, technician.RoleCode, TicketAccess.ManagePermission, cancellationToken))
                throw new BusinessRuleViolationException(
                    "El usuario especificado no tiene permisos para atender tickets.");

            var previous = new { ticket.AssignedTo, ticket.Status };

            _context.Entry(ticket).Property(t => t.Version).OriginalValue = command.ExpectedVersion;
            ticket.AssignedTo = technician.UserId;
            ticket.UpdatedBy = userId;
            if (ticket.Status == TicketStatusCodes.Abierto)
                ticket.Status = TicketStatusCodes.EnAtencion;

            await _context.SaveChangesAsync(cancellationToken);
            await _context.Entry(ticket).ReloadAsync(cancellationToken);

            await _auditLog.LogAsync(
                tableName: "tickets",
                recordId: ticket.TicketId,
                action: "UPDATE",
                oldData: previous,
                newData: new { ticket.AssignedTo, AssignedToUsername = technician.Username, ticket.Status },
                cancellationToken);

            if (_notifier is not null)
            await _notifier.AddAsync(
                NotificationTypes.TicketAssigned,
                new NotificationContext(userId, TicketId: ticket.TicketId),
                "Ticket asignado",
                $"{Preview(ticket.Title)} — {technician.Username}",
                $"/tickets/{ticket.TicketId}",
                cancellationToken);

            return new AssignTicketResponse(
                ticket.TicketId, technician.UserId, technician.Username, ticket.Status, ticket.Version);
    
        }, cancellationToken);
    }

    
    public async Task<CreateTicketResponse> CreateTicketAsync(
        CreateTicketCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        return await _transactions.RunAsync<CreateTicketResponse>(async () =>
        {
            var userId = _currentUser.UserId ?? throw new UnauthorizedAccessException();

            var categoryExists = await _context.TicketCategories
                .AnyAsync(c => c.TicketCategoryId == command.CategoryId && !c.IsDeleted, cancellationToken);
            if (!categoryExists)
                throw new BusinessRuleViolationException("El tipo de ticket especificado no existe.");

            // Sin prioridad explícita: MEDIA. El técnico la corrige si hace falta.
            var priority = await _context.IncidentPriorities
                .Where(p => !p.IsDeleted && (command.PriorityId.HasValue
                    ? p.IncidentPriorityId == command.PriorityId.Value
                    : p.Code == IncidentPriorityCodes.Media))
                .Select(p => new { p.IncidentPriorityId, p.Code })
                .FirstOrDefaultAsync(cancellationToken)
                ?? throw new BusinessRuleViolationException("La prioridad especificada no existe.");

            if (command.AssetId.HasValue)
            {
                // Regla 19: lock del activo antes de comprobar su estado, para que una baja concurrente no se cuele.
                await AssetRowLock.LockForCheckAsync(_context, command.AssetId.Value, cancellationToken);

                var assetStatus = await _context.Assets
                    .Where(a => a.AssetId == command.AssetId.Value && !a.IsDeleted)
                    .Select(a => a.AssetStatus.Code)
                    .FirstOrDefaultAsync(cancellationToken)
                    ?? throw new BusinessRuleViolationException("El activo especificado no existe.");

                if (assetStatus == AssetStatusCodes.DadoDeBaja)
                    throw new BusinessRuleViolationException(
                        "No se puede levantar un ticket sobre un activo dado de baja.");

                // Quien no ve el inventario (usuario general) solo puede ligar sus propios equipos.
                var canSeeAll = _currentUser.RoleCode is { } role
                    && await _permissions.UserHasPermissionAsync(_currentUser.UserId, role, "assets.view", cancellationToken);
                if (!canSeeAll && !await _context.AssetAssignments.AnyAsync(a =>
                        a.AssetId == command.AssetId.Value && a.AssignedTo == userId && a.ReturnedAt == null, cancellationToken))
                    throw new BusinessRuleViolationException("Solo puedes reportar equipos que tienes asignados.");
            }

            if (command.LocationId.HasValue)
            {
                var locationExists = await _context.Locations
                    .AnyAsync(l => l.LocationId == command.LocationId.Value && !l.IsDeleted, cancellationToken);
                if (!locationExists)
                    throw new BusinessRuleViolationException("La ubicación especificada no existe.");
            }

            // Duplicados y exceso (TicketGuard): después del lock del activo (regla 19), serializado por solicitante.
            await TicketGuard.LockRequesterAsync(_context, userId, cancellationToken);
            if (await TicketGuard.FindDuplicateAsync(_context, userId, command.CategoryId, command.AssetId, command.Title, cancellationToken) is { } duplicate)
                throw new ConflictException(TicketGuard.DuplicateMessage(duplicate));
            if (_options.MaxPerUserPerDay > 0
                && await TicketGuard.CreatedLastDayAsync(_context, userId, DateTime.UtcNow, cancellationToken) >= _options.MaxPerUserPerDay
                && !await TicketAccess.IsManagerAsync(_permissions, _currentUser, cancellationToken))
                throw new TooManyRequestsException(TimeSpan.FromHours(1), TicketGuard.LimitMessage);

            // TransactionRunner confirma ticket + audit_log juntos. El ticket no toca el estado del activo.

            var ticket = new Ticket
            {
                RequesterId = userId,
                TicketCategoryId = command.CategoryId,
                IncidentPriorityId = priority.IncidentPriorityId,
                Status = TicketStatusCodes.Abierto,
                AssetId = command.AssetId,
                LocationId = command.LocationId,
                Title = command.Title.Trim(),
                Description = string.IsNullOrWhiteSpace(command.Description) ? null : command.Description.Trim(),
                CreatedBy = userId,
                UpdatedBy = userId,
                // Explícito (no solo el default de la BD): TicketGuard cuenta por fecha de alta.
                CreatedAt = DateTime.UtcNow,
                Version = 1
            };

            _context.Tickets.Add(ticket);
            await _context.SaveChangesAsync(cancellationToken);
            await _context.Entry(ticket).ReloadAsync(cancellationToken);

            await _auditLog.LogAsync(
                tableName: "tickets",
                recordId: ticket.TicketId,
                action: "INSERT",
                oldData: null,
                newData: new
                {
                    ticket.TicketId,
                    ticket.RequesterId,
                    ticket.TicketCategoryId,
                    Priority = priority.Code,
                    ticket.Status,
                    ticket.AssetId,
                    ticket.LocationId,
                    ticket.Title
                },
                cancellationToken);

            if (_mail is not null)
                await _mail.NewTicketAsync(ticket, _currentUser.Username ?? "Alguien", cancellationToken);

            if (_notifier is not null)
            await _notifier.AddAsync(
                NotificationTypes.TicketCreated,
                new NotificationContext(userId, TicketId: ticket.TicketId),
                "Nuevo ticket sin asignar",
                Preview(ticket.Title),
                $"/tickets/{ticket.TicketId}",
                cancellationToken);

            return new CreateTicketResponse(
                ticket.TicketId, ticket.Status, priority.Code, ticket.CreatedAt, ticket.Version);
    
        }, cancellationToken);
    }

    
    public async Task<GetTicketByIdResponse> GetTicketByIdAsync(
        GetTicketByIdQuery query, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(query, cancellationToken);
        var userId = _currentUser.UserId ?? throw new UnauthorizedAccessException();
        var isManager = await TicketAccess.IsManagerAsync(_permissions, _currentUser, cancellationToken);

        // Historial (regla 20): IgnoreQueryFilters para que un solicitante borrado
        // lógicamente (FK requerida) no oculte el ticket. Quita el filtro de toda la
        // consulta: técnico, activo, ubicación e incidente borrados se muestran como
        // dato histórico. Ticket no tiene is_deleted.
        var ticket = await _context.Tickets.AsNoTracking()
            .IgnoreQueryFilters(["SoftDelete"])
            .Where(t => t.TicketId == query.TicketId && (isManager || t.RequesterId == userId))
            .Select(t => new
            {
                t.TicketId,
                t.Title,
                t.Description,
                t.Resolution,
                t.TicketCategoryId,
                CategoryCode = t.TicketCategory.Code,
                CategoryName = t.TicketCategory.Name,
                t.IncidentPriorityId,
                PriorityCode = t.IncidentPriority.Code,
                PriorityName = t.IncidentPriority.Name,
                t.Status,
                t.RequesterId,
                RequesterUsername = t.Requester.Username,
                RequesterName = t.Requester.FirstName + " " + t.Requester.LastName,
                t.AssignedTo,
                AssignedToUsername = t.AssignedToNavigation != null ? t.AssignedToNavigation.Username : null,
                AssignedToName = t.AssignedToNavigation != null
                    ? t.AssignedToNavigation.FirstName + " " + t.AssignedToNavigation.LastName
                    : null,
                t.AssetId,
                AssetInventoryCode = t.Asset != null ? t.Asset.InventoryCode : null,
                t.LocationId,
                LocationName = t.Location != null ? t.Location.Name : null,
                t.IncidentId,
                IncidentStatusCode = t.Incident != null ? t.Incident.IncidentStatus.Code : null,
                IncidentStatusName = t.Incident != null ? t.Incident.IncidentStatus.Name : null,
                t.CreatedAt,
                t.UpdatedAt,
                t.ResolvedAt,
                t.ClosedAt,
                t.Version
            })
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new KeyNotFoundException(TicketAccess.NotFoundMessage);

        // Las notas internas nunca salen del servidor hacia quien no atiende tickets.
        // Un comentario de un autor borrado lógicamente sigue apareciendo (historial).
        // TicketComment no tiene is_deleted; Author es su única navegación.
        var comments = await _context.TicketComments.AsNoTracking()
            .IgnoreQueryFilters(["SoftDelete"])
            .Where(c => c.TicketId == ticket.TicketId && (isManager || !c.IsInternal))
            .OrderBy(c => c.CreatedAt)
            .ThenBy(c => c.TicketCommentId)
            .Select(c => new TicketCommentItem(
                c.TicketCommentId,
                c.AuthorId,
                c.Author.Username,
                c.Author.FirstName + " " + c.Author.LastName,
                c.Body,
                c.IsInternal,
                c.CreatedAt))
            .ToListAsync(cancellationToken);

        DateTime? autoCloseAt = ticket.Status == TicketStatusCodes.Resuelto && ticket.ResolvedAt.HasValue
            ? ticket.ResolvedAt.Value.AddDays(_options.AutoCloseDays)
            : null;

        return new GetTicketByIdResponse(
            ticket.TicketId, ticket.Title, ticket.Description, ticket.Resolution,
            ticket.TicketCategoryId, ticket.CategoryCode, ticket.CategoryName,
            ticket.IncidentPriorityId, ticket.PriorityCode, ticket.PriorityName,
            ticket.Status,
            ticket.RequesterId, ticket.RequesterUsername, ticket.RequesterName,
            ticket.AssignedTo, ticket.AssignedToUsername, ticket.AssignedToName,
            ticket.AssetId, ticket.AssetInventoryCode,
            ticket.LocationId, ticket.LocationName,
            ticket.IncidentId, ticket.IncidentStatusCode, ticket.IncidentStatusName,
            ticket.CreatedAt, ticket.UpdatedAt, ticket.ResolvedAt, ticket.ClosedAt,
            autoCloseAt, isManager, comments, ticket.Version);
    
    }

    
    public async Task<GetTicketStatsResponse> GetTicketStatsAsync(
        GetTicketStatsQuery query, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(query, cancellationToken);
        var userId = _currentUser.UserId ?? throw new UnauthorizedAccessException();
        var tickets = _context.Tickets.AsNoTracking();
        if (!await TicketAccess.IsManagerAsync(_permissions, _currentUser, cancellationToken))
            tickets = tickets.Where(t => t.RequesterId == userId);

        var (from, to) = (query.From, query.To);
        var open = TicketStatusCodes.Open.ToArray();
        var created = tickets.Where(t => t.CreatedAt >= from && t.CreatedAt < to);
        var resolved = tickets.Where(t => t.ResolvedAt >= from && t.ResolvedAt < to);

        // Restas de fecha en memoria: igual en PostgreSQL y en las pruebas.
        var hours = (await resolved.Select(t => new { t.CreatedAt, ResolvedAt = t.ResolvedAt!.Value }).ToListAsync(cancellationToken))
            .Select(t => (t.ResolvedAt - t.CreatedAt).TotalHours).ToList();
        return new GetTicketStatsResponse(
            from,
            to,
            await created.CountAsync(cancellationToken),
            hours.Count,
            await tickets.CountAsync(t => t.ClosedAt >= from && t.ClosedAt < to, cancellationToken),
            await tickets.CountAsync(t => t.Status == TicketStatusCodes.Cancelado && t.UpdatedAt >= from && t.UpdatedAt < to, cancellationToken),
            await created.CountAsync(t => open.Contains(t.Status), cancellationToken),
            hours.Count == 0 ? null : Math.Round(hours.Average(), 1),
            await tickets.CountAsync(t => open.Contains(t.Status), cancellationToken),
            await created.GroupBy(t => t.IncidentPriority.Code).Select(g => new CodeCount(g.Key, g.Count())).ToListAsync(cancellationToken),
            await created.GroupBy(t => t.TicketCategory.Code).Select(g => new CodeCount(g.Key, g.Count())).ToListAsync(cancellationToken));
    
    }

    
    public async Task<IReadOnlyList<ActivityEvent>> GetTicketTimelineAsync(
        GetTicketTimelineQuery query, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(query, cancellationToken);
        var userId = _currentUser.UserId ?? throw new UnauthorizedAccessException();
        var isManager = await TicketAccess.IsManagerAsync(_permissions, _currentUser, cancellationToken);
        await TicketAccess.GetVisibleAsync(_context, query.TicketId, userId, isManager, cancellationToken);

        var rows = await _context.AuditLogs.AsNoTracking()
            .Where(l => l.TableName == "tickets" && l.RecordId == query.TicketId)
            .OrderByDescending(l => l.AuditLogId)
            .Take(MaxEvents)
            .Select(l => new
            {
                Row = l,
                By = l.PerformedByNavigation != null ? l.PerformedByNavigation.FirstName + " " + l.PerformedByNavigation.LastName : null,
            })
            .ToListAsync(cancellationToken);

        return rows.OrderBy(r => r.Row.AuditLogId).Select(r => ActivityEvents.From(r.Row, r.By)).ToList();
    
    }

    
    public async Task<GetTicketWorkloadResponse> GetTicketWorkloadAsync(
        GetTicketWorkloadQuery query, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(query, cancellationToken);
        // La carga de otros es información de gestión: solo quien administra tickets.
        if (!await TicketAccess.IsManagerAsync(_permissions, _currentUser, cancellationToken))
            throw new ForbiddenAccessException("No tienes permiso para ver la carga de trabajo.");

        var openTickets = TicketStatusCodes.Open.ToArray();
        var openIncidents = IncidentStatusCodes.Open.ToArray();

        var tickets = await _context.Tickets.AsNoTracking()
            .Where(t => openTickets.Contains(t.Status))
            .GroupBy(t => t.AssignedTo)
            .Select(g => new
            {
                UserId = g.Key,
                Count = g.Count(),
                Critical = g.Count(t => t.IncidentPriority.Code == IncidentPriorityCodes.Critica),
                Oldest = g.Min(t => t.CreatedAt),
            })
            .ToListAsync(cancellationToken);

        var incidents = await _context.Incidents.AsNoTracking()
            .Where(i => !i.IsDeleted && openIncidents.Contains(i.IncidentStatus.Code))
            .GroupBy(i => i.AssignedTo)
            .Select(g => new { UserId = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);

        var ids = tickets.Select(t => t.UserId).Concat(incidents.Select(i => i.UserId)).OfType<long>().Distinct().ToList();
        var users = await _context.AppUsers.AsNoTracking()
            .Where(u => ids.Contains(u.UserId))
            .Select(u => new { u.UserId, u.Username, FullName = u.FirstName + " " + u.LastName })
            .ToListAsync(cancellationToken);

        var assignees = users.Select(u =>
            {
                var t = tickets.FirstOrDefault(x => x.UserId == u.UserId);
                return new AssigneeWorkload(u.Username, u.FullName, t?.Count ?? 0, t?.Critical ?? 0,
                    incidents.FirstOrDefault(x => x.UserId == u.UserId)?.Count ?? 0, t?.Oldest);
            })
            .OrderByDescending(a => a.OpenTickets + a.OpenIncidents)
            .ThenBy(a => a.Username)
            .ToList();

        return new GetTicketWorkloadResponse(assignees,
            tickets.FirstOrDefault(t => t.UserId is null)?.Count ?? 0,
            incidents.FirstOrDefault(i => i.UserId is null)?.Count ?? 0);
    
    }

    
    public async Task<PagedResult<GetTicketsResponse>> GetTicketsAsync(
        GetTicketsQuery query, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(query, cancellationToken);
        var userId = _currentUser.UserId ?? throw new UnauthorizedAccessException();
        var isManager = await TicketAccess.IsManagerAsync(_permissions, _currentUser, cancellationToken);

        // Historial (regla 20): Ticket.Requester es una FK requerida hacia AppUser;
        // con el filtro "SoftDelete" un solicitante borrado lógicamente haría
        // desaparecer el ticket entero (INNER JOIN). IgnoreQueryFilters quita el
        // filtro de TODA la consulta: Ticket no tiene is_deleted, y las navegaciones
        // opcionales (técnico asignado, activo) se muestran como dato histórico aunque
        // estén borradas, igual que en GetIncidentById.
        var tickets = _context.Tickets.AsNoTracking().IgnoreQueryFilters(["SoftDelete"]);

        // Sin tickets.manage: solo los propios, lo pida o no el cliente.
        if (!isManager)
            tickets = tickets.Where(t => t.RequesterId == userId);

        if (!string.IsNullOrWhiteSpace(query.Status))
        {
            var status = query.Status.Trim().ToUpperInvariant();
            tickets = tickets.Where(t => t.Status == status);
        }

        if (query.OnlyOpen == true)
        {
            var openCodes = TicketStatusCodes.Open.ToArray();
            tickets = tickets.Where(t => openCodes.Contains(t.Status));
        }

        if (query.CategoryId.HasValue)
        {
            var categoryId = query.CategoryId.Value;
            tickets = tickets.Where(t => t.TicketCategoryId == categoryId);
        }

        if (!string.IsNullOrWhiteSpace(query.PriorityCode))
        {
            var priorityCode = query.PriorityCode.Trim().ToUpperInvariant();
            tickets = tickets.Where(t => t.IncidentPriority.Code == priorityCode);
        }

        if (query.AssignedTo.HasValue)
        {
            var assignedTo = query.AssignedTo.Value;
            tickets = tickets.Where(t => t.AssignedTo == assignedTo);
        }

        if (query.Unassigned == true)
            tickets = tickets.Where(t => t.AssignedTo == null);

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var term = query.Search.Trim().ToLower();
            tickets = tickets.Where(t => t.Title.ToLower().Contains(term));
        }

        if (query.CreatedFrom.HasValue)
        {
            var from = query.CreatedFrom.Value;
            tickets = tickets.Where(t => t.CreatedAt >= from);
        }

        var totalCount = await tickets.CountAsync(cancellationToken);

        // Bandeja de pendientes: lo urgente arriba y, a igual prioridad, lo más viejo primero.
        // Historial (sin onlyOpen): lo más reciente primero.
        var ordered = query.OnlyOpen == true
            ? tickets
                .OrderBy(t => t.IncidentPriority.Code == IncidentPriorityCodes.Critica ? 0
                    : t.IncidentPriority.Code == IncidentPriorityCodes.Alta ? 1
                    : t.IncidentPriority.Code == IncidentPriorityCodes.Media ? 2
                    : 3)
                .ThenBy(t => t.CreatedAt)
                .ThenBy(t => t.TicketId)
            : tickets
                .OrderByDescending(t => t.CreatedAt)
                .ThenByDescending(t => t.TicketId);

        var items = await ordered
            .Skip((query.PageNumber - 1) * query.PageSize)
            .Take(query.PageSize)
            .Select(t => new GetTicketsResponse(
                t.TicketId,
                t.Title,
                t.TicketCategory.Code,
                t.TicketCategory.Name,
                t.IncidentPriority.Code,
                t.IncidentPriority.Name,
                t.Status,
                t.Requester.Username,
                t.Requester.FirstName + " " + t.Requester.LastName,
                t.AssignedToNavigation != null ? t.AssignedToNavigation.Username : null,
                t.Asset != null ? t.Asset.InventoryCode : null,
                t.IncidentId,
                t.CreatedAt,
                t.UpdatedAt,
                t.Version))
            .ToListAsync(cancellationToken);

        return new PagedResult<GetTicketsResponse>(items, query.PageNumber, query.PageSize, totalCount);
    
    }

    
    public async Task<LinkTicketIncidentResponse> LinkTicketIncidentAsync(
        LinkTicketIncidentCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        return await _transactions.RunAsync<LinkTicketIncidentResponse>(async () =>
        {
            var userId = _currentUser.UserId ?? throw new UnauthorizedAccessException();
            var ticket = await TicketAccess.GetVisibleAsync(_context, command.TicketId, userId, isManager: true, cancellationToken);

            if (TicketStatusCodes.Terminal.Contains(ticket.Status))
                throw new BusinessRuleViolationException("No se puede vincular un incidente a un ticket cerrado o cancelado.");

            if (ticket.IncidentId == command.IncidentId)
                throw new BusinessRuleViolationException("El ticket ya está vinculado a ese incidente.");

            var incident = await _context.Incidents
                .Where(i => i.IncidentId == command.IncidentId)
                .Select(i => new { i.IncidentId, i.AssetId })
                .FirstOrDefaultAsync(cancellationToken)
                ?? throw new BusinessRuleViolationException("El incidente especificado no existe.");

            if (ticket.AssetId.HasValue && ticket.AssetId != incident.AssetId)
                throw new BusinessRuleViolationException(
                    "El incidente pertenece a un activo distinto al del ticket.");

            var previous = new { ticket.IncidentId, ticket.AssetId };

            _context.Entry(ticket).Property(t => t.Version).OriginalValue = command.ExpectedVersion;
            ticket.IncidentId = incident.IncidentId;
            // Ticket sin activo (p. ej. "mi compu no prende"): toma el del incidente.
            ticket.AssetId ??= incident.AssetId;
            ticket.UpdatedBy = userId;

            await _context.SaveChangesAsync(cancellationToken);
            await _context.Entry(ticket).ReloadAsync(cancellationToken);

            await _auditLog.LogAsync(
                tableName: "tickets",
                recordId: ticket.TicketId,
                action: "UPDATE",
                oldData: previous,
                newData: new { ticket.IncidentId, ticket.AssetId },
                cancellationToken);

            return new LinkTicketIncidentResponse(ticket.TicketId, incident.IncidentId, incident.AssetId, ticket.Version);
    
        }, cancellationToken);
    }

    
    public async Task<ResolveTicketResponse> ResolveTicketAsync(
        ResolveTicketCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        return await _transactions.RunAsync<ResolveTicketResponse>(async () =>
        {
            var userId = _currentUser.UserId ?? throw new UnauthorizedAccessException();
            var ticket = await TicketAccess.GetVisibleAsync(_context, command.TicketId, userId, isManager: true, cancellationToken);

            if (!TicketStatusCodes.Open.Contains(ticket.Status))
                throw new BusinessRuleViolationException("Solo se puede resolver un ticket pendiente de atención.");

            var previous = new { ticket.Status, ticket.AssignedTo };
            var now = DateTime.UtcNow;

            _context.Entry(ticket).Property(t => t.Version).OriginalValue = command.ExpectedVersion;
            ticket.Status = TicketStatusCodes.Resuelto;
            ticket.Resolution = command.Resolution.Trim();
            ticket.ResolvedAt = now;
            ticket.UpdatedBy = userId;
            // Resuelto sin asignar (solución rápida): queda a nombre de quien lo resolvió.
            ticket.AssignedTo ??= userId;

            await _context.SaveChangesAsync(cancellationToken);
            await _context.Entry(ticket).ReloadAsync(cancellationToken);

            await _auditLog.LogAsync(
                tableName: "tickets",
                recordId: ticket.TicketId,
                action: "UPDATE",
                oldData: previous,
                newData: new { ticket.Status, ticket.AssignedTo, ticket.Resolution, ticket.ResolvedAt },
                cancellationToken);

            if (_mail is not null)
                await _mail.ToRequesterAsync(ticket, userId, "Tu ticket quedó resuelto",
                    $"Solución: {ticket.Resolution}\n\nEntra a confirmar si quedó bien o a reabrirlo; si no respondes en {_options.AutoCloseDays} días se cierra solo.",
                    cancellationToken);

            if (_notifier is not null)
            await _notifier.AddAsync(
                NotificationTypes.TicketResolved,
                new NotificationContext(userId, TicketId: ticket.TicketId),
                "Tu ticket quedó resuelto",
                Preview(ticket.Title),
                $"/tickets/{ticket.TicketId}",
                cancellationToken);

            return new ResolveTicketResponse(
                ticket.TicketId, ticket.Status, now, now.AddDays(_options.AutoCloseDays), ticket.Version);
    
        }, cancellationToken);
    }

    
    public async Task<UpdateTicketPriorityResponse> UpdateTicketPriorityAsync(
        UpdateTicketPriorityCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        return await _transactions.RunAsync<UpdateTicketPriorityResponse>(async () =>
        {
            var userId = _currentUser.UserId ?? throw new UnauthorizedAccessException();
            var ticket = await TicketAccess.GetVisibleAsync(_context, command.TicketId, userId, isManager: true, cancellationToken);

            if (TicketStatusCodes.Terminal.Contains(ticket.Status))
                throw new BusinessRuleViolationException("No se puede cambiar la prioridad de un ticket cerrado o cancelado.");

            var priorities = await _context.IncidentPriorities
                .Where(p => !p.IsDeleted
                    && (p.IncidentPriorityId == command.PriorityId || p.IncidentPriorityId == ticket.IncidentPriorityId))
                .Select(p => new { p.IncidentPriorityId, p.Code })
                .ToListAsync(cancellationToken);

            var newPriority = priorities.FirstOrDefault(p => p.IncidentPriorityId == command.PriorityId)
                ?? throw new BusinessRuleViolationException("La prioridad especificada no existe.");
            var previousCode = priorities.FirstOrDefault(p => p.IncidentPriorityId == ticket.IncidentPriorityId)?.Code;

            if (newPriority.IncidentPriorityId == ticket.IncidentPriorityId)
                throw new BusinessRuleViolationException("El ticket ya tiene esa prioridad.");

            _context.Entry(ticket).Property(t => t.Version).OriginalValue = command.ExpectedVersion;
            ticket.IncidentPriorityId = newPriority.IncidentPriorityId;
            ticket.UpdatedBy = userId;

            await _context.SaveChangesAsync(cancellationToken);
            await _context.Entry(ticket).ReloadAsync(cancellationToken);

            await _auditLog.LogAsync(
                tableName: "tickets",
                recordId: ticket.TicketId,
                action: "UPDATE",
                oldData: new { Priority = previousCode },
                newData: new { Priority = newPriority.Code },
                cancellationToken);

            return new UpdateTicketPriorityResponse(ticket.TicketId, newPriority.Code, ticket.Version);
    
        }, cancellationToken);
    }

    
    public async Task<UpdateTicketStatusResponse> UpdateTicketStatusAsync(
        UpdateTicketStatusCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        return await _transactions.RunAsync<UpdateTicketStatusResponse>(async () =>
        {
            var userId = _currentUser.UserId ?? throw new UnauthorizedAccessException();
            var isManager = await TicketAccess.IsManagerAsync(_permissions, _currentUser, cancellationToken);
            var ticket = await TicketAccess.GetVisibleAsync(_context, command.TicketId, userId, isManager, cancellationToken);

            var previousStatus = ticket.Status;
            var newStatus = command.NewStatus.Trim().ToUpperInvariant();

            if (!TicketStatusTransitions.IsAllowed(previousStatus, newStatus, isManager))
                throw new BusinessRuleViolationException(
                    $"No se puede pasar el ticket de {previousStatus} a {newStatus}.");

            _context.Entry(ticket).Property(t => t.Version).OriginalValue = command.ExpectedVersion;
            ticket.Status = newStatus;
            ticket.UpdatedBy = userId;

            if (TicketStatusCodes.Terminal.Contains(newStatus))
                ticket.ClosedAt = DateTime.UtcNow;

            // Reabrir: deja de contar el plazo de cierre automático.
            if (previousStatus == TicketStatusCodes.Resuelto && newStatus == TicketStatusCodes.EnAtencion)
                ticket.ResolvedAt = null;

            var reason = string.IsNullOrWhiteSpace(command.Reason) ? null : command.Reason.Trim();

            // El motivo queda visible en el hilo (p. ej. "no se resolvió, sigue fallando").
            TicketComment? comment = null;
            if (reason is not null)
            {
                comment = new TicketComment
                {
                    TicketId = ticket.TicketId,
                    AuthorId = userId,
                    Body = reason,
                    IsInternal = false,
                    CreatedAt = DateTime.UtcNow
                };
                _context.TicketComments.Add(comment);
            }

            await _context.SaveChangesAsync(cancellationToken);
            await _context.Entry(ticket).ReloadAsync(cancellationToken);

            await _auditLog.LogAsync(
                tableName: "tickets",
                recordId: ticket.TicketId,
                action: "UPDATE",
                oldData: new { Status = previousStatus },
                newData: new { ticket.Status, Reason = reason, ticket.ClosedAt },
                cancellationToken);

            if (comment is not null)
            {
                await _auditLog.LogAsync(
                    tableName: "ticket_comments",
                    recordId: comment.TicketCommentId,
                    action: "INSERT",
                    oldData: null,
                    newData: new { comment.TicketCommentId, comment.TicketId, comment.AuthorId, comment.IsInternal },
                    cancellationToken);
            }

            if (_mail is not null && newStatus == TicketStatusCodes.EsperandoUsuario)
                await _mail.ToRequesterAsync(ticket, userId, "El técnico espera tu respuesta", reason, cancellationToken);

            return new UpdateTicketStatusResponse(ticket.TicketId, previousStatus, ticket.Status, ticket.Version);
    
        }, cancellationToken);
    }

}
