using Microsoft.EntityFrameworkCore;
using TecnmInventario.Api.Common.Domain;
using TecnmInventario.Api.Core.Entities;

namespace TecnmInventario.Api.Tests;

/// <summary>Vale de resguardo (custody_vouchers): se guarda y se lee con su asignación. Proveedor en memoria.</summary>
public class CustodyVoucherMappingTests
{
    [Fact]
    public async Task Se_guarda_y_lee_un_vale()
    {
        using var h = AssetFlowsHarness.CreateInMemory();
        var asset = h.AddAsset(AssetStatusCodes.Asignado);
        var assignment = h.AddAssignment(asset.AssetId);
        var now = DateTime.UtcNow;

        h.Context.CustodyVouchers.Add(new CustodyVoucher
        {
            AssetAssignmentId = assignment.AssetAssignmentId,
            Reason = CustodyVoucherReasonCodes.Asignacion,
            Status = CustodyVoucherStatusCodes.Pendiente,
            ContentSnapshot = "{}",
            GeneratedAt = now,
            CreatedAt = now,
            UpdatedAt = now,
            Version = 1,
        });
        await h.Context.SaveChangesAsync();
        h.Context.ChangeTracker.Clear();

        var voucher = await h.Context.CustodyVouchers.Include(v => v.AssetAssignment).SingleAsync();
        Assert.Equal(asset.AssetId, voucher.AssetAssignment.AssetId);
        Assert.Equal("PENDIENTE", voucher.Status);
        Assert.Null(voucher.SignMethod);
        Assert.Equal("CUSTODY_VOUCHER", TecnmInventario.Api.Modules.Documents.DocumentOwnerTypes.CustodyVoucher);
    }
}
