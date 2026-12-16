using TecnmInventario.Api.Common.Errors;
using TecnmInventario.Api.Core.Entities;
using TecnmInventario.Api.Modules.Assets;

namespace TecnmInventario.Api.Tests;

// 3FN (specs/normalizacion-3fn.design.md): el modelo define tipo y fabricante del equipo.
public sealed class AssetModelResolverTests
{
    private static (Data.TecnmInventarioDbContext Context, RecordingAuditLogService Audit) Seed()
    {
        var context = TestDb.Create();
        var now = DateTime.UtcNow;
        context.AssetTypes.AddRange(
            new AssetType { AssetTypeId = 1, Code = "PC", Name = "PC", CreatedAt = now, UpdatedAt = now, Version = 1 },
            new AssetType { AssetTypeId = 2, Code = "LAPTOP", Name = "Laptop", CreatedAt = now, UpdatedAt = now, Version = 1 });
        context.Manufacturers.AddRange(
            new Manufacturer { ManufacturerId = 1, Name = "Dell", CreatedAt = now, UpdatedAt = now, Version = 1 },
            new Manufacturer { ManufacturerId = 2, Name = "HP", CreatedAt = now, UpdatedAt = now, Version = 1 });
        context.Models.Add(new Model { ModelId = 10, ManufacturerId = 1, AssetTypeId = 2, ModelName = "Latitude", CreatedAt = now, UpdatedAt = now, Version = 1 });
        context.SaveChanges();
        return (context, new RecordingAuditLogService());
    }

    [Fact]
    public async Task Modelo_que_cuadra_se_usa_tal_cual()
    {
        var (context, audit) = Seed();
        using var _ = context;

        var model = await AssetModelResolver.ResolveAsync(context, audit, 2, 1, 10, null, default);

        Assert.Equal(10, model.ModelId);
        Assert.Empty(audit.Entries);
    }

    [Theory]
    [InlineData(1L, null, "es de tipo «Laptop»")] // modelo de laptop para un equipo PC
    [InlineData(2L, 2L, "es de Dell")]             // modelo Dell con fabricante HP
    public async Task Modelo_que_no_cuadra_es_400_con_el_motivo(long typeId, long? manufacturerId, string reason)
    {
        var (context, audit) = Seed();
        using var _ = context;

        var ex = await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => AssetModelResolver.ResolveAsync(context, audit, typeId, manufacturerId, 10, null, default));

        Assert.Contains(reason, ex.Message);
    }

    [Fact]
    public async Task Sin_modelo_crea_un_Generico_por_marca_y_tipo_y_lo_reutiliza()
    {
        var (context, audit) = Seed();
        using var _ = context;

        var first = await AssetModelResolver.ResolveAsync(context, audit, 1, 2, null, 7, default);
        var again = await AssetModelResolver.ResolveAsync(context, audit, 1, 2, null, 7, default);
        var noBrand = await AssetModelResolver.ResolveAsync(context, audit, 1, null, null, 7, default);

        Assert.Equal(first.ModelId, again.ModelId);
        Assert.NotEqual(first.ModelId, noBrand.ModelId);
        Assert.Equal((AssetModelResolver.GenericName, 2L, 1L), (first.ModelName, first.ManufacturerId!.Value, first.AssetTypeId));
        Assert.Equal(2, audit.Entries.Count(e => e.TableName == "models" && e.Action == "INSERT"));
    }
}
