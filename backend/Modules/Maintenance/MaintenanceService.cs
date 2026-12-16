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
using TecnmInventario.Api.Modules.CustodyVouchers;
using TecnmInventario.Api.Modules.Assets;
using TecnmInventario.Api.Modules.Documents;
using TecnmInventario.Api.Modules.Maintenance;

namespace TecnmInventario.Api.Modules.Maintenance;

public sealed class MaintenanceService
{
    private readonly TecnmInventarioDbContext _context;
    private readonly ICurrentUserService _currentUser;
    private readonly IAuditLogService _auditLog;
    private readonly IAssetStatusChanger _assetStatusChanger;
    private readonly IRolePermissionService _permissions;
    private readonly ISoftDeleteAuditor _softDeleteAuditor;
    private readonly TimeProvider _timeProvider;
    private readonly IConfiguration _configuration;
    private readonly IValidationRunner _validation;
    private readonly ITransactionRunner _transactions;
    private readonly INotifier? _notifier;

    public MaintenanceService(
        TecnmInventarioDbContext context,
        ICurrentUserService currentUser,
        IAuditLogService auditLog,
        IAssetStatusChanger assetStatusChanger,
        IRolePermissionService permissions,
        ISoftDeleteAuditor softDeleteAuditor,
        TimeProvider timeProvider,
        IConfiguration configuration,
        IValidationRunner validation,
        ITransactionRunner transactions,
        INotifier? notifier = null)
    {
        _context = context;
        _currentUser = currentUser;
        _auditLog = auditLog;
        _assetStatusChanger = assetStatusChanger;
        _permissions = permissions;
        _softDeleteAuditor = softDeleteAuditor;
        _timeProvider = timeProvider;
        _configuration = configuration;
        _validation = validation;
        _transactions = transactions;
        _notifier = notifier;
    }

    // Resolver el incidente es una acción de incidentes: maintenance.manage (que se
    // puede delegar por separado) no basta.
    private const string ResolveIncidentPermission = "incidents.resolve";

    /// <summary>
    /// Resuelve el incidente del correctivo con el activo YA bloqueado (regla 19). Si otra
    /// transacción lo resolvió antes, el lock la serializa y aquí se ve cerrado: 400.
    /// </summary>
    private async Task<long> ResolveLinkedIncidentAsync(
        Core.Entities.MaintenanceRecord record, string solution, long userId, CancellationToken cancellationToken)
    {
        var typeCode = await _context.MaintenanceTypes
            .Where(t => t.MaintenanceTypeId == record.MaintenanceTypeId)
            .Select(t => t.Code)
            .FirstAsync(cancellationToken);
        if (typeCode != MaintenanceTypeCodes.Correctivo || record.IncidentId is null)
        {
            throw new BusinessRuleViolationException(
                "Solo un mantenimiento correctivo ligado a un incidente puede resolverlo.");
        }

        var incident = await _context.Incidents
            .Include(i => i.IncidentStatus)
            .FirstOrDefaultAsync(
                i => i.IncidentId == record.IncidentId && i.AssetId == record.AssetId && !i.IsDeleted,
                cancellationToken)
            ?? throw new BusinessRuleViolationException("El incidente ligado al mantenimiento no existe.");

        var previousStatus = incident.IncidentStatus.Code;
        if (!IncidentStatusCodes.Open.Contains(previousStatus))
        {
            throw new BusinessRuleViolationException(
                $"El incidente #{incident.IncidentId} ya no está abierto; no se puede resolver con este mantenimiento.");
        }

        incident.IncidentStatusId = await _context.IncidentStatuses
            .Where(s => s.Code == IncidentStatusCodes.Resuelto && !s.IsDeleted)
            .Select(s => s.IncidentStatusId)
            .FirstAsync(cancellationToken);
        incident.Solution = solution;
        incident.ResolvedAt = DateTime.UtcNow;
        incident.UpdatedBy = userId;

        await _context.SaveChangesAsync(cancellationToken);
        await _context.Entry(incident).ReloadAsync(cancellationToken);

        await _auditLog.LogAsync(
            tableName: "incidents",
            recordId: incident.IncidentId,
            action: "UPDATE",
            oldData: new { Status = previousStatus },
            newData: new
            {
                Status = IncidentStatusCodes.Resuelto,
                incident.Solution,
                incident.ResolvedAt,
                ResolvedByMaintenanceId = record.MaintenanceRecordId
            },
            cancellationToken);

        return incident.IncidentId;
    }

    public const string WindowDaysSetting = "Maintenance:ScheduleWindowDays";

    public const int DefaultWindowDays = 30;

    private int ConfiguredWindowDays()
    {
        var configured = _configuration.GetValue<int?>(WindowDaysSetting);
        return configured is >= GetMaintenanceScheduleValidator.MinDays and <= GetMaintenanceScheduleValidator.MaxDays
            ? configured.Value
            : DefaultWindowDays;
    }

