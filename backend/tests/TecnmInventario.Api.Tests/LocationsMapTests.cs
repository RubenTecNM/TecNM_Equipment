using TecnmInventario.Api.Common.Authorization;
using TecnmInventario.Api.Common.Domain;
using TecnmInventario.Api.Core.Entities;
using TecnmInventario.Api.Modules.Locations;

namespace TecnmInventario.Api.Tests;

// Conteos del mapa de ubicaciones: directos por ubicación, sin bajas, y solo para quien tiene assets.view.
public class LocationsMapTests
{
    private sealed class Permissions(bool assetsView) : IRolePermissionService
    {
        public Task<bool> HasPermissionAsync(string roleCode, string permissionCode, CancellationToken cancellationToken)
            => Task.FromResult(assetsView && permissionCode == "assets.view");

        public void InvalidateCache(string roleCode) { }
    }

    private static Data.TecnmInventarioDbContext Seed()
    {
        var context = TestDb.Create();
        var now = DateTime.UtcNow;
        context.AddRange(
            new LocationType { LocationTypeId = 1, Code = "EDIFICIO", Name = "Edificio", CreatedAt = now, UpdatedAt = now, Version = 1 },
            new AssetStatus { AssetStatusId = 1, Code = AssetStatusCodes.Disponible, Name = "Disponible", CreatedAt = now, UpdatedAt = now, Version = 1 },
            new AssetStatus { AssetStatusId = 2, Code = AssetStatusCodes.ConFalla, Name = "Con falla", CreatedAt = now, UpdatedAt = now, Version = 1 },
            new AssetStatus { AssetStatusId = 3, Code = AssetStatusCodes.EnMantenimiento, Name = "En mantenimiento", CreatedAt = now, UpdatedAt = now, Version = 1 },
            new AssetStatus { AssetStatusId = 4, Code = AssetStatusCodes.DadoDeBaja, Name = "Dado de baja", CreatedAt = now, UpdatedAt = now, Version = 1 },
            new Location { LocationId = 1, Code = "ED-A", Name = "Edificio A", LocationTypeId = 1, CreatedAt = now, UpdatedAt = now, Version = 1 },
            new Location { LocationId = 2, Code = "ED-B", Name = "Edificio B", LocationTypeId = 1, CreatedAt = now, UpdatedAt = now, Version = 1 },
            Asset(1, 1, 1), Asset(2, 1, 2), Asset(3, 1, 3), Asset(4, 1, 4), Asset(5, null, 1));
        context.SaveChanges();
        return context;

        Asset Asset(long id, long? locationId, long statusId) => new()
        {
            AssetId = id, InventoryCode = $"T-{id}", ModelId = TestModels.Generic(context), AssetStatusId = statusId,
            CurrentLocationId = locationId, CreatedAt = now, UpdatedAt = now, Version = 1
        };
    }

    [Fact]
    public async Task Con_assets_view_cuenta_directos_sin_bajas_y_los_que_requieren_atencion()
    {
        using var context = Seed();
        var result = await new LocationsService(context, new FakeCurrentUser(), null!, null!, new Permissions(true), TestRunners.NoValidators, TestRunners.Inline)
            .GetLocationsAsync(new GetLocationsQuery(), CancellationToken.None);

        var a = result.Single(l => l.Code == "ED-A");
        Assert.Equal(3, a.AssetCount); // la baja no cuenta
        Assert.Equal(2, a.AttentionCount); // con falla + en mantenimiento
        var b = result.Single(l => l.Code == "ED-B");
        Assert.Equal(0, b.AssetCount);
        Assert.Equal(0, b.AttentionCount);
    }

    [Fact]
    public async Task Sin_assets_view_no_envia_conteos()
    {
        using var context = Seed();
        var result = await new LocationsService(context, new FakeCurrentUser(), null!, null!, new Permissions(false), TestRunners.NoValidators, TestRunners.Inline)
            .GetLocationsAsync(new GetLocationsQuery(), CancellationToken.None);

        Assert.All(result, l => Assert.Null(l.AssetCount));
        Assert.All(result, l => Assert.Null(l.AttentionCount));
    }
}
