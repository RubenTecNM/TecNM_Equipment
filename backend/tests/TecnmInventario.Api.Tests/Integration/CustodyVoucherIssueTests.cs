using Microsoft.EntityFrameworkCore;
using TecnmInventario.Api.Common.Domain;
using TecnmInventario.Api.Core.Entities;
using TecnmInventario.Api.Modules.Assets;
using TecnmInventario.Api.Modules.CustodyVouchers;

namespace TecnmInventario.Api.Tests.Integration;

/// <summary>
/// Vale de resguardo: asignar crea uno PENDIENTE, devolver cancela el pendiente o cierra el firmado,
/// nunca hay dos vigentes y el vale lista solo los cambios de componentes desde el anterior.
/// PostgreSQL real: asignar exige transacción (el proveedor en memoria no la tiene).
/// </summary>
[Trait("Category", "Integration")]
public sealed class CustodyVoucherIssueTests : PostgresTestBase, IAsyncDisposable
{
    private PostgresDatabase? _db;
    private AssetFlowsHarness _h = null!;

    public CustodyVoucherIssueTests(PostgresContainerFixture fixture)
        : base(fixture) { }

    // Dentro de cada prueba (no en el constructor): sin Docker, DockerFact se salta antes de llegar aquí.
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

    private long RamTypeId => _h.Context.ComponentTypes.Single(t => t.Code == "RAM").ComponentTypeId;

    private Task<CreateAssetAssignmentResponse> Assign(long assetId, int version)
        => _h.Assign.CreateAssetAssignmentAsync(
            new CreateAssetAssignmentCommand(assetId, version, AssetFlowsHarness.TechnicianId, 1, AssetFlowsHarness.LocationA, null, null), default);

    private Task<EndAssetAssignmentResponse> Return(long assetId, int version, long assignmentId)
        => _h.Return.EndAssetAssignmentAsync(new EndAssetAssignmentCommand(assetId, version, assignmentId), default);

    private List<CustodyVoucher> Vouchers() => _h.Context.CustodyVouchers.AsNoTracking().OrderBy(v => v.CustodyVoucherId).ToList();

    private static bool IsCurrent(CustodyVoucher v)
        => v.Status is CustodyVoucherStatusCodes.Pendiente or CustodyVoucherStatusCodes.Firmado;

    private void AddComponent(long assetId, DateTime installedAt)
    {
        _h.Context.AssetComponents.Add(new AssetComponent
        {
            AssetId = assetId, ComponentTypeId = RamTypeId, Description = "16 GB DDR4", InstalledAt = installedAt,
            CreatedAt = installedAt, UpdatedAt = installedAt, Version = 1,
        });
        _h.Context.SaveChanges();
    }

    private void MarkSigned(long voucherId)
    {
        var doc = new Document
        {
            OwnerType = "CUSTODY_VOUCHER", OwnerId = voucherId, FileName = "vale.pdf", StorageKey = "k.pdf",
            MimeType = "application/pdf", SizeBytes = 10, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, Version = 1,
        };
        _h.Context.Documents.Add(doc);
        _h.Context.SaveChanges();
        var v = _h.Context.CustodyVouchers.Single(x => x.CustodyVoucherId == voucherId);
        v.Status = CustodyVoucherStatusCodes.Firmado;
        v.SignMethod = CustodyVoucherSignMethods.Fisico;
        v.SignedAt = DateTime.UtcNow;
        v.DocumentId = doc.DocumentId;
        v.FileSha256 = new string('a', 64);
        _h.Context.SaveChanges();
        _h.Context.ChangeTracker.Clear(); // touch_version subió la versión en la BD
    }

