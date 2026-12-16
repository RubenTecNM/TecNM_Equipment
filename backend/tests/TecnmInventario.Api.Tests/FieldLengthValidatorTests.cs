using FluentValidation.Results;
using Microsoft.AspNetCore.Http;
using TecnmInventario.Api.Common.Domain;
using TecnmInventario.Api.Core.Entities;
using TecnmInventario.Api.Modules.Assets;
using TecnmInventario.Api.Modules.Documents;
using TecnmInventario.Api.Modules.Acquisitions;
using TecnmInventario.Api.Modules.Suppliers;
using TecnmInventario.Api.Modules.Warranties;

namespace TecnmInventario.Api.Tests;

public class FieldLengthValidatorTests
{
    private sealed class FakeFormFile : IFormFile
    {
        public string ContentType { get; init; } = "application/pdf";
        public string ContentDisposition { get; init; } = "form-data; name=\"file\"";
        public IHeaderDictionary Headers { get; init; } = new HeaderDictionary();
        public long Length { get; init; } = 1;
        public string Name { get; init; } = "file";
        public string FileName { get; init; } = "archivo.pdf";

        // Cabecera de PDF: el validador decide el tipo por el contenido.
        public Stream OpenReadStream() => new MemoryStream("%PDF-1.4"u8.ToArray());

        public void CopyTo(Stream target)
        {
        }

        public Task CopyToAsync(Stream target, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private static void AssertHasError(ValidationResult result, string propertyName)
    {
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.PropertyName == propertyName);
    }

    private static void AssertNoError(ValidationResult result, string propertyName)
    {
        Assert.DoesNotContain(result.Errors, e => e.PropertyName == propertyName);
    }

    private static TecnmInventario.Api.Data.TecnmInventarioDbContext CreateContext()
    {
        var context = TestDb.Create();
        var now = DateTime.UtcNow;

        context.AssetTypes.Add(new AssetType
        {
            AssetTypeId = 1, Code = "PC", Name = "Equipo de cómputo",
            CreatedAt = now, UpdatedAt = now, Version = 1
        });
        context.Roles.Add(new Role
        {
            RoleId = 1, Code = "ADMIN", Name = "Administrador",
            CreatedAt = now, UpdatedAt = now, Version = 1
        });
        context.AssetStatuses.Add(new AssetStatus
        {
            AssetStatusId = 1, Code = "DISPONIBLE", Name = "Disponible",
            CreatedAt = now, UpdatedAt = now, Version = 1
        });
        context.Assets.Add(new Asset
        {
            AssetId = 1, InventoryCode = "TEC-1", ModelId = TestModels.Generic(context), AssetStatusId = 1,
            CreatedAt = now, UpdatedAt = now, Version = 1
        });
        context.SaveChanges();
        return context;
    }

    [Fact]
    public async Task CreateAsset_alinea_inventory_code_con_la_columna()
    {
        using var context = CreateContext();
        var validator = new CreateAssetValidator(context);

        var atLimit = await validator.ValidateAsync(new CreateAssetCommand(
            new string('A', DbFieldLengths.Assets.InventoryCode),
            AssetTypeId: 1, ManufacturerId: null, ModelId: null, CurrentLocationId: null,
            SerialNumber: null, Hostname: null, Notes: null));
        AssertNoError(atLimit, nameof(CreateAssetCommand.InventoryCode));

        var overLimit = await validator.ValidateAsync(new CreateAssetCommand(
            new string('A', DbFieldLengths.Assets.InventoryCode + 1),
            AssetTypeId: 1, ManufacturerId: null, ModelId: null, CurrentLocationId: null,
            SerialNumber: null, Hostname: null, Notes: null));
        AssertHasError(overLimit, nameof(CreateAssetCommand.InventoryCode));
    }

