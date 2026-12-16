using TecnmInventario.Api.Core.Entities;
using TecnmInventario.Api.Data;
using TecnmInventario.Api.Modules.Assets;

namespace TecnmInventario.Api.Tests;

/// <summary>3FN: todo equipo necesita modelo. Busca o crea el "Genérico" del tipo (sirve en memoria y en PostgreSQL).</summary>
public static class TestModels
{
    public static long Generic(TecnmInventarioDbContext context, long assetTypeId = 1)
    {
        var model = context.Models.Local.FirstOrDefault(m => m.AssetTypeId == assetTypeId && m.ModelName == AssetModelResolver.GenericName && m.ManufacturerId == null)
            ?? context.Models.FirstOrDefault(m => m.AssetTypeId == assetTypeId && m.ModelName == AssetModelResolver.GenericName && m.ManufacturerId == null);
        if (model is not null) return model.ModelId;

        var now = DateTime.UtcNow;
        model = new Model { AssetTypeId = assetTypeId, ModelName = AssetModelResolver.GenericName, CreatedAt = now, UpdatedAt = now, Version = 1 };
        context.Models.Add(model);
        context.SaveChanges();
        return model.ModelId;
    }
}
