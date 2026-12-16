using FluentValidation;
using TecnmInventario.Api.Modules.Documents;

namespace TecnmInventario.Api.Modules.CustodyVouchers;

public class SignCustodyVoucherValidator : AbstractValidator<SignCustodyVoucherCommand>
{
    public SignCustodyVoucherValidator()
    {
        RuleFor(x => x.ExpectedVersion).GreaterThan(0);
        RuleFor(x => x.SignaturePngBase64)
            .Must(b64 => CustodyVoucherSignature.Validate(b64, out _) is null)
            .WithMessage(x => CustodyVoucherSignature.Validate(x.SignaturePngBase64, out _) ?? "");
    }
}

public class UploadCustodyVoucherScanValidator : AbstractValidator<UploadCustodyVoucherScanCommand>
{
    /// <summary>Mismo tope que el CHECK de documents.size_bytes.</summary>
    public const long MaxBytes = 5L * 1024 * 1024;

    public UploadCustodyVoucherScanValidator()
    {
        RuleFor(x => x.ExpectedVersion).GreaterThan(0);
        RuleFor(x => x.File)
            .Cascade(CascadeMode.Stop)
            .NotNull().WithMessage("Debe adjuntar el vale firmado.")
            .Must(f => f.Length > 0).WithMessage("El archivo está vacío.")
            .Must(f => f.Length <= MaxBytes).WithMessage("El archivo excede el límite de 5 MB.")
            .Must(f => DocumentFileTypes.Detect(f) is not null)
                .WithMessage($"Tipo de archivo no permitido. Formatos aceptados: {DocumentFileTypes.AcceptedFormatsDescription}.")
            .Must(f => f.FileName.Length <= DocumentFileNames.MaxLength)
                .WithMessage($"El nombre del archivo no puede exceder {DocumentFileNames.MaxLength} caracteres.");
    }
}
