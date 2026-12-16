using FluentValidation;
using Microsoft.EntityFrameworkCore;
using TecnmInventario.Api.Common.Audit;
using TecnmInventario.Api.Common.Behaviors;
using TecnmInventario.Api.Common.Domain;
using TecnmInventario.Api.Common.Errors;
using TecnmInventario.Api.Common.Notifications;
using TecnmInventario.Api.Common.Pagination;
using TecnmInventario.Api.Common.Security;
using TecnmInventario.Api.Core.Entities;
using TecnmInventario.Api.Data;
using TecnmInventario.Api.Modules.Locations;

namespace TecnmInventario.Api.Modules.InventorySessions;

public sealed class InventorySessionsService
{
    private readonly TecnmInventarioDbContext _context;
    private readonly ICurrentUserService _currentUser;
    private readonly IAuditLogService _auditLog;
    private readonly IValidationRunner _validation;
    private readonly ITransactionRunner _transactions;
    private readonly INotifier? _notifier;

    public InventorySessionsService(
        TecnmInventarioDbContext context,
        ICurrentUserService currentUser,
        IAuditLogService auditLog,
        IValidationRunner validation,
        ITransactionRunner transactions,
        INotifier? notifier = null)
    {
        _context = context;
        _currentUser = currentUser;
        _auditLog = auditLog;
        _validation = validation;
        _transactions = transactions;
        _notifier = notifier;
    }

    
    public async Task<AdjustInventoryRecordResponse> AdjustInventoryRecordAsync(
        AdjustInventoryRecordCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        return await _transactions.RunAsync<AdjustInventoryRecordResponse>(async () =>
        {
            var userId = _currentUser.UserId ?? throw new UnauthorizedAccessException();

            var record = await _context.InventoryRecords
                .Include(r => r.InventorySession)
                .Include(r => r.Asset)
                .FirstOrDefaultAsync(r => r.InventoryRecordId == command.InventoryRecordId
                    && r.InventorySessionId == command.InventorySessionId, cancellationToken)
                ?? throw new KeyNotFoundException("El renglón del conteo no existe.");

            if (record.InventorySession.Status != InventorySessionStatusCodes.Cerrada)
                throw new BusinessRuleViolationException("Los ajustes se aplican con el conteo cerrado.");

            if (record.Adjustment is not null)
                throw new BusinessRuleViolationException("Ese renglón ya fue conciliado.");

            var status = InventoryRecordStatusCodes.Of(record.CheckedAt, record.Found, record.ExpectedLocationId, record.LocationFoundId);
            if (!InventoryRecordStatusCodes.NeedsAdjustment(status))
                throw new BusinessRuleViolationException("Ese equipo se encontró en su lugar; no requiere ajuste.");

            switch (command.Adjustment)
            {
                case InventoryAdjustmentCodes.Movimiento:
                    if (status == InventoryRecordStatusCodes.NoEncontrado)
                        throw new BusinessRuleViolationException("Un equipo no encontrado no se puede mover.");
                    if (record.Asset.CurrentLocationId != record.LocationFoundId)
                        throw new BusinessRuleViolationException(
                            "Primero registra el movimiento del equipo a la ubicación donde se encontró.");
                    break;

                case InventoryAdjustmentCodes.Incidente:
                    if (status != InventoryRecordStatusCodes.NoEncontrado)
                        throw new BusinessRuleViolationException("El incidente aplica solo a equipos no encontrados.");
                    var incidentAssetId = await _context.Incidents
                        .Where(i => i.IncidentId == command.IncidentId)
                        .Select(i => (long?)i.AssetId)
                        .FirstOrDefaultAsync(cancellationToken);
                    if (incidentAssetId != record.AssetId)
                        throw new BusinessRuleViolationException("El incidente no existe o es de otro equipo.");
                    break;
            }

            _context.Entry(record).Property(r => r.Version).OriginalValue = command.ExpectedVersion;
            record.Adjustment = command.Adjustment;
            record.AdjustedAt = DateTime.UtcNow;
            record.AdjustedBy = userId;
            record.IncidentId = command.Adjustment == InventoryAdjustmentCodes.Incidente ? command.IncidentId : null;
            record.UpdatedBy = userId;

            await _context.SaveChangesAsync(cancellationToken);
            await _context.Entry(record).ReloadAsync(cancellationToken);

            await _auditLog.LogAsync(
                tableName: "inventory_records",
                recordId: record.InventoryRecordId,
                action: "UPDATE",
                oldData: new { Status = status, Adjustment = (string?)null },
                newData: new { record.Adjustment, record.IncidentId, record.AssetId },
                cancellationToken);

            return new AdjustInventoryRecordResponse(record.InventoryRecordId, record.Adjustment!, record.Version);
    
        }, cancellationToken);
    }

    
    public async Task<CancelInventorySessionResponse> CancelInventorySessionAsync(
        CancelInventorySessionCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        return await _transactions.RunAsync<CancelInventorySessionResponse>(async () =>
        {
            var userId = _currentUser.UserId ?? throw new UnauthorizedAccessException();

            var session = await _context.InventorySessions
                .FirstOrDefaultAsync(s => s.InventorySessionId == command.InventorySessionId, cancellationToken)
                ?? throw new KeyNotFoundException("El conteo solicitado no existe.");

            if (session.Version != command.ExpectedVersion)
                throw new DbUpdateConcurrencyException("El conteo fue modificado por otra persona.");

            if (session.Status != InventorySessionStatusCodes.Abierta)
                throw new BusinessRuleViolationException("Solo se puede cancelar un conteo abierto.");

            _context.Entry(session).Property(s => s.Version).OriginalValue = command.ExpectedVersion;
            session.Status = InventorySessionStatusCodes.Cancelada;
            session.EndedAt = DateTime.UtcNow;
            session.UpdatedBy = userId;

            await _context.SaveChangesAsync(cancellationToken);
            await _context.Entry(session).ReloadAsync(cancellationToken);

            await _auditLog.LogAsync(
                tableName: "inventory_sessions",
                recordId: session.InventorySessionId,
                action: "UPDATE",
                oldData: new { Status = InventorySessionStatusCodes.Abierta },
                newData: new { session.Status, session.EndedAt, Reason = command.Reason.Trim(), session.Version },
                cancellationToken);

            return new CancelInventorySessionResponse(session.InventorySessionId, session.Status, session.Version);
    
        }, cancellationToken);
    }

    
    public async Task<CloseInventorySessionResponse> CloseInventorySessionAsync(
        CloseInventorySessionCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        return await _transactions.RunAsync<CloseInventorySessionResponse>(async () =>
        {
            var userId = _currentUser.UserId ?? throw new UnauthorizedAccessException();

            var session = await _context.InventorySessions
                .FirstOrDefaultAsync(s => s.InventorySessionId == command.InventorySessionId, cancellationToken)
                ?? throw new KeyNotFoundException("El conteo solicitado no existe.");

            if (session.Status != InventorySessionStatusCodes.Abierta)
                throw new BusinessRuleViolationException("El conteo ya está cerrado.");

            var pending = await _context.InventoryRecords
                .Where(r => r.InventorySessionId == session.InventorySessionId && r.CheckedAt == null)
                .ToListAsync(cancellationToken);

            var now = DateTime.UtcNow;
            foreach (var record in pending)
            {
                record.Found = false;
                record.CheckedAt = now;
                record.CheckedBy = userId;
                record.Notes ??= "Sin revisar al cerrar el conteo";
                record.UpdatedBy = userId;
            }

            _context.Entry(session).Property(s => s.Version).OriginalValue = command.ExpectedVersion;
            session.Status = InventorySessionStatusCodes.Cerrada;
            session.EndedAt = now;
            session.UpdatedBy = userId;

            await _context.SaveChangesAsync(cancellationToken);
            await _context.Entry(session).ReloadAsync(cancellationToken);

            await _auditLog.LogAsync(
                tableName: "inventory_sessions",
                recordId: session.InventorySessionId,
                action: "UPDATE",
                oldData: new { Status = InventorySessionStatusCodes.Abierta },
                newData: new { session.Status, session.EndedAt, PendingMarkedNotFound = pending.Count },
                cancellationToken);

            if (_notifier is not null)
            {
                // Resumen para los ADMIN y, a cada persona que contó, solo las suyas.
                var byChecker = await _context.InventoryRecords
                    .Where(r => r.InventorySessionId == session.InventorySessionId && r.Found == false)
                    .GroupBy(r => r.CheckedBy)
                    .Select(g => new { CheckedBy = g.Key, Count = g.Count() })
                    .ToListAsync(cancellationToken);
                var link = $"/inventory/{session.InventorySessionId}";

                if (byChecker.Count > 0)
                    await _notifier.AddAsync(
                        NotificationTypes.InventoryDifferences,
                        new NotificationContext(userId),
                        "Diferencias en el levantamiento",
                        $"{session.Name}: {byChecker.Sum(c => c.Count)} equipo(s) con diferencia.",
                        link,
                        cancellationToken);

                foreach (var checker in byChecker.Where(c => c.CheckedBy is not null))
                    await _notifier.AddAsync(
                        NotificationTypes.InventoryDifferences,
                        new NotificationContext(userId, CheckedById: checker.CheckedBy),
                        "Diferencias en tu conteo",
                        $"{session.Name}: {checker.Count} equipo(s) que revisaste con diferencia.",
                        link,
                        cancellationToken);
            }

            return new CloseInventorySessionResponse(session.InventorySessionId, session.Status, pending.Count, session.Version);
    
        }, cancellationToken);
    }

    
    public async Task<CreateInventorySessionResponse> CreateInventorySessionAsync(
        CreateInventorySessionCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        return await _transactions.RunAsync<CreateInventorySessionResponse>(async () =>
        {
            var userId = _currentUser.UserId ?? throw new UnauthorizedAccessException();

            var locationIds = await LocationTree.DescendantsAndSelfAsync(_context, command.LocationId, cancellationToken);
            if (locationIds.Count == 0)
                throw new BusinessRuleViolationException("La ubicación especificada no existe.");

            // Dos conteos abiertos sobre la misma área se pisarían.
            var busy = await _context.InventorySessions.AnyAsync(
                s => s.Status == InventorySessionStatusCodes.Abierta && s.LocationId == command.LocationId, cancellationToken);
            if (busy)
                throw new BusinessRuleViolationException("Ya hay un conteo abierto para esa ubicación; ciérralo antes de abrir otro.");

            var session = new InventorySession
            {
                Name = command.Name.Trim(),
                LocationId = command.LocationId,
                Status = InventorySessionStatusCodes.Abierta,
                StartedAt = DateTime.UtcNow,
                CreatedBy = userId,
                UpdatedBy = userId,
                Version = 1
            };
            _context.InventorySessions.Add(session);
            await _context.SaveChangesAsync(cancellationToken);

            // En la BD y de una vez: un edificio puede tener decenas de miles de equipos.
            var ids = locationIds.ToArray();
            var expected = await _context.Database.ExecuteSqlAsync($"""
                INSERT INTO inventario.inventory_records
                    (inventory_session_id, asset_id, expected_location_id, found, created_by, updated_by, version)
                SELECT {session.InventorySessionId}, a.asset_id, a.current_location_id, false, {userId}, {userId}, 1
                FROM inventario.assets a
                JOIN inventario.asset_statuses s ON s.asset_status_id = a.asset_status_id
                WHERE NOT a.is_deleted AND s.code <> {AssetStatusCodes.DadoDeBaja} AND a.current_location_id = ANY({ids})
                """, cancellationToken);

            await _auditLog.LogAsync(
                tableName: "inventory_sessions",
                recordId: session.InventorySessionId,
                action: "INSERT",
                oldData: null,
                newData: new { session.InventorySessionId, session.Name, session.LocationId, ExpectedAssets = expected },
                cancellationToken);

            return new CreateInventorySessionResponse(session.InventorySessionId, session.Name, expected, session.Version);
    
        }, cancellationToken);
    }

    
    public async Task<InventorySessionDetail> GetInventorySessionByIdAsync(
        GetInventorySessionByIdQuery query, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(query, cancellationToken);
        var session = await _context.InventorySessions.AsNoTracking()
            .Where(s => s.InventorySessionId == query.InventorySessionId)
            .Select(s => new
            {
                s.InventorySessionId, s.Name, s.LocationId,
                LocationName = s.Location != null ? s.Location.Name : null,
                s.Status, s.StartedAt, s.EndedAt, s.Version
            })
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new KeyNotFoundException("El conteo solicitado no existe.");

        // Posición en DisplayOrder; mismas reglas que InventoryRecordStatusCodes.Of, pero en SQL.
        var ranked = _context.InventoryRecords.AsNoTracking()
            .Where(r => r.InventorySessionId == session.InventorySessionId)
            .Select(r => new
            {
                Record = r,
                Rank = r.CheckedAt == null ? 0
                    : !r.Found ? 3
                    : r.ExpectedLocationId == null ? 2
                    : r.LocationFoundId == null || r.LocationFoundId == r.ExpectedLocationId ? 4 : 1
            });

        var counts = await ranked.GroupBy(x => x.Rank)
            .Select(g => new { Rank = g.Key, Total = g.Count(), Unadjusted = g.Count(x => x.Record.Adjustment == null) })
            .ToListAsync(cancellationToken);
        var summary = counts.ToDictionary(c => InventoryRecordStatusCodes.DisplayOrder[c.Rank], c => c.Total);
        var toReconcile = counts
            .Where(c => InventoryRecordStatusCodes.NeedsAdjustment(InventoryRecordStatusCodes.DisplayOrder[c.Rank]))
            .Sum(c => c.Unadjusted);

        if (query.Status is not null)
        {
            var rank = InventoryRecordStatusCodes.DisplayOrder.ToList().IndexOf(query.Status);
            ranked = ranked.Where(x => x.Rank == rank);
        }
        var totalCount = query.Status is null ? summary.Values.Sum() : summary.GetValueOrDefault(query.Status);

        var rows = await ranked
            .OrderBy(x => x.Rank).ThenBy(x => x.Record.Asset.InventoryCode)
            .Skip((query.PageNumber - 1) * query.PageSize)
            .Take(query.PageSize)
            .Select(x => x.Record)
            .Select(r => new
            {
                r.InventoryRecordId, r.AssetId, r.Asset.InventoryCode,
                AssetTypeName = r.Asset.Model.AssetType.Name,
                AssetStatusCode = r.Asset.AssetStatus.Code,
                AssetVersion = r.Asset.Version,
                r.Asset.CurrentLocationId,
                r.ExpectedLocationId,
                ExpectedLocationName = r.ExpectedLocation != null ? r.ExpectedLocation.Name : null,
                r.LocationFoundId,
                LocationFoundName = r.LocationFound != null ? r.LocationFound.Name : null,
                r.Found, r.CheckedAt,
                CheckedByUsername = _context.AppUsers.Where(u => u.UserId == r.CheckedBy).Select(u => u.Username).FirstOrDefault(),
                r.Notes, r.Adjustment, r.IncidentId, r.Version
            })
            .ToListAsync(cancellationToken);

        var records = rows.Select(r => new InventoryRecordItem(
                r.InventoryRecordId, r.AssetId, r.InventoryCode, r.AssetTypeName,
                r.AssetStatusCode, r.AssetVersion, r.CurrentLocationId,
                r.ExpectedLocationId, r.ExpectedLocationName, r.LocationFoundId, r.LocationFoundName,
                InventoryRecordStatusCodes.Of(r.CheckedAt, r.Found, r.ExpectedLocationId, r.LocationFoundId),
                r.CheckedAt, r.CheckedByUsername, r.Notes, r.Adjustment, r.IncidentId, r.Version))
            .ToList();

        return new InventorySessionDetail(
            session.InventorySessionId, session.Name, session.LocationId, session.LocationName,
            session.Status, session.StartedAt, session.EndedAt, summary, toReconcile,
            new PagedResult<InventoryRecordItem>(records, query.PageNumber, query.PageSize, totalCount), session.Version);
    
    }

    
    public async Task<PagedResult<InventorySessionSummary>> GetInventorySessionsAsync(
        GetInventorySessionsQuery query, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(query, cancellationToken);
        var sessions = _context.InventorySessions.AsNoTracking();
        var totalCount = await sessions.CountAsync(cancellationToken);

        var items = await sessions
            .OrderByDescending(s => s.StartedAt)
            .Skip((query.PageNumber - 1) * query.PageSize)
            .Take(query.PageSize)
            .Select(s => new InventorySessionSummary(
                s.InventorySessionId,
                s.Name,
                s.Location != null ? s.Location.Name : null,
                s.Status,
                s.StartedAt,
                s.EndedAt,
                s.InventoryRecords.Count,
                s.InventoryRecords.Count(r => r.CheckedAt != null),
                s.InventoryRecords.Count(r => r.CheckedAt != null && r.Found),
                s.CreatedByNavigation != null ? s.CreatedByNavigation.Username : null))
            .ToListAsync(cancellationToken);

        return new PagedResult<InventorySessionSummary>(items, query.PageNumber, query.PageSize, totalCount);
    
    }

    
    public async Task<MarkInventoryRecordNotFoundResponse> MarkInventoryRecordNotFoundAsync(
        MarkInventoryRecordNotFoundCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        return await _transactions.RunAsync<MarkInventoryRecordNotFoundResponse>(async () =>
        {
            var userId = _currentUser.UserId ?? throw new UnauthorizedAccessException();

            var record = await _context.InventoryRecords
                .Include(r => r.InventorySession)
                .FirstOrDefaultAsync(r => r.InventoryRecordId == command.InventoryRecordId
                    && r.InventorySessionId == command.InventorySessionId, cancellationToken)
                ?? throw new KeyNotFoundException("El renglón del conteo no existe.");

            if (record.InventorySession.Status != InventorySessionStatusCodes.Abierta)
                throw new BusinessRuleViolationException("El conteo ya está cerrado.");

            // Un sobrante (no estaba en la lista) se corrige quitándolo, no marcándolo como faltante.
            if (record.ExpectedLocationId is null)
                throw new BusinessRuleViolationException("Ese equipo no estaba en la lista esperada.");

            var previous = new { record.Found, record.LocationFoundId, record.CheckedAt };

            _context.Entry(record).Property(r => r.Version).OriginalValue = command.ExpectedVersion;
            record.Found = false;
            record.LocationFoundId = null;
            record.CheckedAt = DateTime.UtcNow;
            record.CheckedBy = userId;
            record.UpdatedBy = userId;

            await _context.SaveChangesAsync(cancellationToken);
            await _context.Entry(record).ReloadAsync(cancellationToken);

            await _auditLog.LogAsync(
                tableName: "inventory_records",
                recordId: record.InventoryRecordId,
                action: "UPDATE",
                oldData: previous,
                newData: new { record.Found, Status = InventoryRecordStatusCodes.NoEncontrado },
                cancellationToken);

            return new MarkInventoryRecordNotFoundResponse(record.InventoryRecordId, InventoryRecordStatusCodes.NoEncontrado, record.Version);
    
        }, cancellationToken);
    }

    
    public async Task<ScanInventoryAssetResponse> ScanInventoryAssetAsync(
        ScanInventoryAssetCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        return await _transactions.RunAsync<ScanInventoryAssetResponse>(async () =>
        {
            var userId = _currentUser.UserId ?? throw new UnauthorizedAccessException();

            var session = await _context.InventorySessions
                .FirstOrDefaultAsync(s => s.InventorySessionId == command.InventorySessionId, cancellationToken)
                ?? throw new KeyNotFoundException("El conteo solicitado no existe.");
            if (session.Status != InventorySessionStatusCodes.Abierta)
                throw new BusinessRuleViolationException("El conteo ya está cerrado.");

            var locationFoundId = command.LocationFoundId ?? session.LocationId;
            if (locationFoundId.HasValue
                && !await _context.Locations.AnyAsync(l => l.LocationId == locationFoundId.Value, cancellationToken))
                throw new BusinessRuleViolationException("La ubicación indicada no existe.");

            var code = command.InventoryCode.Trim().ToUpper();
            var asset = await _context.Assets
                .Where(a => !a.IsDeleted && a.InventoryCode.ToUpper() == code)
                .Select(a => new { a.AssetId, a.InventoryCode, StatusCode = a.AssetStatus.Code })
                .FirstOrDefaultAsync(cancellationToken)
                ?? throw new KeyNotFoundException(
                    $"No hay ningún activo con el código {command.InventoryCode.Trim()}. Si es un equipo nuevo, regístralo primero en Activos.");

            var record = await _context.InventoryRecords.FirstOrDefaultAsync(
                r => r.InventorySessionId == session.InventorySessionId && r.AssetId == asset.AssetId, cancellationToken);

            if (record is { CheckedAt: not null, Found: true })
            {
                return new ScanInventoryAssetResponse(
                    record.InventoryRecordId, asset.AssetId, asset.InventoryCode,
                    InventoryRecordStatusCodes.Of(record.CheckedAt, record.Found, record.ExpectedLocationId, record.LocationFoundId),
                    AlreadyChecked: true, asset.StatusCode);
            }

            var notes = string.IsNullOrWhiteSpace(command.Notes) ? null : command.Notes.Trim();
            var isNew = record is null;

            if (record is null)
            {
                // Sobrante: apareció en el área pero no estaba en la lista esperada.
                record = new InventoryRecord
                {
                    InventorySessionId = session.InventorySessionId,
                    AssetId = asset.AssetId,
                    ExpectedLocationId = null,
                    CreatedBy = userId,
                    Version = 1
                };
                _context.InventoryRecords.Add(record);
            }

            record.Found = true;
            record.LocationFoundId = locationFoundId;
            record.CheckedAt = DateTime.UtcNow;
            record.CheckedBy = userId;
            record.Notes = notes ?? record.Notes;
            record.UpdatedBy = userId;

            await _context.SaveChangesAsync(cancellationToken);
            if (!isNew) await _context.Entry(record).ReloadAsync(cancellationToken);

            var status = InventoryRecordStatusCodes.Of(record.CheckedAt, record.Found, record.ExpectedLocationId, record.LocationFoundId);

            await _auditLog.LogAsync(
                tableName: "inventory_records",
                recordId: record.InventoryRecordId,
                action: isNew ? "INSERT" : "UPDATE",
                oldData: null,
                newData: new { record.InventorySessionId, record.AssetId, record.Found, record.LocationFoundId, Status = status },
                cancellationToken);

            return new ScanInventoryAssetResponse(
                record.InventoryRecordId, asset.AssetId, asset.InventoryCode, status, AlreadyChecked: false, asset.StatusCode);
    
        }, cancellationToken);
    }

}