    /// <summary>
    /// Base filtrada (sin orden ni paginación). Regla 20: el listado es historial y
    /// no debe perder registros porque su activo esté borrado (Asset es una FK
    /// requerida), así que se ignora el filtro "SoftDelete" y la raíz se filtra
    /// con !IsDeleted de forma explícita.
    /// </summary>
    public static IQueryable<MaintenanceRecord> BuildFilteredQuery(
        TecnmInventarioDbContext context, GetMaintenanceQuery query)
    {
        var records = context.MaintenanceRecords
            .IgnoreQueryFilters(["SoftDelete"])
            .Where(m => !m.IsDeleted);

        if (query.AssetId.HasValue)
        {
            var assetId = query.AssetId.Value;
            records = records.Where(m => m.AssetId == assetId);
        }

        if (query.Status is { Length: > 0 })
        {
            var statuses = query.Status.Select(s => s.Trim().ToUpperInvariant()).Distinct().ToArray();
            records = records.Where(m => statuses.Contains(m.Status));
        }

        if (query.OnlyOpen == true)
        {
            records = records.Where(m =>
                m.Status == MaintenanceStatusCodes.Programado || m.Status == MaintenanceStatusCodes.EnCurso);
        }

        if (query.MaintenanceTypeId.HasValue)
        {
            var typeId = query.MaintenanceTypeId.Value;
            records = records.Where(m => m.MaintenanceTypeId == typeId);
        }

        if (query.PerformedBy.HasValue)
        {
            var performedBy = query.PerformedBy.Value;
            records = records.Where(m => m.PerformedBy == performedBy);
        }

        // Fecha de referencia = COALESCE(performed_at, started_at, scheduled_at)
        // (con created_at como último recurso para no ordenar NULL al principio).
        if (query.From.HasValue)
        {
            var from = MaintenanceDates.ToUtc(query.From.Value);
            records = records.Where(m =>
                (m.PerformedAt ?? m.StartedAt ?? m.ScheduledAt ?? m.CreatedAt) >= from);
        }

        if (query.To.HasValue)
        {
            var to = MaintenanceDates.ToUtc(query.To.Value);
            records = records.Where(m =>
                (m.PerformedAt ?? m.StartedAt ?? m.ScheduledAt ?? m.CreatedAt) <= to);
        }

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var pattern = $"%{EscapeLike(query.Search.Trim())}%";
            records = records.Where(m =>
                EF.Functions.ILike(m.Asset.InventoryCode, pattern, "\\")
                || (m.Description != null && EF.Functions.ILike(m.Description, pattern, "\\")));
        }

