using Microsoft.EntityFrameworkCore;
using TecnmInventario.Api.Common.Audit;
using TecnmInventario.Api.Common.Domain;
using TecnmInventario.Api.Core.Entities;
using TecnmInventario.Api.Modules.Assets;
using TecnmInventario.Api.Modules.Maintenance;

namespace TecnmInventario.Api.Tests.Integration;

/// <summary>
/// Completar un mantenimiento de un equipo asignado con componentes cambiados emite un vale nuevo para la
/// misma persona; sin cambios, o con el equipo sin asignar, no. PostgreSQL real.
/// </summary>
[Trait("Category", "Integration")]
public sealed class CustodyVoucherMaintenanceTests : PostgresTestBase, IAsyncDisposable
{
    private PostgresDatabase? _db;
    private AssetFlowsHarness _h = null!;

    public CustodyVoucherMaintenanceTests(PostgresContainerFixture fixture)
        : base(fixture) { }

    private async Task StartAsync()
    {
        _db = await CreateDatabaseAsync();
        _h = await AssetFlowsHarness.CreatePostgresAsync(_db);
    }

    public async ValueTask DisposeAsync()
    {
        if (_db is null) return;
        _h.Dispose();
        await _db.DisposeAsync();
    }

    private MaintenanceService Maintenance()
    {
        var user = new FakeCurrentUser();
        var audit = new AuditLogService(_h.Context, user);
        return new MaintenanceService(_h.Context, user, audit, new AssetStatusChanger(_h.Context, user, audit), null!, null!,
            TimeProvider.System, new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(),
            TestRunners.NoValidators, TestRunners.Inline);
    }

    /// <summary>Pone el activo EN_MANTENIMIENTO con un registro EN_CURSO; devuelve (id, versión) del registro.</summary>
    private async Task<(long Id, int Version)> OpenMaintenanceAsync(long assetId)
    {
        await _db!.ExecuteAsync($"""
            UPDATE inventario.assets SET asset_status_id = (SELECT asset_status_id FROM inventario.asset_statuses WHERE code = 'EN_MANTENIMIENTO')
            WHERE asset_id = {assetId}
            """);
        await MaintenanceSql.InsertInProgressAsync(_db, assetId, await MaintenanceSql.TypeIdAsync(_db));
        _h.Context.ChangeTracker.Clear();
        var r = await _h.Context.MaintenanceRecords.AsNoTracking().SingleAsync(m => m.AssetId == assetId);
        return (r.MaintenanceRecordId, r.Version);
    }

    private void AddComponent(long assetId)
    {
        var now = DateTime.UtcNow;
        _h.Context.AssetComponents.Add(new AssetComponent
        {
            AssetId = assetId,
            ComponentTypeId = _h.Context.ComponentTypes.Single(t => t.Code == "RAM").ComponentTypeId,
            Description = "16 GB DDR4", InstalledAt = now, CreatedAt = now, UpdatedAt = now, Version = 1,
        });
        _h.Context.SaveChanges();
    }

    private Task<List<CustodyVoucher>> VouchersOf(long assetId)
        => _h.Context.CustodyVouchers.AsNoTracking().Where(v => v.AssetAssignment.AssetId == assetId)
            .OrderBy(v => v.CustodyVoucherId).ToListAsync();

    private async Task<long> AssignAsync(Asset asset)
        => (await _h.Assign.CreateAssetAssignmentAsync(
            new CreateAssetAssignmentCommand(asset.AssetId, asset.Version, AssetFlowsHarness.TechnicianId, 1, AssetFlowsHarness.LocationA, null, null), default))
            .AssetAssignmentId;

    [DockerFact]
    public async Task Completar_con_cambios_y_asignado_emite_vale_nuevo()
    {
        await StartAsync();
        var asset = _h.AddAsset(AssetStatusCodes.Disponible);
        var assignmentId = await AssignAsync(asset);
        var first = (await VouchersOf(asset.AssetId)).Single();
        var (recordId, version) = await OpenMaintenanceAsync(asset.AssetId);
        AddComponent(asset.AssetId);

        var done = await Maintenance().CompleteMaintenanceAsync(
            new CompleteMaintenanceCommand(recordId, version, "Se agregó RAM", null, null, null), default);

        Assert.Equal(AssetStatusCodes.Asignado, done.AssetStatusCode);
        var all = await VouchersOf(asset.AssetId);
        Assert.Equal(2, all.Count);
        Assert.Equal(CustodyVoucherStatusCodes.Cancelado, all[0].Status); // el primero seguía pendiente
        var renewed = all[1];
        Assert.Equal((CustodyVoucherStatusCodes.Pendiente, CustodyVoucherReasonCodes.CambioComponentes, assignmentId, first.CustodyVoucherId),
            (renewed.Status, renewed.Reason, renewed.AssetAssignmentId, renewed.PreviousVoucherId));
        Assert.Single(Api.Modules.CustodyVouchers.CustodyVoucherIssuer.ReadContent(renewed).Changes);
    }

    [DockerFact]
    public async Task Completar_sin_cambios_no_emite_vale()
    {
        await StartAsync();
        var asset = _h.AddAsset(AssetStatusCodes.Disponible);
        await AssignAsync(asset);
        var (recordId, version) = await OpenMaintenanceAsync(asset.AssetId);

        await Maintenance().CompleteMaintenanceAsync(new CompleteMaintenanceCommand(recordId, version, null, null, null, null), default);

        var only = Assert.Single(await VouchersOf(asset.AssetId));
        Assert.Equal(CustodyVoucherStatusCodes.Pendiente, only.Status);
    }

    [DockerFact]
    public async Task Equipo_disponible_con_cambios_no_emite_vale()
    {
        await StartAsync();
        var asset = _h.AddAsset(AssetStatusCodes.Disponible);
        var (recordId, version) = await OpenMaintenanceAsync(asset.AssetId);
        AddComponent(asset.AssetId);

        var done = await Maintenance().CompleteMaintenanceAsync(new CompleteMaintenanceCommand(recordId, version, null, null, null, null), default);

        Assert.Equal(AssetStatusCodes.Disponible, done.AssetStatusCode);
        Assert.Empty(await VouchersOf(asset.AssetId));
    }
}