    // Vista del admin: equipos vigentes del usuario con sus vales, y lo que ya devolvió.
    [DockerFact]
    public async Task Resguardo_de_un_usuario_junta_sus_equipos_vales_y_devoluciones()
    {
        await StartAsync();
        var kept = _h.AddAsset(AssetStatusCodes.Disponible);
        var gone = _h.AddAsset(AssetStatusCodes.Disponible);
        var r1 = await Assign(kept.AssetId, kept.Version);
        var r2 = await Assign(gone.AssetId, gone.Version);
        await Return(gone.AssetId, r2.AssetVersion, r2.AssetAssignmentId);
        var service = new CustodyVouchersService(_h.Context, null!, null!, null!, null!, null!, TestRunners.NoValidators, TestRunners.Inline);

        var custody = await service.GetUserCustodyAsync(new GetUserCustodyQuery(AssetFlowsHarness.TechnicianId), default);

        var asset = Assert.Single(custody.Assets);
        Assert.Equal((kept.InventoryCode, r1.AssetAssignmentId), (asset.InventoryCode, asset.AssetAssignmentId));
        Assert.Equal(CustodyVoucherStatusCodes.Pendiente, Assert.Single(asset.Vouchers).Status);
        Assert.Equal(gone.InventoryCode, Assert.Single(custody.Returned).InventoryCode);
        Assert.Equal("Técnico Integración", custody.FullName);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.GetUserCustodyAsync(new GetUserCustodyQuery(999_999), default));
    }

    [DockerFact]
    public async Task Asignar_crea_un_vale_pendiente_sin_cambios()
    {
        await StartAsync();
        var asset = _h.AddAsset(AssetStatusCodes.Disponible);

        var assigned = await Assign(asset.AssetId, asset.Version);

        var voucher = Assert.Single(Vouchers());
        Assert.Equal(assigned.AssetAssignmentId, voucher.AssetAssignmentId);
        Assert.Equal((CustodyVoucherStatusCodes.Pendiente, CustodyVoucherReasonCodes.Asignacion), (voucher.Status, voucher.Reason));
        var content = CustodyVoucherIssuer.ReadContent(voucher);
        Assert.Equal(asset.InventoryCode, content.InventoryCode);
        Assert.Equal("Técnico Integración", content.AssigneeName);
        Assert.Empty(content.Changes);
        Assert.Equal(AssetStatusCodes.Asignado, _h.StatusOf(asset.AssetId).AssetStatus.Code);
    }

    [DockerFact]
    public async Task Devolver_cancela_el_pendiente_y_cierra_el_firmado()
    {
        await StartAsync();
        var a1 = _h.AddAsset(AssetStatusCodes.Disponible);
        var r1 = await Assign(a1.AssetId, a1.Version);
        await Return(a1.AssetId, r1.AssetVersion, r1.AssetAssignmentId);

        var a2 = _h.AddAsset(AssetStatusCodes.Disponible);
        var r2 = await Assign(a2.AssetId, a2.Version);
        MarkSigned(Vouchers().Single(v => v.AssetAssignmentId == r2.AssetAssignmentId).CustodyVoucherId);
        await Return(a2.AssetId, r2.AssetVersion, r2.AssetAssignmentId);

        var cancelled = Vouchers().Single(v => v.AssetAssignmentId == r1.AssetAssignmentId);
        var closed = Vouchers().Single(v => v.AssetAssignmentId == r2.AssetAssignmentId);
        Assert.Equal(CustodyVoucherStatusCodes.Cancelado, cancelled.Status);
        Assert.Equal(CustodyVoucherStatusCodes.Cerrado, closed.Status);
        Assert.NotNull(cancelled.ClosedAt);
        Assert.NotNull(closed.ClosedAt);
    }

    [DockerFact]
    public async Task Reasignar_tras_devolver_deja_un_solo_vale_vigente()
    {
        await StartAsync();
        var asset = _h.AddAsset(AssetStatusCodes.Disponible);
        var first = await Assign(asset.AssetId, asset.Version);
        var returned = await Return(asset.AssetId, first.AssetVersion, first.AssetAssignmentId);

        var second = await Assign(asset.AssetId, returned.AssetVersion);

        var all = Vouchers();
        var current = Assert.Single(all, IsCurrent);
        Assert.Equal(second.AssetAssignmentId, current.AssetAssignmentId);
        Assert.Equal(CustodyVoucherStatusCodes.Cancelado, all.Single(v => v.AssetAssignmentId == first.AssetAssignmentId).Status);
        Assert.Equal(all[0].CustodyVoucherId, current.PreviousVoucherId);
    }

    [DockerFact]
    public async Task El_vale_lista_solo_los_cambios_desde_el_anterior()
    {
        await StartAsync();
        var asset = _h.AddAsset(AssetStatusCodes.Disponible);
        AddComponent(asset.AssetId, DateTime.UtcNow.AddDays(-10)); // antes del primer vale: no cuenta
        var first = await Assign(asset.AssetId, asset.Version);
        var returned = await Return(asset.AssetId, first.AssetVersion, first.AssetAssignmentId);
        AddComponent(asset.AssetId, DateTime.UtcNow); // después del primer vale

        await Assign(asset.AssetId, returned.AssetVersion);

        var all = Vouchers();
        Assert.Empty(CustodyVoucherIssuer.ReadContent(all[0]).Changes);
        var change = Assert.Single(CustodyVoucherIssuer.ReadContent(all[1]).Changes);
        Assert.Equal(("Memoria RAM", "AGREGADO"), (change.ComponentTypeName, change.Kind));
    }
}