        return records;
    }

    public static IQueryable<MaintenanceRecord> ApplyPaging(
        IQueryable<MaintenanceRecord> source, GetMaintenanceQuery query)
        => source
            .OrderByDescending(m => m.PerformedAt ?? m.StartedAt ?? m.ScheduledAt ?? m.CreatedAt)
            .ThenByDescending(m => m.MaintenanceRecordId)
            .Skip((query.PageNumber - 1) * query.PageSize)
            .Take(query.PageSize);

    /// <summary>Escapa \ % y _ para que el término se busque como texto literal.</summary>
    private static string EscapeLike(string term)
        => term.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    private static void RejectIfNotScheduled(bool isScheduled, string field)
    {
        if (!isScheduled)
        {
            throw new BusinessRuleViolationException(
                $"El campo {field} no se puede modificar en un mantenimiento en curso.");
        }
    }

    
    public async Task<CancelMaintenanceResponse> CancelMaintenanceAsync(
        CancelMaintenanceCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        var userId = _currentUser.UserId ?? throw new UnauthorizedAccessException();

        var assetId = await MaintenanceGuards.ReadAssetIdAsync(
            _context, command.MaintenanceRecordId, cancellationToken);

        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);

        // ORDEN DE LOCKS: 1) el activo, SIEMPRE primero (también al cancelar un
        // PROGRAMADO: serializa contra un Start concurrente)  2) el registro.
        var lockedAsset = await AssetRowLock.LockAsync(_context, assetId, cancellationToken);
        var asset = await MaintenanceGuards.LoadAssetAsync(_context, assetId, cancellationToken);
        var record = await MaintenanceGuards.LoadRecordAsync(_context, command.MaintenanceRecordId, cancellationToken);

        MaintenanceGuards.EnsureAssetNotDeleted(asset, "cancelar");
        MaintenanceGuards.EnsureVersion(record, command.ExpectedVersion);

        if (!MaintenanceStatusTransitions.IsAllowed(record.Status, MaintenanceStatusCodes.Cancelado))
        {
            throw new BusinessRuleViolationException(
                $"Solo se puede cancelar un mantenimiento programado o en curso (estado actual: {record.Status}).");
        }

        var previousStatus = record.Status;
        record.Status = MaintenanceStatusCodes.Cancelado;
        record.CancelledAt = DateTime.UtcNow;
        record.CancellationReason = command.Reason.Trim();
        record.UpdatedBy = userId;

        MaintenanceReleaseResult release;
        if (previousStatus == MaintenanceStatusCodes.EnCurso)
        {
            // Cancelar uno EN_CURSO libera el activo igual que cerrarlo.
            release = await MaintenanceAssetRelease.ReleaseAsync(
                _context, _assetStatusChanger, asset, lockedAsset.AssetStatusCode, record,
                $"Mantenimiento #{record.MaintenanceRecordId} cancelado", cancellationToken);
        }
        else
        {
            // PROGRAMADO: no se toca el activo (aún no se había iniciado).
            await _context.SaveChangesAsync(cancellationToken);
            await _context.Entry(record).ReloadAsync(cancellationToken);
            release = new MaintenanceReleaseResult(false, lockedAsset.AssetStatusCode, 0);
        }

        await _auditLog.LogAsync(
            tableName: "maintenance_records",
            recordId: record.MaintenanceRecordId,
            action: "UPDATE",
            oldData: new { Status = previousStatus },
            newData: new
            {
                Status = MaintenanceStatusCodes.Cancelado,
                record.CancelledAt,
                record.CancellationReason,
                AssetStatusAfter = release.AssetStatusCode,
                release.Released,
                release.OpenIncidents
            },
            cancellationToken);

        var recipients = _notifier is null ? [] : await _notifier.AddAsync(
            NotificationTypes.MaintenanceCancelled,
            new NotificationContext(userId, MaintenanceId: record.MaintenanceRecordId, AssetId: record.AssetId),
            "Mantenimiento cancelado",
            record.Description ?? $"Mantenimiento #{record.MaintenanceRecordId}",
            $"/maintenance/{record.MaintenanceRecordId}",
            cancellationToken,
            ownTransaction: true);

        await transaction.CommitAsync(cancellationToken);
        if (_notifier is not null && recipients.Count > 0)
            await _notifier.NudgeAsync(recipients, CancellationToken.None);

        return new CancelMaintenanceResponse(
            record.MaintenanceRecordId,
            MaintenanceStatusCodes.Cancelado,
            asset.AssetId,
            release.AssetStatusCode,
            release.Released,
            release.OpenIncidents,
            record.CancelledAt!.Value,
            record.Version);
    
    }

    
    public async Task<CompleteMaintenanceResponse> CompleteMaintenanceAsync(
        CompleteMaintenanceCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        var userId = _currentUser.UserId ?? throw new UnauthorizedAccessException();

        // Antes de leer o mutar nada: con resolveIncident hace falta incidents.resolve
        // efectivo (rol o delegación vigente). 403 genérico (regla 21).
        if (command.ResolveIncident
            && !await _permissions.UserHasPermissionAsync(
                userId, _currentUser.RoleCode ?? string.Empty, ResolveIncidentPermission, cancellationToken))
        {
            throw new ForbiddenAccessException(
                $"Usuario {userId} sin {ResolveIncidentPermission} intentó resolver el incidente al completar el mantenimiento {command.MaintenanceRecordId}.");
        }

        // Solo se lee el id del activo, SIN lock (AsNoTracking).
        var assetId = await MaintenanceGuards.ReadAssetIdAsync(
            _context, command.MaintenanceRecordId, cancellationToken);

        // Transacción explícita: cierre + liberación del activo + auditoría, atómicos.
        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);

        // ORDEN DE LOCKS: 1) el activo, SIEMPRE primero  2) el registro (al actualizarlo).
        var lockedAsset = await AssetRowLock.LockAsync(_context, assetId, cancellationToken);
        var asset = await MaintenanceGuards.LoadAssetAsync(_context, assetId, cancellationToken);
        var record = await MaintenanceGuards.LoadRecordAsync(_context, command.MaintenanceRecordId, cancellationToken);

        MaintenanceGuards.EnsureAssetNotDeleted(asset, "completar");
        MaintenanceGuards.EnsureVersion(record, command.ExpectedVersion);

        if (!MaintenanceStatusTransitions.IsAllowed(record.Status, MaintenanceStatusCodes.Completado))
        {
            throw new BusinessRuleViolationException(
                $"Solo se puede completar un mantenimiento en curso (estado actual: {record.Status}).");
        }

        // Antes de tocar el registro: así su UPDATE sigue siendo uno solo (una versión).
        // Resuelto aquí, el incidente ya no cuenta como abierto en la liberación de abajo.
        var resolvedIncidentId = command.ResolveIncident
            ? await ResolveLinkedIncidentAsync(record, command.IncidentSolution!.Trim(), userId, cancellationToken)
            : (long?)null;

        var previousStatus = record.Status;
        record.Status = MaintenanceStatusCodes.Completado;
        record.PerformedAt = DateTime.UtcNow;
        if (!string.IsNullOrWhiteSpace(command.Description))
        {
            record.Description = command.Description.Trim();
        }

        if (!string.IsNullOrWhiteSpace(command.PartsUsed))
        {
            record.PartsUsed = command.PartsUsed.Trim();
        }

        if (command.Cost is { } cost)
        {
            record.Cost = cost;
        }

        if (command.NextMaintenanceAt is { } next)
        {
            record.NextMaintenanceAt = MaintenanceDates.ToUtc(next);
        }

        record.UpdatedBy = userId;

        var release = await MaintenanceAssetRelease.ReleaseAsync(
            _context, _assetStatusChanger, asset, lockedAsset.AssetStatusCode, record,
            $"Mantenimiento #{record.MaintenanceRecordId} completado", cancellationToken);

        // Vuelve a su resguardante con piezas cambiadas: se cierra su vale y firma uno nuevo.
        if (release.AssetStatusCode == AssetStatusCodes.Asignado)
        {
            var assignmentId = await _context.AssetAssignments.AsNoTracking()
                .Where(a => a.AssetId == assetId && a.ReturnedAt == null)
                .Select(a => (long?)a.AssetAssignmentId)
                .FirstOrDefaultAsync(cancellationToken);
            if (assignmentId is { } id
                && await CustodyVoucherIssuer.HasComponentChangesSinceCurrentAsync(_context, id, cancellationToken))
            {
                await CustodyVoucherIssuer.CloseCurrentAsync(_context, _auditLog, id, userId, cancellationToken);
                var voucher = await CustodyVoucherIssuer.IssueAsync(
                    _context, _auditLog, id, CustodyVoucherReasonCodes.CambioComponentes, userId, cancellationToken);
                // El toque sale con el de "mantenimiento completado": ambos avisos son del portador.
                if (_notifier is not null)
                    await _notifier.AddVoucherPendingAsync(voucher.CustodyVoucherId, userId, cancellationToken, ownTransaction: true);
            }
        }

        await _auditLog.LogAsync(
            tableName: "maintenance_records",
            recordId: record.MaintenanceRecordId,
            action: "UPDATE",
            oldData: new { Status = previousStatus },
            newData: new
            {
                Status = MaintenanceStatusCodes.Completado,
                record.PerformedAt,
                record.Cost,
                record.NextMaintenanceAt,
                record.PartsUsed,
                record.Description,
                AssetStatusAfter = release.AssetStatusCode,
                release.Released,
                release.OpenIncidents,
                ResolvedIncidentId = resolvedIncidentId
            },
            cancellationToken);

        var recipients = _notifier is null ? [] : await _notifier.AddAsync(
            NotificationTypes.MaintenanceCompleted,
            new NotificationContext(userId, MaintenanceId: record.MaintenanceRecordId, AssetId: record.AssetId),
            "Mantenimiento completado",
            record.Description ?? $"Mantenimiento #{record.MaintenanceRecordId}",
            $"/maintenance/{record.MaintenanceRecordId}",
            cancellationToken,
            ownTransaction: true);

        await transaction.CommitAsync(cancellationToken);
        if (_notifier is not null && recipients.Count > 0)
            await _notifier.NudgeAsync(recipients, CancellationToken.None);

        return new CompleteMaintenanceResponse(
            record.MaintenanceRecordId,
            MaintenanceStatusCodes.Completado,
            asset.AssetId,
            release.AssetStatusCode,
            release.Released,
            release.OpenIncidents,
            record.PerformedAt!.Value,
            record.Version,
            resolvedIncidentId);
    
    }

    
    public async Task<DeleteMaintenanceResponse> DeleteMaintenanceAsync(
        DeleteMaintenanceCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        // Ya borrado o inexistente -> 404 (LoadRecordAsync filtra !IsDeleted de la raíz).
        var record = await MaintenanceGuards.LoadRecordAsync(_context, command.MaintenanceRecordId, cancellationToken);

        MaintenanceGuards.EnsureVersion(record, command.ExpectedVersion);

        // Un mantenimiento en curso tiene al activo EN_MANTENIMIENTO: primero se cierra o se cancela.
        if (record.Status == MaintenanceStatusCodes.EnCurso)
        {
            throw new BusinessRuleViolationException("Cierra o cancela el mantenimiento antes de eliminarlo.");
        }

        // "En uso" incluye referencias en CUALQUIER estado (también documentos borrados
        // lógicamente): el historial no puede quedar apuntando a un registro borrado.
        var hasDocuments = await _context.Documents
            .IgnoreQueryFilters(["SoftDelete"])
            .AnyAsync(d => d.OwnerType == DocumentOwnerTypes.Maintenance
                           && d.OwnerId == record.MaintenanceRecordId, cancellationToken);
        if (hasDocuments)
        {
            throw new ReferenceInUseException("El mantenimiento tiene documentos asociados.");
        }

        var beforeSnapshot = new
        {
            record.MaintenanceRecordId,
            record.AssetId,
            record.MaintenanceTypeId,
            record.Status,
            record.ScheduledAt,
            record.StartedAt,
            record.PerformedAt,
            record.PerformedBy,
            record.Description,
            record.Cost,
            record.CreatedAt,
            record.CreatedBy,
            record.Version
        };

        await _softDeleteAuditor.DeleteAsync(
            record,
            recordId: record.MaintenanceRecordId,
            expectedVersion: command.ExpectedVersion,
            tableName: "maintenance_records",
            snapshotBeforeDelete: beforeSnapshot,
            cancellationToken);

        return new DeleteMaintenanceResponse(record.MaintenanceRecordId, true);
    
    }

    
    public async Task<GetMaintenanceByIdResponse> GetMaintenanceByIdAsync(
        GetMaintenanceByIdQuery query, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(query, cancellationToken);
        // Regla 20: el detalle de un registro de un activo borrado se ve igual
        // (historial); por eso IgnoreQueryFilters + !IsDeleted explícito de la raíz.
        var result = await _context.MaintenanceRecords
            .IgnoreQueryFilters(["SoftDelete"])
            .Where(m => !m.IsDeleted && m.MaintenanceRecordId == query.MaintenanceRecordId)
            .Select(m => new GetMaintenanceByIdResponse(
                m.MaintenanceRecordId,
                m.Status,
                m.AssetId,
                m.Asset.InventoryCode,
                m.Asset.Hostname,
                m.Asset.IsDeleted,
                m.MaintenanceType.Code,
                m.MaintenanceType.Name,
                m.PerformedByNavigation != null
                    ? new MaintenanceUserRef(
                        m.PerformedByNavigation.UserId,
                        m.PerformedByNavigation.FirstName + " " + m.PerformedByNavigation.LastName)
                    : null,
                m.ScheduledAt,
                m.StartedAt,
                m.PerformedAt,
                m.NextMaintenanceAt,
                m.IncidentId,
                m.Version,
                m.Description,
                m.PartsUsed,
                m.Cost,
                m.StatusBefore != null ? new MaintenanceStatusRef(m.StatusBefore.Code, m.StatusBefore.Name) : null,
                m.StatusAfter != null ? new MaintenanceStatusRef(m.StatusAfter.Code, m.StatusAfter.Name) : null,
                m.Incident != null
                    ? new MaintenanceIncidentRef(m.Incident.IncidentId, m.Incident.IncidentStatus.Code, m.Incident.Title)
                    : null,
                m.CancelledAt,
                m.CancellationReason,
                m.CreatedAt,
                m.CreatedByNavigation != null
                    ? new MaintenanceUserRef(
                        m.CreatedByNavigation.UserId,
                        m.CreatedByNavigation.FirstName + " " + m.CreatedByNavigation.LastName)
                    : null))
            .FirstOrDefaultAsync(cancellationToken);

        return result ?? throw new KeyNotFoundException("El mantenimiento solicitado no existe.");
    
    }

    
    public async Task<GetMaintenanceScheduleResponse> GetMaintenanceScheduleAsync(
        GetMaintenanceScheduleQuery query, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(query, cancellationToken);
        var windowDays = query.Days ?? ConfiguredWindowDays();
        var now = _timeProvider.GetUtcNow().UtcDateTime; // todo en UTC
        var limit = now.AddDays(windowDays);

        // Regla 20: el calendario es operativo, no historial. Se excluyen registros
        // borrados, activos borrados y activos dados de baja. IgnoreQueryFilters
        // quita también el filtro de Asset, así que !Asset.IsDeleted es explícito.
        var live = _context.MaintenanceRecords
            .IgnoreQueryFilters(["SoftDelete"])
            .Where(m => !m.IsDeleted
                        && !m.Asset.IsDeleted
                        && m.Asset.AssetStatus.Code != AssetStatusCodes.DadoDeBaja);

        var overdue = await live
            .Where(m => m.Status == MaintenanceStatusCodes.Programado && m.ScheduledAt < now)
            .OrderBy(m => m.ScheduledAt).ThenBy(m => m.MaintenanceRecordId)
            .Select(MaintenanceProjections.ListItem)
            .ToListAsync(cancellationToken);

        var upcoming = await live
            .Where(m => m.Status == MaintenanceStatusCodes.Programado
                        && m.ScheduledAt >= now && m.ScheduledAt <= limit)
            .OrderBy(m => m.ScheduledAt).ThenBy(m => m.MaintenanceRecordId)
            .Select(MaintenanceProjections.ListItem)
            .ToListAsync(cancellationToken);

        // Registros no borrados de cualquier tipo que ya cubren al activo.
        var open = _context.MaintenanceRecords
            .IgnoreQueryFilters(["SoftDelete"])
            .Where(m => !m.IsDeleted
                        && (m.Status == MaintenanceStatusCodes.Programado || m.Status == MaintenanceStatusCodes.EnCurso));

        var preventive = _context.MaintenanceRecords
            .IgnoreQueryFilters(["SoftDelete"])
            .Where(m => !m.IsDeleted
                        && m.Status == MaintenanceStatusCodes.Completado
                        && m.MaintenanceType.Code == MaintenanceTypeCodes.Preventivo);

        // Una fila por activo: el ÚLTIMO preventivo completado (por performed_at, luego id).
        // Solo cuenta si su próxima fecha vence dentro de la ventana y el activo no
        // tiene ningún registro PROGRAMADO o EN_CURSO.
        var dueWithoutSchedule = await live
            .Where(m => m.Status == MaintenanceStatusCodes.Completado
                        && m.MaintenanceType.Code == MaintenanceTypeCodes.Preventivo
                        && m.NextMaintenanceAt != null
                        && m.NextMaintenanceAt <= limit
                        && !preventive.Any(o => o.AssetId == m.AssetId
                                                && (o.PerformedAt > m.PerformedAt
                                                    || (o.PerformedAt == m.PerformedAt
                                                        && o.MaintenanceRecordId > m.MaintenanceRecordId)))
                        && !open.Any(o => o.AssetId == m.AssetId))
            .OrderBy(m => m.NextMaintenanceAt).ThenBy(m => m.MaintenanceRecordId)
            .Select(MaintenanceProjections.ListItem)
            .ToListAsync(cancellationToken);

        return new GetMaintenanceScheduleResponse(
            now,
            windowDays,
            overdue,
            upcoming,
            dueWithoutSchedule,
            new MaintenanceScheduleCounts(overdue.Count, upcoming.Count, dueWithoutSchedule.Count));
    
    }

    // La regla de "qué es un técnico" vive en MaintenanceTechnicianRule (la misma
    // que valida performedBy al programar o iniciar); aquí solo se lista.
    
    public async Task<IReadOnlyList<MaintenanceTechnicianResponse>> GetMaintenanceTechniciansAsync(
        GetMaintenanceTechniciansQuery query, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(query, cancellationToken);
        var technicians = await MaintenanceTechnicianRule.ListAsync(_context, _permissions, cancellationToken);
        return technicians.Select(t => new MaintenanceTechnicianResponse(t.UserId, t.FullName)).ToList();
    
    }

    
    public async Task<PagedResult<MaintenanceListItem>> GetMaintenanceAsync(
        GetMaintenanceQuery query, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(query, cancellationToken);
        if (query.AssetId.HasValue)
        {
            var assetId = query.AssetId.Value;
            // Igual que GetIncidents: IgnoreQueryFilters SIN Where(!IsDeleted) a
            // propósito. Un activo borrado lógicamente sigue existiendo y su
            // historial de mantenimiento debe verse; solo un id inexistente es 404.
            var assetExists = await _context.Assets
                .IgnoreQueryFilters(["SoftDelete"])
                .AnyAsync(a => a.AssetId == assetId, cancellationToken);
            if (!assetExists)
            {
                throw new KeyNotFoundException("El activo solicitado no existe.");
            }
        }

        // Items y TotalCount comparten esta misma base filtrada.
        var records = BuildFilteredQuery(_context, query);

        var totalCount = await records.CountAsync(cancellationToken);

        var items = await ApplyPaging(records, query)
            .Select(MaintenanceProjections.ListItem)
            .ToListAsync(cancellationToken);

        return new PagedResult<MaintenanceListItem>(items, query.PageNumber, query.PageSize, totalCount);
    
    }

    
    public async Task<RecordMaintenanceResponse> RecordMaintenanceAsync(
        RecordMaintenanceCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        var userId = _currentUser.UserId ?? throw new UnauthorizedAccessException();
        var performedAt = MaintenanceDates.ToUtc(command.PerformedAt!.Value);
        var startedAt = command.StartedAt is { } started ? MaintenanceDates.ToUtc(started) : performedAt;

        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);

        // 1) El activo es SIEMPRE el primer lock; decisiones con la fila fresca.
        var lockedAsset = await AssetRowLock.LockAsync(_context, command.AssetId, cancellationToken);
        var asset = await MaintenanceGuards.LoadAssetAsync(_context, command.AssetId, cancellationToken);

        MaintenanceGuards.EnsureAssetNotDeleted(asset, "registrar");
        if (lockedAsset.AssetStatusCode == AssetStatusCodes.DadoDeBaja)
        {
            throw new BusinessRuleViolationException(
                "No se puede registrar un mantenimiento sobre un activo dado de baja.");
        }

        // 2) Incidente opcional: del mismo activo, en cualquier estado (solo se vincula).
        if (command.IncidentId is { } incidentId)
        {
            var incidentAssetId = await _context.Incidents
                .Where(i => i.IncidentId == incidentId)
                .Select(i => (long?)i.AssetId)
                .FirstOrDefaultAsync(cancellationToken)
                ?? throw new BusinessRuleViolationException("El incidente especificado no existe.");

            if (incidentAssetId != command.AssetId)
            {
                throw new BusinessRuleViolationException("El incidente indicado no pertenece a este activo.");
            }
        }

        var record = new MaintenanceRecord
        {
            AssetId = command.AssetId,
            MaintenanceTypeId = command.MaintenanceTypeId,
            // SIEMPRE explícito: no se depende del DEFAULT 'PROGRAMADO' de la columna.
            Status = MaintenanceStatusCodes.Completado,
            StartedAt = startedAt,
            PerformedAt = performedAt,
            NextMaintenanceAt = command.NextMaintenanceAt is { } next ? MaintenanceDates.ToUtc(next) : null,
            PerformedBy = command.PerformedBy ?? userId,
            Description = command.Description!.Trim(),
            PartsUsed = string.IsNullOrWhiteSpace(command.PartsUsed) ? null : command.PartsUsed.Trim(),
            Cost = command.Cost,
            IncidentId = command.IncidentId,
            CreatedBy = userId
        };
        _context.MaintenanceRecords.Add(record);

        await _context.SaveChangesAsync(cancellationToken);
        await _context.Entry(record).ReloadAsync(cancellationToken);

        // Proyección explícita (regla 16): sin secretos.
        await _auditLog.LogAsync(
            tableName: "maintenance_records",
            recordId: record.MaintenanceRecordId,
            action: "INSERT",
            oldData: null,
            newData: new
            {
                record.MaintenanceRecordId,
                record.AssetId,
                record.MaintenanceTypeId,
                Status = MaintenanceStatusCodes.Completado,
                record.StartedAt,
                record.PerformedAt,
                record.NextMaintenanceAt,
                record.PerformedBy,
                record.Description,
                record.PartsUsed,
                record.Cost,
                record.IncidentId,
                Retroactive = true,
                AssetStatus = lockedAsset.AssetStatusCode
            },
            cancellationToken);

        await transaction.CommitAsync(cancellationToken);

        return new RecordMaintenanceResponse(
            record.MaintenanceRecordId, record.Status, record.AssetId, record.PerformedAt!.Value, record.Version);
    
    }

    
    public async Task<ScheduleMaintenanceResponse> ScheduleMaintenanceAsync(
        ScheduleMaintenanceCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        return await _transactions.RunAsync<ScheduleMaintenanceResponse>(async () =>
        {
            var userId = _currentUser.UserId ?? throw new UnauthorizedAccessException();

            var record = new MaintenanceRecord
            {
                AssetId = command.AssetId,
                MaintenanceTypeId = command.MaintenanceTypeId,
                // SIEMPRE explícito: no se depende del DEFAULT de la columna.
                Status = MaintenanceStatusCodes.Programado,
                ScheduledAt = MaintenanceDates.ToUtc(command.ScheduledAt!.Value),
                PerformedBy = command.PerformedBy,
                Description = string.IsNullOrWhiteSpace(command.Description) ? null : command.Description.Trim(),
                CreatedBy = userId
            };

            _context.MaintenanceRecords.Add(record);
            await _context.SaveChangesAsync(cancellationToken);

            var assetStatusCode = await _context.Assets
                .Where(a => a.AssetId == record.AssetId)
                .Select(a => a.AssetStatus.Code)
                .FirstAsync(cancellationToken);

            await _auditLog.LogAsync(
                tableName: "maintenance_records",
                recordId: record.MaintenanceRecordId,
                action: "INSERT",
                oldData: null,
                newData: new
                {
                    record.MaintenanceRecordId,
                    record.AssetId,
                    record.MaintenanceTypeId,
                    record.Status,
                    record.ScheduledAt,
                    record.PerformedBy,
                    record.Description,
                    record.Version
                },
                cancellationToken);

            if (_notifier is not null)
            await _notifier.AddAsync(
                NotificationTypes.MaintenanceScheduled,
                new NotificationContext(userId, MaintenanceId: record.MaintenanceRecordId, AssetId: record.AssetId),
                "Mantenimiento programado",
                record.Description ?? $"Mantenimiento #{record.MaintenanceRecordId}",
                $"/maintenance/{record.MaintenanceRecordId}",
                cancellationToken);

            return new ScheduleMaintenanceResponse(
                record.MaintenanceRecordId,
                record.Status,
                record.AssetId,
                assetStatusCode,
                record.ScheduledAt!.Value,
                record.Version);
    
        }, cancellationToken);
    }

    
    public async Task<StartDirectMaintenanceResponse> StartDirectMaintenanceAsync(
        StartDirectMaintenanceCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        var result = await MaintenanceStartFlow.ExecuteAsync(
            _context, _currentUser, _auditLog, _assetStatusChanger,
            new MaintenanceStartRequest(
                command.AssetId, MaintenanceRecordId: null, ExpectedVersion: 0,
                command.MaintenanceTypeId, command.PerformedBy, command.Description, command.IncidentId),
            cancellationToken);

        return new StartDirectMaintenanceResponse(
            result.MaintenanceRecordId, MaintenanceStatusCodes.EnCurso,
            result.AssetId, result.AssetStatusCode, result.StartedAt, result.Version);
    
    }

    
    public async Task<StartMaintenanceResponse> StartMaintenanceAsync(
        StartMaintenanceCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        // Solo se lee el id del activo (sin lock); el lock y todo lo demás ocurren
        // dentro de MaintenanceStartFlow, con el activo SIEMPRE primero.
        var assetId = await MaintenanceGuards.ReadAssetIdAsync(
            _context, command.MaintenanceRecordId, cancellationToken);

        var result = await MaintenanceStartFlow.ExecuteAsync(
            _context, _currentUser, _auditLog, _assetStatusChanger,
            new MaintenanceStartRequest(
                assetId, command.MaintenanceRecordId, command.ExpectedVersion,
                MaintenanceTypeId: null, PerformedBy: null, Description: null, command.IncidentId),
            cancellationToken);

        return new StartMaintenanceResponse(
            result.MaintenanceRecordId, MaintenanceStatusCodes.EnCurso,
            result.AssetId, result.AssetStatusCode, result.StartedAt, result.Version);
    
    }

    
    public async Task<UpdateMaintenanceResponse> UpdateMaintenanceAsync(
        UpdateMaintenanceCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        return await _transactions.RunAsync<UpdateMaintenanceResponse>(async () =>
        {
            var userId = _currentUser.UserId ?? throw new UnauthorizedAccessException();

            var record = await MaintenanceGuards.LoadRecordAsync(_context, command.MaintenanceRecordId, cancellationToken);

            // Concurrencia optimista: la versión que vio el cliente debe coincidir con la
            // actual aunque los datos enviados sean idénticos (regla 15).
            MaintenanceGuards.EnsureVersion(record, command.ExpectedVersion);

            // Regla 20: operar sobre algo cuyo activo está borrado es 400, nunca 404/500.
            var asset = await MaintenanceGuards.LoadAssetAsync(_context, record.AssetId, cancellationToken);
            MaintenanceGuards.EnsureAssetNotDeleted(asset, "editar");

            if (record.Status is not (MaintenanceStatusCodes.Programado or MaintenanceStatusCodes.EnCurso))
            {
                throw new BusinessRuleViolationException(
                    "Un mantenimiento completado o cancelado no se puede editar.");
            }

            var isScheduled = record.Status == MaintenanceStatusCodes.Programado;

            // 1) Campos solo editables en PROGRAMADO: un valor DISTINTO en EN_CURSO es 400.
            DateTime? newScheduledAt = null;
            if (command.ScheduledAt is { } requestedSchedule)
            {
                var utc = MaintenanceDates.ToUtc(requestedSchedule);
                if (record.ScheduledAt != utc)
                {
                    RejectIfNotScheduled(isScheduled, "scheduledAt");
                    newScheduledAt = utc;
                }
            }

            long? newTypeId = null;
            if (command.MaintenanceTypeId is { } requestedType && requestedType != record.MaintenanceTypeId)
            {
                RejectIfNotScheduled(isScheduled, "maintenanceTypeId");

                // MaintenanceType es un catálogo exento del filtro: !IsDeleted explícito.
                var typeExists = await _context.MaintenanceTypes.AnyAsync(
                    t => t.MaintenanceTypeId == requestedType && !t.IsDeleted, cancellationToken);
                if (!typeExists)
                {
                    throw new BusinessRuleViolationException("El tipo de mantenimiento especificado no existe.");
                }

                newTypeId = requestedType;
            }

            // 2) Campos editables en ambos estados. Mismas reglas que Schedule, solo si cambian.
            var performedByChanged = command.PerformedBy != record.PerformedBy;
            if (performedByChanged
                && command.PerformedBy is { } technicianId
                && !await MaintenanceTechnicianRule.IsValidAsync(_context, _permissions, technicianId, cancellationToken))
            {
                throw new BusinessRuleViolationException(MaintenanceTechnicianRule.InvalidMessage);
            }

            var description = string.IsNullOrWhiteSpace(command.Description) ? null : command.Description.Trim();
            var descriptionChanged = description != record.Description;

            // Regla 15: sin cambios reales no hay UPDATE, ni versión nueva, ni auditoría.
            if (newScheduledAt is null && newTypeId is null && !performedByChanged && !descriptionChanged)
            {
                return new UpdateMaintenanceResponse(record.MaintenanceRecordId, record.Status, record.Version);
            }

            // Snapshots explícitos (sin secretos), "antes" ANTES de mutar.
            var before = new
            {
                record.ScheduledAt,
                record.MaintenanceTypeId,
                record.PerformedBy,
                record.Description,
                record.Version
            };

            if (newScheduledAt is not null)
            {
                record.ScheduledAt = newScheduledAt;
            }

            if (newTypeId is not null)
            {
                record.MaintenanceTypeId = newTypeId.Value;
            }

            record.PerformedBy = command.PerformedBy;
            record.Description = description;
            record.UpdatedBy = userId;

            await _context.SaveChangesAsync(cancellationToken);
            await _context.Entry(record).ReloadAsync(cancellationToken);

            await _auditLog.LogAsync(
                tableName: "maintenance_records",
                recordId: record.MaintenanceRecordId,
                action: "UPDATE",
                oldData: before,
                newData: new
                {
                    record.ScheduledAt,
                    record.MaintenanceTypeId,
                    record.PerformedBy,
                    record.Description,
                    record.Version
                },
                cancellationToken);

            return new UpdateMaintenanceResponse(record.MaintenanceRecordId, record.Status, record.Version);
    
        }, cancellationToken);
    }

}
