using TecnmInventario.Api.Modules.Maintenance;
using Microsoft.Extensions.Caching.Memory;
using TecnmInventario.Api.Common.Domain;
using TecnmInventario.Api.Core.Entities;
using TecnmInventario.Api.Modules.Dashboard;
using SoftwareEntity = TecnmInventario.Api.Core.Entities.Software;

namespace TecnmInventario.Api.Tests.Integration;

/// <summary>
/// Agregados del panel sobre PostgreSQL real (usa v_asset_summary, que
/// InMemory no soporta): los dados de baja no cuentan como en servicio,
/// licencias vencidas y por vencer, y la caché de 60 s.
/// </summary>
[Trait("Category", "Integration")]
public sealed class DashboardSummaryIntegrationTests : PostgresTestBase
{
    public DashboardSummaryIntegrationTests(PostgresContainerFixture fixture)
        : base(fixture)
    {
    }

    [DockerFact]
    public async Task Cuenta_activos_en_servicio_licencias_y_respeta_la_cache()
    {
        await using var db = await CreateDatabaseAsync();
        using var h = await AssetFlowsHarness.CreatePostgresAsync(db);
        var toAssign = h.AddAsset(AssetStatusCodes.Disponible);
        h.AddAsset(AssetStatusCodes.Asignado);
        h.AddAsset(AssetStatusCodes.DadoDeBaja);
        // Asignar emite un vale de resguardo pendiente.
        await h.Assign.CreateAssetAssignmentAsync(new Api.Modules.Assets.CreateAssetAssignmentCommand(
            toAssign.AssetId, toAssign.Version, AssetFlowsHarness.TechnicianId, 1, AssetFlowsHarness.LocationA, null, null), default);
        h.Context.ChangeTracker.Clear();

        var now = DateTime.UtcNow;
        var today = DateOnly.FromDateTime(now);
        var software = new SoftwareEntity { Name = "Panel prueba", CreatedAt = now, UpdatedAt = now, Version = 1 };
        h.Context.Softwares.Add(software);
        h.Context.SaveChanges();
        var licenseTypeId = h.Context.LicenseTypes.First().LicenseTypeId;
        foreach (var until in new DateOnly?[] { today.AddDays(-1), today.AddDays(10), today.AddDays(90), null })
        {
            h.Context.SoftwareLicenses.Add(new SoftwareLicense
            {
                SoftwareId = software.SoftwareId, LicenseTypeId = licenseTypeId, ValidUntil = until,
                CreatedAt = now, UpdatedAt = now, Version = 1
            });
        }
        h.Context.SaveChanges();

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var maintenance = new MaintenanceService(h.Context, null!, null!, null!, null!, null!, TimeProvider.System,
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), TestRunners.NoValidators, TestRunners.Inline);
        var handler = new DashboardService(h.Context, cache, TimeProvider.System, maintenance, TestRunners.NoValidators, TestRunners.Inline);

        var summary = await handler.GetDashboardSummaryAsync(new GetDashboardSummaryQuery(), default);

        Assert.Equal(2, summary.TotalAssets);
        Assert.Equal(1, summary.AssetsByStatus.Single(s => s.Code == AssetStatusCodes.DadoDeBaja).Count);
        Assert.Equal(2, summary.AssetsByType.Sum(t => t.Count));
        Assert.Equal(2, summary.AssetsByLocation.Sum(l => l.Count));
        Assert.Equal((1, 1), (summary.LicensesExpired, summary.LicensesExpiringSoon));
        Assert.Equal(1, summary.CustodyVouchersPending);
        Assert.All(summary.OpenIncidentsByPriority, p => Assert.Equal(0, p.Count));
        Assert.NotEmpty(summary.OpenIncidentsByPriority);

        // Dentro de los 60 s se devuelve lo cacheado aunque cambien los datos.
        h.AddAsset(AssetStatusCodes.Disponible);
        Assert.Same(summary, await handler.GetDashboardSummaryAsync(new GetDashboardSummaryQuery(), default));
    }
}
