using Microsoft.EntityFrameworkCore;
using TecnmInventario.Api.Common.Audit;
using TecnmInventario.Api.Common.Authorization;
using TecnmInventario.Api.Common.Behaviors;
using TecnmInventario.Api.Common.Deletion;
using TecnmInventario.Api.Common.Domain;
using TecnmInventario.Api.Common.Errors;
using TecnmInventario.Api.Common.Notifications;
using TecnmInventario.Api.Common.Pagination;
using TecnmInventario.Api.Common.Persistence;
using TecnmInventario.Api.Common.Security;
using TecnmInventario.Api.Core.Entities;
using TecnmInventario.Api.Data;
using TecnmInventario.Api.Modules.Assets;
using TecnmInventario.Api.Modules.History;
using TecnmInventario.Api.Modules.Incidents;

namespace TecnmInventario.Api.Modules.Incidents;

public sealed class IncidentsService
{
    private readonly TecnmInventarioDbContext _context;
    private readonly ICurrentUserService _currentUser;
    private readonly IAuditLogService _auditLog;
    private readonly IRolePermissionService _rolePermissions;
    private readonly IAssetStatusChanger _assetStatusChanger;
    private readonly ISoftDeleteAuditor _softDeleteAuditor;
    private readonly IValidationRunner _validation;
    private readonly ITransactionRunner _transactions;
    private readonly INotifier? _notifier;

    public IncidentsService(
        TecnmInventarioDbContext context,
        ICurrentUserService currentUser,
        IAuditLogService auditLog,
        IRolePermissionService rolePermissions,
        IAssetStatusChanger assetStatusChanger,
        ISoftDeleteAuditor softDeleteAuditor,
        IValidationRunner validation,
        ITransactionRunner transactions,
        INotifier? notifier = null)
    {
        _context = context;
        _currentUser = currentUser;
        _auditLog = auditLog;
        _rolePermissions = rolePermissions;
        _assetStatusChanger = assetStatusChanger;
        _softDeleteAuditor = softDeleteAuditor;
        _validation = validation;
        _transactions = transactions;
        _notifier = notifier;
    }

    private const string ResolvePermission = "incidents.resolve";

    private const int MaxEvents = 100;

    
    public async Task<AssignIncidentResponse> AssignIncidentAsync(
        AssignIncidentCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        var userId = _currentUser.UserId ?? throw new UnauthorizedAccessException();

        var incident = await _context.Incidents
            .Include(i => i.IncidentStatus)
            .FirstOrDefaultAsync(i => i.IncidentId == command.IncidentId, cancellationToken)
            ?? throw new KeyNotFoundException("El incidente solicitado no existe.");

        var statusCode = incident.IncidentStatus.Code;
        if (statusCode is IncidentStatusCodes.Resuelto or IncidentStatusCodes.Cerrado)
        {
            throw new BusinessRuleViolationException(
                "No se puede reasignar un incidente resuelto o cerrado.");
        }

        if (incident.AssignedTo == command.AssignedToUserId)
        {
            throw new BusinessRuleViolationException(
                "El incidente ya está asignado a ese técnico.");
        }

        // Mensaje único para "no existe" e "inactivo": no revela qué usuarios existen.
        var technician = await _context.AppUsers
            .Where(u => u.UserId == command.AssignedToUserId && !u.IsDeleted && u.Status == "activo")
            .Select(u => new { u.UserId, u.Username, u.RoleId })
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new BusinessRuleViolationException(
                "El técnico especificado no existe o no está activo.");

        var roleCode = await _context.Roles
            .Where(r => r.RoleId == technician.RoleId)
            .Select(r => r.Code)
            .FirstAsync(cancellationToken);

        if (!await _rolePermissions.UserHasPermissionAsync(technician.UserId, roleCode, ResolvePermission, cancellationToken))
        {
            throw new BusinessRuleViolationException(
                "El usuario especificado no tiene permisos para atender incidentes.");
        }

        var previousAssignee = incident.AssignedTo;

        _context.Entry(incident).Property(i => i.Version).OriginalValue = command.ExpectedVersion;
        incident.AssignedTo = technician.UserId;
        incident.UpdatedBy = userId;

        // Transacción explícita: el cambio y su fila de audit_log son atómicos.
        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);

        await _context.SaveChangesAsync(cancellationToken);
        await _context.Entry(incident).ReloadAsync(cancellationToken);

