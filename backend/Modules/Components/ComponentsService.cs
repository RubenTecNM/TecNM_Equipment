using Microsoft.EntityFrameworkCore;
using TecnmInventario.Api.Common.Audit;
using TecnmInventario.Api.Common.Behaviors;
using TecnmInventario.Api.Common.Deletion;
using TecnmInventario.Api.Common.Errors;
using TecnmInventario.Api.Common.Security;
using TecnmInventario.Api.Core.Entities;
using TecnmInventario.Api.Data;
using TecnmInventario.Api.Modules.Components;

namespace TecnmInventario.Api.Modules.Components;

public sealed class ComponentsService
{
    private readonly TecnmInventarioDbContext _context;
    private readonly ICurrentUserService _currentUser;
    private readonly IAuditLogService _auditLog;
    private readonly ISoftDeleteAuditor _softDeleteAuditor;
    private readonly IValidationRunner _validation;
    private readonly ITransactionRunner _transactions;

    public ComponentsService(
        TecnmInventarioDbContext context,
        ICurrentUserService currentUser,
        IAuditLogService auditLog,
        ISoftDeleteAuditor softDeleteAuditor,
        IValidationRunner validation,
        ITransactionRunner transactions)
    {
        _context = context;
        _currentUser = currentUser;
        _auditLog = auditLog;
        _softDeleteAuditor = softDeleteAuditor;
        _validation = validation;
        _transactions = transactions;
    }


    public async Task<ComponentWriteResponse> AddComponentAsync(
        AddComponentCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        return await _transactions.RunAsync<ComponentWriteResponse>(async () =>
        {
            await ComponentRules.EnsureAssetInMaintenanceAsync(_context, command.AssetId, cancellationToken);

            var now = DateTime.UtcNow;
            var component = new AssetComponent
            {
                AssetId = command.AssetId,
                ComponentTypeId = command.ComponentTypeId,
                Description = ComponentRules.NullIfBlank(command.Description),
                SerialNumber = ComponentRules.NullIfBlank(command.SerialNumber),
                InstalledAt = command.InstalledAt?.ToUniversalTime() ?? now,
                CreatedAt = now,
                UpdatedAt = now,
                CreatedBy = _currentUser.UserId,
                Version = 1
            };

            _context.AssetComponents.Add(component);
            await _context.SaveChangesAsync(cancellationToken);

            await _auditLog.LogAsync(
                tableName: "asset_components",
                recordId: component.AssetComponentId,
                action: "INSERT",
                oldData: null,
                newData: ComponentRules.Snapshot(component),
                cancellationToken);

            return new ComponentWriteResponse(component.AssetComponentId, component.Version);

        }, cancellationToken);
    }


    public async Task<ComponentWriteResponse> DeleteComponentAsync(
        DeleteComponentCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        return await _transactions.RunAsync<ComponentWriteResponse>(async () =>
        {
            var component = await ComponentRules.LoadAsync(
                _context, command.AssetId, command.AssetComponentId, command.ExpectedVersion, cancellationToken);

            await _softDeleteAuditor.DeleteAsync(
                component,
                recordId: component.AssetComponentId,
                expectedVersion: command.ExpectedVersion,
                tableName: "asset_components",
                snapshotBeforeDelete: ComponentRules.Snapshot(component),
                cancellationToken);

            return new ComponentWriteResponse(component.AssetComponentId, component.Version);

        }, cancellationToken);
    }


    public async Task<IReadOnlyList<GetAssetComponentsResponse>> GetAssetComponentsAsync(
        GetAssetComponentsQuery query, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(query, cancellationToken);
        if (!await _context.Assets.AnyAsync(a => a.AssetId == query.AssetId && !a.IsDeleted, cancellationToken))
        {
            throw new KeyNotFoundException("El activo solicitado no existe.");
        }

        var components = _context.AssetComponents.AsNoTracking().Where(c => c.AssetId == query.AssetId);
        if (!query.IncludeRemoved)
        {
            components = components.Where(c => c.RemovedAt == null);
        }

        // Por equipo son pocas filas: sin paginar.
        return await components
            .OrderBy(c => c.RemovedAt != null)
            .ThenBy(c => c.ComponentType.Name)
            .ThenByDescending(c => c.InstalledAt)
            .Select(c => new GetAssetComponentsResponse(
                c.AssetComponentId,
                c.ComponentTypeId,
                c.ComponentType.Code,
                c.ComponentType.Name,
                c.Description,
                c.SerialNumber,
                c.InstalledAt,
                c.RemovedAt,
                c.Version))
            .ToListAsync(cancellationToken);

    }