    [Fact]
    public async Task CreateAcquisition_alinea_purchase_order_e_invoice_number()
    {
        using var context = CreateContext();
        var validator = new CreateAcquisitionValidator(context);

        var overLimit = await validator.ValidateAsync(new CreateAcquisitionCommand(
            SupplierId: null,
            PurchaseOrder: new string('P', DbFieldLengths.Acquisitions.PurchaseOrder + 1),
            InvoiceNumber: new string('I', DbFieldLengths.Acquisitions.InvoiceNumber + 1),
            AcquiredAt: null,
            Subtotal: null,
            TaxAmount: null,
            CurrencyCode: "MXN",
            Notes: null,
            Assets: [new AcquisitionAssetInput(1, null)]));

        AssertHasError(overLimit, nameof(CreateAcquisitionCommand.PurchaseOrder));
        AssertHasError(overLimit, nameof(CreateAcquisitionCommand.InvoiceNumber));
    }

    [Fact]
    public void UploadDocument_alinea_file_name_con_la_columna()
    {
        var validator = new UploadDocumentValidator(
            Microsoft.Extensions.Options.Options.Create(new TecnmInventario.Api.Common.Storage.FileStorageOptions()));

        var atLimit = validator.Validate(new UploadDocumentCommand(
            DocumentOwnerTypes.Incident,
            OwnerId: 1,
            Description: null,
            File: new FakeFormFile
            {
                FileName = new string('f', DbFieldLengths.Documents.FileName - 4) + ".pdf"
            }));
        AssertNoError(atLimit, nameof(UploadDocumentCommand.File));

        var overLimit = validator.Validate(new UploadDocumentCommand(
            DocumentOwnerTypes.Incident,
            OwnerId: 1,
            Description: null,
            File: new FakeFormFile
            {
                FileName = new string('f', DbFieldLengths.Documents.FileName + 1)
            }));
        Assert.Contains(overLimit.Errors,
            e => e.ErrorMessage.Contains("nombre del archivo", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task CreateSupplier_alinea_campos_con_las_columnas()
    {
        using var context = CreateContext();
        var validator = new CreateSupplierValidator(context);

        var overLimit = await validator.ValidateAsync(new CreateSupplierCommand(
            Name: new string('N', DbFieldLengths.Suppliers.Name + 1),
            TaxId: new string('T', DbFieldLengths.Suppliers.TaxId + 1),
            ContactName: new string('C', DbFieldLengths.Suppliers.ContactName + 1),
            Email: null,
            Phone: new string('P', DbFieldLengths.Suppliers.Phone + 1),
            Address: null,
            Notes: null));

        AssertHasError(overLimit, nameof(CreateSupplierCommand.Name));
        AssertHasError(overLimit, nameof(CreateSupplierCommand.TaxId));
        AssertHasError(overLimit, nameof(CreateSupplierCommand.ContactName));
        AssertHasError(overLimit, nameof(CreateSupplierCommand.Phone));
    }

    [Fact]
    public async Task UpdateSupplier_alinea_campos_que_antes_no_tenian_maximo()
    {
        using var context = CreateContext();
        var validator = new UpdateSupplierValidator(context);

        var overLimit = await validator.ValidateAsync(new UpdateSupplierCommand(
            SupplierId: 1,
            ExpectedVersion: 1,
            Name: "Proveedor",
            TaxId: new string('T', DbFieldLengths.Suppliers.TaxId + 1),
            ContactName: new string('C', DbFieldLengths.Suppliers.ContactName + 1),
            Email: null,
            Phone: new string('P', DbFieldLengths.Suppliers.Phone + 1),
            Address: null,
            Notes: null));

        AssertHasError(overLimit, nameof(UpdateSupplierCommand.TaxId));
        AssertHasError(overLimit, nameof(UpdateSupplierCommand.ContactName));
        AssertHasError(overLimit, nameof(UpdateSupplierCommand.Phone));
    }

    [Fact]
    public async Task CreateAssetWarranty_alinea_warranty_number_con_la_columna()
    {
        using var context = CreateContext();
        var validator = new CreateAssetWarrantyValidator(context);

        var overLimit = await validator.ValidateAsync(new CreateAssetWarrantyCommand(
            AssetId: 1,
            SupplierId: null,
            WarrantyNumber: new string('W', DbFieldLengths.Warranties.WarrantyNumber + 1),
            StartsOn: null,
            EndsOn: null,
            Coverage: null,
            Terms: null));

        AssertHasError(overLimit, nameof(CreateAssetWarrantyCommand.WarrantyNumber));
    }
}