        await _auditLog.LogAsync(
            tableName: "incidents",
            recordId: incident.IncidentId,
            action: "UPDATE",
            oldData: new { AssignedTo = previousAssignee },
            newData: new { AssignedTo = technician.UserId, AssignedToUsername = technician.Username },
            cancellationToken);

        var recipients = _notifier is null ? [] : await _notifier.AddAsync(
            NotificationTypes.IncidentAssigned,
            new NotificationContext(userId, IncidentId: incident.IncidentId, AssetId: incident.AssetId),
            "Te asignaron un incidente",
            incident.Title,
            $"/incidents/{incident.IncidentId}",
            cancellationToken,
            ownTransaction: true);

        await transaction.CommitAsync(cancellationToken);
        if (_notifier is not null && recipients.Count > 0)
            await _notifier.NudgeAsync(recipients, CancellationToken.None);

        return new AssignIncidentResponse(
            incident.IncidentId, technician.UserId, technician.Username, incident.Version);
    
    }

    
    public async Task<CreateIncidentResponse> CreateIncidentAsync(
        CreateIncidentCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        var userId = _currentUser.UserId ?? throw new UnauthorizedAccessException();

        var asset = await _context.Assets
            .Include(a => a.AssetStatus)
            .FirstOrDefaultAsync(a => a.AssetId == command.AssetId && !a.IsDeleted, cancellationToken)
            ?? throw new KeyNotFoundException("El activo solicitado no existe.");

        var openStatusId = await _context.IncidentStatuses
            .Where(s => s.Code == IncidentStatusCodes.Abierto && !s.IsDeleted)
            .Select(s => s.IncidentStatusId)
            .FirstAsync(cancellationToken);

        // Transacción explícita: incidente + cambio de estado del activo +
        // filas de audit_log deben confirmarse juntos o ninguno.
        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);

        // El activo es SIEMPRE el primer lock. Se bloquea antes de insertar el
        // incidente para que una resolución concurrente no cuente incidentes
        // abiertos sin ver este, ni este handler decida con un estado viejo.
        var lockedAsset = await AssetRowLock.LockAsync(_context, asset.AssetId, cancellationToken);
        await _context.Entry(asset).ReloadAsync(cancellationToken);

        if (lockedAsset.AssetStatusCode == AssetStatusCodes.DadoDeBaja)
        {
            throw new BusinessRuleViolationException(
                "No se puede reportar un incidente sobre un activo dado de baja.");
        }

        var incident = new Incident
        {
            AssetId = asset.AssetId,
            IncidentTypeId = command.IncidentTypeId,
            IncidentPriorityId = command.IncidentPriorityId,
            IncidentStatusId = openStatusId,
            ReportedBy = userId,
            Title = command.Title.Trim(),
            Description = command.Description?.Trim(),
            CreatedBy = userId
        };

        _context.Incidents.Add(incident);
        await _context.SaveChangesAsync(cancellationToken);

        // Solo un activo operativo pasa a CON_FALLA. Si ya estaba CON_FALLA o
        // EN_MANTENIMIENTO (ya fuera de servicio) no se toca su estado. El
        // estado se evalúa con la fila ya bloqueada, no con el cargado antes.
        var finalAssetStatus = lockedAsset.AssetStatusCode;
        if (finalAssetStatus is AssetStatusCodes.Disponible or AssetStatusCodes.Asignado)
        {
            var change = await _assetStatusChanger.ChangeAsync(
                asset,
                AssetStatusCodes.ConFalla,
                $"Incidente #{incident.IncidentId} reportado",
                cancellationToken);
            finalAssetStatus = change.NewStatusCode;
        }

        await _auditLog.LogAsync(
            tableName: "incidents",
            recordId: incident.IncidentId,
            action: "INSERT",
            oldData: null,
            newData: new
            {
                incident.IncidentId,
                incident.AssetId,
                incident.IncidentTypeId,
                incident.IncidentPriorityId,
                Status = IncidentStatusCodes.Abierto,
                incident.Title,
                incident.ReportedBy,
                AssetStatusAfter = finalAssetStatus
            },
            cancellationToken);

        var recipients = _notifier is null ? [] : await _notifier.AddAsync(
            NotificationTypes.IncidentCreated,
            new NotificationContext(userId, IncidentId: incident.IncidentId, AssetId: incident.AssetId),
            "Incidente reportado en tu equipo",
            incident.Title,
            $"/incidents/{incident.IncidentId}",
            cancellationToken,
            ownTransaction: true);

        await transaction.CommitAsync(cancellationToken);
        if (_notifier is not null && recipients.Count > 0)
            await _notifier.NudgeAsync(recipients, CancellationToken.None);

        return new CreateIncidentResponse(
            incident.IncidentId,
            incident.AssetId,
            IncidentStatusCodes.Abierto,
            finalAssetStatus,
            incident.ReportedAt,
            incident.Version);
    
    }

    
    public async Task<DeleteIncidentResponse> DeleteIncidentAsync(
        DeleteIncidentCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        var incident = await _context.Incidents
            .Include(i => i.IncidentStatus)
            .FirstOrDefaultAsync(i => i.IncidentId == command.IncidentId, cancellationToken)
            ?? throw new KeyNotFoundException("El incidente solicitado no existe.");

        var statusCode = incident.IncidentStatus.Code;

        // Un incidente abierto mantiene al activo fuera de circulación: borrarlo
        // dejaría el estado del activo sin causa visible. Primero se resuelve.
        if (IncidentStatusCodes.Open.Contains(statusCode))
        {
            throw new BusinessRuleViolationException(
                "No se puede eliminar un incidente abierto. Resuélvalo primero.");
        }

        var beforeSnapshot = new
        {
            incident.IncidentId,
            incident.AssetId,
            incident.IncidentTypeId,
            incident.IncidentPriorityId,
            Status = statusCode,
            incident.ReportedBy,
            incident.AssignedTo,
            incident.Title,
            incident.Description,
            incident.Diagnosis,
            incident.Solution,
            incident.ReportedAt,
            incident.ResolvedAt,
            incident.Version
        };

        await _softDeleteAuditor.DeleteAsync(
            incident,
            recordId: incident.IncidentId,
            expectedVersion: command.ExpectedVersion,
            tableName: "incidents",
            snapshotBeforeDelete: beforeSnapshot,
            cancellationToken);

        return new DeleteIncidentResponse(incident.IncidentId, true);
    
    }

    
    public async Task<GetIncidentByIdResponse> GetIncidentByIdAsync(
        GetIncidentByIdQuery query, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(query, cancellationToken);
        // D3: el incidente es historial y no debe perder la fila porque su
        // activo esté borrado lógicamente (Incident.Asset es una navegación
        // requerida). IgnoreQueryFilters quita el filtro "SoftDelete" de TODA
        // la consulta, incluido el del propio Incident, por eso el Where
        // explícito sobre la raíz (D2).
        var result = await _context.Incidents
            .IgnoreQueryFilters(["SoftDelete"])
            .Where(i => !i.IsDeleted && i.IncidentId == query.IncidentId)
            .Select(i => new GetIncidentByIdResponse(
                i.IncidentId,
                i.AssetId,
                i.Asset.InventoryCode,
                i.Asset.AssetStatus.Code,
                i.Title,
                i.Description,
                i.Diagnosis,
                i.Solution,
                i.IncidentTypeId,
                i.IncidentType.Code,
                i.IncidentType.Name,
                i.IncidentPriorityId,
                i.IncidentPriority.Code,
                i.IncidentPriority.Name,
                i.IncidentStatus.Code,
                i.IncidentStatus.Name,
                i.ReportedBy,
                i.ReportedByNavigation.Username,
                i.ReportedByNavigation.FirstName + " " + i.ReportedByNavigation.LastName,
                i.AssignedTo,
                i.AssignedToNavigation != null ? i.AssignedToNavigation.Username : null,
                i.AssignedToNavigation != null
                    ? i.AssignedToNavigation.FirstName + " " + i.AssignedToNavigation.LastName
                    : null,
                i.ReportedAt,
                i.ResolvedAt,
                i.CreatedAt,
                i.UpdatedAt,
                i.Version))
            .FirstOrDefaultAsync(cancellationToken);

        return result ?? throw new KeyNotFoundException("El incidente solicitado no existe.");
    
    }

    
    public async Task<IReadOnlyList<ActivityEvent>> GetIncidentTimelineAsync(
        GetIncidentTimelineQuery query, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(query, cancellationToken);
        if (!await _context.Incidents.AnyAsync(i => i.IncidentId == query.IncidentId, cancellationToken))
            throw new KeyNotFoundException("El incidente solicitado no existe.");

        var id = query.IncidentId;
        var idText = id.ToString();
        // Vista v_incident_timeline_refs (snapshots con clave "IncidentId" en PascalCase).
        var rows = await _context.AuditLogs
            .Where(l => _context.IncidentTimelineRefs.Any(r => r.AuditLogId == l.AuditLogId && r.IncidentKey == idText))
            .AsNoTracking()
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

    
    public async Task<PagedResult<GetIncidentsResponse>> GetIncidentsAsync(
        GetIncidentsQuery query, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(query, cancellationToken);
        if (query.AssetId.HasValue)
        {
            var assetId = query.AssetId.Value;
            // E5: IgnoreQueryFilters SIN Where(!IsDeleted) a propósito -- un
            // activo borrado lógicamente sigue existiendo y su historial de
            // incidentes debe verse (D3); solo un AssetId que no existe en
            // absoluto debe devolver 404.
            var assetExists = await _context.Assets
                .IgnoreQueryFilters(["SoftDelete"])
                .AnyAsync(a => a.AssetId == assetId, cancellationToken);
            if (!assetExists)
            {
                throw new KeyNotFoundException("El activo solicitado no existe.");
            }
        }

        // D3: el listado es historial y no debe perder incidentes porque su
        // activo esté borrado lógicamente (Incident.Asset es una navegación
        // requerida). IgnoreQueryFilters quita el filtro "SoftDelete" de TODA
        // la consulta, incluido el del propio Incident, por eso el Where
        // explícito sobre la raíz (D2). Items y TotalCount comparten esta
        // misma base para no desincronizarse.
        var incidents = _context.Incidents
            .IgnoreQueryFilters(["SoftDelete"])
            .Where(i => !i.IsDeleted);

        if (query.AssetId.HasValue)
        {
            var assetId = query.AssetId.Value;
            incidents = incidents.Where(i => i.AssetId == assetId);
        }

        if (!string.IsNullOrWhiteSpace(query.StatusCode))
        {
            var statusCode = query.StatusCode.Trim().ToUpperInvariant();
            incidents = incidents.Where(i => i.IncidentStatus.Code == statusCode);
        }

        if (query.OnlyOpen == true)
        {
            var openCodes = IncidentStatusCodes.Open.ToArray();
            incidents = incidents.Where(i => openCodes.Contains(i.IncidentStatus.Code));
        }

        if (!string.IsNullOrWhiteSpace(query.PriorityCode))
        {
            var priorityCode = query.PriorityCode.Trim().ToUpperInvariant();
            incidents = incidents.Where(i => i.IncidentPriority.Code == priorityCode);
        }

        if (query.IncidentTypeId.HasValue)
        {
            var typeId = query.IncidentTypeId.Value;
            incidents = incidents.Where(i => i.IncidentTypeId == typeId);
        }

        if (query.AssignedTo.HasValue)
        {
            var assignedTo = query.AssignedTo.Value;
            incidents = incidents.Where(i => i.AssignedTo == assignedTo);
        }

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var term = query.Search.Trim().ToLower();
            incidents = incidents.Where(i => i.Title.ToLower().Contains(term));
        }

        if (query.ReportedFrom.HasValue)
        {
            var from = query.ReportedFrom.Value;
            incidents = incidents.Where(i => i.ReportedAt >= from);
        }

        if (query.AssetTypeId.HasValue)
        {
            var typeId = query.AssetTypeId.Value;
            incidents = incidents.Where(i => i.Asset.Model.AssetTypeId == typeId);
        }

        var totalCount = await incidents.CountAsync(cancellationToken);

        var items = await incidents
            .OrderByDescending(i => i.ReportedAt)
            .ThenByDescending(i => i.IncidentId)
            .Skip((query.PageNumber - 1) * query.PageSize)
            .Take(query.PageSize)
            .Select(i => new GetIncidentsResponse(
                i.IncidentId,
                i.AssetId,
                i.Asset.InventoryCode,
                i.Title,
                i.IncidentType.Code,
                i.IncidentType.Name,
                i.IncidentPriority.Code,
                i.IncidentPriority.Name,
                i.IncidentStatus.Code,
                i.IncidentStatus.Name,
                i.ReportedByNavigation.Username,
                i.AssignedToNavigation != null ? i.AssignedToNavigation.Username : null,
                i.ReportedAt,
                i.ResolvedAt,
                i.Version))
            .ToListAsync(cancellationToken);

        return new PagedResult<GetIncidentsResponse>(items, query.PageNumber, query.PageSize, totalCount);
    
    }

    
    public async Task<ResolveIncidentResponse> ResolveIncidentAsync(
        ResolveIncidentCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        var userId = _currentUser.UserId ?? throw new UnauthorizedAccessException();

        // D4/D3: Incident.Asset es una navegación requerida; sin ignorar el
        // filtro "SoftDelete" de Asset, el incidente entero desaparecería de
        // esta consulta si su activo está borrado lógicamente. El Where
        // explícito sobre la raíz compensa que IgnoreQueryFilters también
        // quita el filtro propio de Incident (D2).
        var incident = await _context.Incidents
            .IgnoreQueryFilters(["SoftDelete"])
            .Where(i => !i.IsDeleted)
            .Include(i => i.IncidentStatus)
            .Include(i => i.Asset).ThenInclude(a => a.AssetStatus)
            .FirstOrDefaultAsync(i => i.IncidentId == command.IncidentId, cancellationToken)
            ?? throw new KeyNotFoundException("El incidente solicitado no existe.");

        var previousStatusCode = incident.IncidentStatus.Code;
        if (!IncidentStatusCodes.Open.Contains(previousStatusCode))
        {
            throw new BusinessRuleViolationException(
                "Solo se puede resolver un incidente abierto, en diagnóstico o en reparación.");
        }

        var resolvedStatusId = await _context.IncidentStatuses
            .Where(s => s.Code == IncidentStatusCodes.Resuelto && !s.IsDeleted)
            .Select(s => s.IncidentStatusId)
            .FirstAsync(cancellationToken);

        var solution = command.Solution.Trim();
        var diagnosis = string.IsNullOrWhiteSpace(command.Diagnosis) ? null : command.Diagnosis.Trim();

        // Transacción explícita: la resolución del incidente, la liberación del
        // activo (uno o dos saltos) y todas las filas de audit_log son atómicas.
        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);

        // El activo es SIEMPRE el primer lock de la transacción. Se toma antes
        // de tocar el incidente para que dos resoluciones concurrentes no
        // cuenten incidentes abiertos con datos que la otra aún no confirmó.
        var lockedAsset = await AssetRowLock.LockAsync(_context, incident.AssetId, cancellationToken);
        var asset = incident.Asset;
        await _context.Entry(asset).ReloadAsync(cancellationToken);
        await _context.Entry(incident).ReloadAsync(cancellationToken);

        // D4: el guard va DESPUÉS del lock y del reload, nunca antes, para
        // no crear una carrera entre la comprobación y el bloqueo de la fila.
        if (asset.IsDeleted)
        {
            throw new BusinessRuleViolationException(
                $"No se puede resolver el incidente #{incident.IncidentId}: " +
                $"el activo #{incident.AssetId} está eliminado lógicamente.");
        }

        // Concurrencia optimista: comparar contra la versión fresca DESPUÉS del
        // lock, antes de mutar. No se sobrescribe el valor original sin comparar.
        if (incident.Version != command.ExpectedVersion)
        {
            throw new DbUpdateConcurrencyException(
                "El incidente fue modificado por otro usuario mientras tanto.");
        }

        incident.IncidentStatusId = resolvedStatusId;
        incident.Solution = solution;
        if (diagnosis is not null)
        {
            incident.Diagnosis = diagnosis;
        }
        incident.ResolvedAt = DateTime.UtcNow;
        incident.UpdatedBy = userId;

        await _context.SaveChangesAsync(cancellationToken);
        await _context.Entry(incident).ReloadAsync(cancellationToken);

        // Estado recalculado después del lock (no el cargado antes de la tx).
        var assetStatusCode = lockedAsset.AssetStatusCode;

        // El activo no se libera mientras quede otro incidente abierto sobre él.
        var openCodes = IncidentStatusCodes.Open.ToArray();
        var otherOpenIncidents = await _context.Incidents.CountAsync(
            i => i.AssetId == incident.AssetId
                 && i.IncidentId != incident.IncidentId
                 && openCodes.Contains(i.IncidentStatus.Code),
            cancellationToken);

        var finalAssetStatus = assetStatusCode;
        var released = false;

        if (otherOpenIncidents == 0
            && (assetStatusCode == AssetStatusCodes.ConFalla
                || assetStatusCode == AssetStatusCodes.EnMantenimiento))
        {
            // Política única (I1): el incidente que se cierra ya está RESUELTO y
            // sale del conteo; con un mantenimiento EN_CURSO el activo NO se libera.
            var decision = await AssetReleasePolicy.DecideAsync(
                _context, incident.AssetId, incident.IncidentId, excludeMaintenanceRecordId: null, cancellationToken);
            var target = decision.TargetStatusCode;
            var reason = $"Incidente #{incident.IncidentId} resuelto";

            // La matriz exige pasar por EN_MANTENIMIENTO antes de volver a circular.
            if (assetStatusCode == AssetStatusCodes.ConFalla && target != AssetStatusCodes.EnMantenimiento)
            {
                await _assetStatusChanger.ChangeAsync(
                    asset, AssetStatusCodes.EnMantenimiento, reason + " (paso intermedio)", cancellationToken);
            }

            if (assetStatusCode != target)
            {
                var change = await _assetStatusChanger.ChangeAsync(asset, target, reason, cancellationToken);
                finalAssetStatus = change.NewStatusCode;
            }

            released = decision.Released;
        }
        else if (otherOpenIncidents > 0 && assetStatusCode == AssetStatusCodes.EnMantenimiento)
        {
            // Quedan otros incidentes abiertos: si ninguno está EN_REPARACION y no hay
            // mantenimiento EN_CURSO, la política devuelve CON_FALLA y el activo deja
            // EN_MANTENIMIENTO (sigue fuera de circulación, pero con el estado real).
            // Con reparación o mantenimiento en curso devuelve EN_MANTENIMIENTO: sin cambio.
            var decision = await AssetReleasePolicy.DecideAsync(
                _context, incident.AssetId, incident.IncidentId, excludeMaintenanceRecordId: null, cancellationToken);
            if (decision.TargetStatusCode == AssetStatusCodes.ConFalla)
            {
                var change = await _assetStatusChanger.ChangeAsync(
                    asset, AssetStatusCodes.ConFalla,
                    $"Incidente #{incident.IncidentId} resuelto; quedan fallas sin reparar", cancellationToken);
                finalAssetStatus = change.NewStatusCode;
            }
        }

        await _auditLog.LogAsync(
            tableName: "incidents",
            recordId: incident.IncidentId,
            action: "UPDATE",
            oldData: new { Status = previousStatusCode },
            newData: new
            {
                Status = IncidentStatusCodes.Resuelto,
                incident.Solution,
                incident.Diagnosis,
                incident.ResolvedAt,
                AssetStatusAfter = finalAssetStatus,
                OtherOpenIncidents = otherOpenIncidents
            },
            cancellationToken);

        var recipients = _notifier is null ? [] : await _notifier.AddAsync(
            NotificationTypes.IncidentResolved,
            new NotificationContext(userId, IncidentId: incident.IncidentId, AssetId: incident.AssetId),
            "Incidente resuelto",
            incident.Title,
            $"/incidents/{incident.IncidentId}",
            cancellationToken,
            ownTransaction: true);

        await transaction.CommitAsync(cancellationToken);
        if (_notifier is not null && recipients.Count > 0)
            await _notifier.NudgeAsync(recipients, CancellationToken.None);

        return new ResolveIncidentResponse(
            incident.IncidentId,
            IncidentStatusCodes.Resuelto,
            finalAssetStatus,
            released,
            otherOpenIncidents,
            incident.ResolvedAt,
            incident.Version);
    
    }

    
    public async Task<UpdateIncidentStatusResponse> UpdateIncidentStatusAsync(
        UpdateIncidentStatusCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        var userId = _currentUser.UserId ?? throw new UnauthorizedAccessException();

        // D4/D3: Incident.Asset es una navegación requerida; sin ignorar el
        // filtro "SoftDelete" de Asset, el incidente entero desaparecería de
        // esta consulta si su activo está borrado lógicamente. El Where
        // explícito sobre la raíz compensa que IgnoreQueryFilters también
        // quita el filtro propio de Incident (D2).
        var incident = await _context.Incidents
            .IgnoreQueryFilters(["SoftDelete"])
            .Where(i => !i.IsDeleted)
            .Include(i => i.IncidentStatus)
            .Include(i => i.Asset).ThenInclude(a => a.AssetStatus)
            .FirstOrDefaultAsync(i => i.IncidentId == command.IncidentId, cancellationToken)
            ?? throw new KeyNotFoundException("El incidente solicitado no existe.");

        var currentCode = incident.IncidentStatus.Code;

        if (!IncidentStatusTransitions.IsAllowed(currentCode, command.NewStatusCode))
        {
            throw new BusinessRuleViolationException(
                $"Transición de estado de incidente no permitida: {currentCode} -> {command.NewStatusCode}.");
        }

        var startsRepair = command.NewStatusCode == IncidentStatusCodes.EnReparacion;

        var newStatusId = await _context.IncidentStatuses
            .Where(s => s.Code == command.NewStatusCode && !s.IsDeleted)
            .Select(s => s.IncidentStatusId)
            .FirstAsync(cancellationToken);

        // Transacción explícita: incidente + (opcional) cambio de estado del activo
        // + filas de audit_log se confirman juntos o ninguno.
        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);

        // El activo es SIEMPRE el primer lock, antes de tocar el incidente.
        var lockedAsset = await AssetRowLock.LockAsync(_context, incident.AssetId, cancellationToken);
        var asset = incident.Asset;
        await _context.Entry(asset).ReloadAsync(cancellationToken);
        await _context.Entry(incident).ReloadAsync(cancellationToken);

        // D4: el guard va DESPUÉS del lock y del reload, nunca antes, para
        // no crear una carrera entre la comprobación y el bloqueo de la fila.
        if (asset.IsDeleted)
        {
            throw new BusinessRuleViolationException(
                $"No se puede cambiar el estado del incidente #{incident.IncidentId}: " +
                $"el activo #{incident.AssetId} está eliminado lógicamente.");
        }

        // Concurrencia optimista contra la versión fresca, tras el lock.
        if (incident.Version != command.ExpectedVersion)
        {
            throw new DbUpdateConcurrencyException(
                "El incidente fue modificado por otro usuario mientras tanto.");
        }

        if (startsRepair && lockedAsset.AssetStatusCode == AssetStatusCodes.DadoDeBaja)
        {
            throw new BusinessRuleViolationException(
                "No se puede iniciar la reparación de un activo dado de baja.");
        }

        incident.IncidentStatusId = newStatusId;
        incident.UpdatedBy = userId;

        await _context.SaveChangesAsync(cancellationToken);
        await _context.Entry(incident).ReloadAsync(cancellationToken);

        // Iniciar la reparación saca al activo de circulación (EN_MANTENIMIENTO);
        // si ya está ahí no se toca. Las demás transiciones no afectan al activo.
        // El estado se evalúa con la fila ya bloqueada, no con el cargado antes.
        var finalAssetStatus = lockedAsset.AssetStatusCode;
        if (startsRepair && lockedAsset.AssetStatusCode != AssetStatusCodes.EnMantenimiento)
        {
            var change = await _assetStatusChanger.ChangeAsync(
                asset,
                AssetStatusCodes.EnMantenimiento,
                $"Incidente #{incident.IncidentId} en reparación",
                cancellationToken);
            finalAssetStatus = change.NewStatusCode;
        }

        await _auditLog.LogAsync(
            tableName: "incidents",
            recordId: incident.IncidentId,
            action: "UPDATE",
            oldData: new { Status = currentCode },
            newData: new { Status = command.NewStatusCode, command.Reason, AssetStatusAfter = finalAssetStatus },
            cancellationToken);

        IReadOnlyList<long> recipients = [];
        if (startsRepair && _notifier is not null)
        {
            recipients = await _notifier.AddAsync(
                NotificationTypes.IncidentStatus,
                new NotificationContext(userId, IncidentId: incident.IncidentId, AssetId: incident.AssetId),
                "Tu equipo está en reparación",
                incident.Title,
                $"/incidents/{incident.IncidentId}",
                cancellationToken,
                ownTransaction: true);
        }

        await transaction.CommitAsync(cancellationToken);
        if (_notifier is not null && recipients.Count > 0)
            await _notifier.NudgeAsync(recipients, CancellationToken.None);

        return new UpdateIncidentStatusResponse(
            incident.IncidentId, command.NewStatusCode, finalAssetStatus, incident.Version);
    
    }

}