    public async Task<ComponentWriteResponse> RemoveComponentAsync(
        RemoveComponentCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        return await _transactions.RunAsync<ComponentWriteResponse>(async () =>
        {
            await ComponentRules.EnsureAssetInMaintenanceAsync(_context, command.AssetId, cancellationToken);
            var component = await ComponentRules.LoadAsync(
                _context, command.AssetId, command.AssetComponentId, command.ExpectedVersion, cancellationToken);

            if (component.RemovedAt is not null)
            {
                throw new BusinessRuleViolationException("Ese componente ya fue retirado.");
            }

            var removedAt = command.RemovedAt?.ToUniversalTime() ?? DateTime.UtcNow;
            if (removedAt < component.InstalledAt)
            {
                throw new BusinessRuleViolationException("La fecha de retiro no puede ser anterior a la instalación.");
            }

            var before = ComponentRules.Snapshot(component);
            _context.Entry(component).Property(c => c.Version).OriginalValue = command.ExpectedVersion;
            component.RemovedAt = removedAt;
            component.UpdatedBy = _currentUser.UserId;

            await _context.SaveChangesAsync(cancellationToken);
            await _context.Entry(component).ReloadAsync(cancellationToken);

            await _auditLog.LogAsync(
                tableName: "asset_components",
                recordId: component.AssetComponentId,
                action: "UPDATE",
                oldData: before,
                newData: ComponentRules.Snapshot(component),
                cancellationToken);

            return new ComponentWriteResponse(component.AssetComponentId, component.Version);

        }, cancellationToken);
    }


    public async Task<ComponentWriteResponse> ReplaceComponentAsync(
        ReplaceComponentCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        return await _transactions.RunAsync<ComponentWriteResponse>(async () =>
        {
            await ComponentRules.EnsureAssetInMaintenanceAsync(_context, command.AssetId, cancellationToken);
            var old = await ComponentRules.LoadAsync(
                _context, command.AssetId, command.AssetComponentId, command.ExpectedVersion, cancellationToken);

            if (old.RemovedAt is not null)
            {
                throw new BusinessRuleViolationException("Ese componente ya fue retirado; agrega uno nuevo en su lugar.");
            }

            var now = DateTime.UtcNow;
            var replacedAt = command.ReplacedAt?.ToUniversalTime() ?? now;
            if (replacedAt < old.InstalledAt)
            {
                throw new BusinessRuleViolationException("La fecha del cambio no puede ser anterior a la instalación del componente actual.");
            }

            var before = ComponentRules.Snapshot(old);
            _context.Entry(old).Property(c => c.Version).OriginalValue = command.ExpectedVersion;
            old.RemovedAt = replacedAt;
            old.UpdatedBy = _currentUser.UserId;

            // UpdatedAt y Version los actualiza el trigger touch_version.
            await _context.SaveChangesAsync(cancellationToken);
            await _context.Entry(old).ReloadAsync(cancellationToken);

            await _auditLog.LogAsync(
                tableName: "asset_components",
                recordId: old.AssetComponentId,
                action: "UPDATE",
                oldData: before,
                newData: ComponentRules.Snapshot(old),
                cancellationToken);

            var replacement = new AssetComponent
            {
                AssetId = old.AssetId,
                ComponentTypeId = old.ComponentTypeId,
                Description = ComponentRules.NullIfBlank(command.Description),
                SerialNumber = ComponentRules.NullIfBlank(command.SerialNumber),
                InstalledAt = replacedAt,
                CreatedAt = now,
                UpdatedAt = now,
                CreatedBy = _currentUser.UserId,
                Version = 1
            };

            _context.AssetComponents.Add(replacement);
            await _context.SaveChangesAsync(cancellationToken);

            await _auditLog.LogAsync(
                tableName: "asset_components",
                recordId: replacement.AssetComponentId,
                action: "INSERT",
                oldData: null,
                newData: ComponentRules.Snapshot(replacement),
                cancellationToken);

            return new ComponentWriteResponse(replacement.AssetComponentId, replacement.Version, old.AssetComponentId);

        }, cancellationToken);
    }


    public async Task<ComponentWriteResponse> UpdateComponentAsync(
        UpdateComponentCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        return await _transactions.RunAsync<ComponentWriteResponse>(async () =>
        {
            await ComponentRules.EnsureAssetInMaintenanceAsync(_context, command.AssetId, cancellationToken);
            var component = await ComponentRules.LoadAsync(
                _context, command.AssetId, command.AssetComponentId, command.ExpectedVersion, cancellationToken);

            // Un retirado es historial: se corrige con otro reemplazo, no editándolo.
            if (component.RemovedAt is not null)
            {
                throw new BusinessRuleViolationException("Un componente retirado no se puede editar.");
            }

            var description = ComponentRules.NullIfBlank(command.Description);
            var serial = ComponentRules.NullIfBlank(command.SerialNumber);
            var installedAt = command.InstalledAt.ToUniversalTime();

            // Regla 15: sin cambios reales no hay UPDATE ni auditoría.
            if (component.Description == description && component.SerialNumber == serial && component.InstalledAt == installedAt)
            {
                return new ComponentWriteResponse(component.AssetComponentId, component.Version);
            }

            var before = ComponentRules.Snapshot(component);
            _context.Entry(component).Property(c => c.Version).OriginalValue = command.ExpectedVersion;
            component.Description = description;
            component.SerialNumber = serial;
            component.InstalledAt = installedAt;
            component.UpdatedBy = _currentUser.UserId;

            await _context.SaveChangesAsync(cancellationToken);
            await _context.Entry(component).ReloadAsync(cancellationToken);

            await _auditLog.LogAsync(
                tableName: "asset_components",
                recordId: component.AssetComponentId,
                action: "UPDATE",
                oldData: before,
                newData: ComponentRules.Snapshot(component),
                cancellationToken);

            return new ComponentWriteResponse(component.AssetComponentId, component.Version);

        }, cancellationToken);
    }

}
