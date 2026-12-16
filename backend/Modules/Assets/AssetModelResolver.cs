using Microsoft.EntityFrameworkCore;
using TecnmInventario.Api.Common.Audit;
using TecnmInventario.Api.Common.Errors;
using TecnmInventario.Api.Core.Entities;
using TecnmInventario.Api.Data;

namespace TecnmInventario.Api.Modules.Assets;

/// <summary>
/// 3FN (specs/normalizacion-3fn.design.md): el equipo solo guarda su modelo y el modelo define tipo y fabricante.
/// Dado lo que capturó el usuario (tipo, fabricante?, modelo?) devuelve el modelo del equipo: el elegido, si
/// cuadra, o el "Genérico" de (fabricante, tipo), creado y auditado si no existe.
/// </summary>
public static class AssetModelResolver
{
    public const string GenericName = "Genérico";

    public static async Task<Model> ResolveAsync(
        TecnmInventarioDbContext context, IAuditLogService auditLog,
        long assetTypeId, long? manufacturerId, long? modelId, long? actorUserId, CancellationToken ct)
    {
        if (modelId is { } id)
        {
            var model = await context.Models.Include(m => m.AssetType).Include(m => m.Manufacturer)
                .FirstOrDefaultAsync(m => m.ModelId == id && !m.IsDeleted, ct)
                ?? throw new BusinessRuleViolationException("El modelo elegido no existe.");
            if (model.AssetTypeId != assetTypeId)
            {
                throw new BusinessRuleViolationException(
                    $"El modelo «{model.ModelName}» es de tipo «{model.AssetType.Name}»; elige un modelo del tipo del equipo.");
            }

            if (manufacturerId is not null && model.ManufacturerId != manufacturerId)
            {
                throw new BusinessRuleViolationException(
                    $"El modelo «{model.ModelName}» es de {model.Manufacturer?.Name ?? "otro fabricante"}; elige un modelo de ese fabricante.");
            }

            return model;
        }

        // Los borrados también cuentan: la identidad (fabricante, tipo, nombre) es única aunque esté dado de baja.
        var generic = await context.Models.IgnoreQueryFilters()
            .FirstOrDefaultAsync(m => m.AssetTypeId == assetTypeId && m.ManufacturerId == manufacturerId
                                      && m.ModelName == GenericName, ct);
        if (generic is not null)
        {
            return generic;
        }

        // shortcut: dos altas simultáneas del primer "Genérico" de una marca y tipo chocan en uq_models_identity
        // (una falla y se reintenta); si pasa seguido, crear con INSERT ... ON CONFLICT (generic_model_id en SQL).
        var now = DateTime.UtcNow;
        generic = new Model
        {
            AssetTypeId = assetTypeId,
            ManufacturerId = manufacturerId,
            ModelName = GenericName,
            CreatedAt = now,
            UpdatedAt = now,
            CreatedBy = actorUserId,
            Version = 1,
        };
        context.Models.Add(generic);
        await context.SaveChangesAsync(ct);
        await auditLog.LogAsync("models", generic.ModelId, "INSERT", null,
            new { generic.ModelName, generic.ManufacturerId, generic.AssetTypeId, generic.Version, Source = "GENERICO" }, ct);
        return generic;
    }
}
