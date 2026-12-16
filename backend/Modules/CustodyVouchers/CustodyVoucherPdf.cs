using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using TecnmInventario.Api.Common.Domain;
using TecnmInventario.Api.Common.Pdf;

namespace TecnmInventario.Api.Modules.CustodyVouchers;

/// <summary>PDF del vale de resguardo (QuestPDF). Pendiente: con línea de firma; firmado: con la firma incrustada.</summary>
public static class CustodyVoucherPdf
{
    public const string ChangesTitle = "Cambios desde el último vale";

    private const string Declaration =
        "Recibo el equipo descrito en buen estado y me hago responsable de su resguardo, uso adecuado y " +
        "devolución. Cualquier daño, pérdida o cambio debe reportarse al área de soporte.";

    /// <summary>Texto del vale en orden (lo que se imprime, sin estilos). Fuente única de lo que dice el PDF.</summary>
    public static IReadOnlyList<string> Lines(CustodyVoucherContent c)
    {
        var lines = new List<string>
        {
            $"Resguardante: {c.AssigneeName}",
            $"Tipo de asignación: {c.AssignmentTypeName}",
            $"Fecha de asignación: {PdfLayout.MexicoTime(c.AssignedAt):dd/MM/yyyy HH:mm}",
            $"Código de inventario: {c.InventoryCode}",
            $"Tipo: {c.TypeName}",
            $"Marca y modelo: {Join(c.ManufacturerName, c.ModelName)}",
            $"Número de serie: {c.SerialNumber ?? "—"}",
            $"Estado: {c.StatusName}",
            $"Ubicación: {c.LocationName ?? "—"}",
        };

        if (c.Changes.Count > 0)
        {
            lines.Add(ChangesTitle);
            lines.AddRange(c.Changes.Select(ch =>
                $"{(ch.Kind == CustodyVoucherIssuer.ChangeAdded ? "Se agregó" : "Se retiró")}: {ch.ComponentTypeName}" +
                $"{(string.IsNullOrWhiteSpace(ch.Description) ? "" : $" — {ch.Description}")}" +
                $"{(string.IsNullOrWhiteSpace(ch.SerialNumber) ? "" : $" (S/N {ch.SerialNumber})")}" +
                $" el {PdfLayout.MexicoTime(ch.At):dd/MM/yyyy}"));
        }

        lines.Add(Declaration);
        return lines;
    }

    public static byte[] Render(
        CustodyVoucherContent c, long folio, byte[]? signaturePng, string? signChannel, string? witnessName, DateTime? signedAt)
    {
        var lines = Lines(c);
        var now = DateTime.UtcNow;
        return Document.Create(doc => doc.Page(page =>
        {
            page.Size(PageSizes.Letter);
            page.Margin(2, Unit.Centimetre);
            page.DefaultTextStyle(s => s.FontSize(10));
            page.Header().Element(h => PdfLayout.Header(h, "Vale de resguardo", $"Folio {folio}"));
            page.Content().PaddingVertical(8).Column(col =>
            {
                col.Spacing(4);
                foreach (var line in lines)
                {
                    if (line == ChangesTitle)
                    {
                        col.Item().PaddingTop(8).Text(line).Bold().FontColor(PdfLayout.Navy);
                    }
                    else if (line.StartsWith("Recibo ", StringComparison.Ordinal))
                    {
                        col.Item().PaddingTop(14).Text(line).Italic();
                    }
                    else
                    {
                        col.Item().Text(line);
                    }
                }

                col.Item().PaddingTop(30).Width(8, Unit.Centimetre).Column(sig =>
                {
                    if (signaturePng is not null)
                    {
                        sig.Item().Height(2.5f, Unit.Centimetre).Image(signaturePng).FitArea();
                    }
                    else
                    {
                        sig.Item().Height(2.5f, Unit.Centimetre);
                    }

                    sig.Item().BorderTop(1).BorderColor(Colors.Grey.Darken2).PaddingTop(2)
                        .Text($"Firma de {c.AssigneeName}").FontSize(9);
                    if (signedAt is { } at)
                    {
                        var how = signChannel == CustodyVoucherSignChannels.CuentaPropia
                            ? "desde su cuenta"
                            : $"en presencia de {witnessName ?? "—"}";
                        sig.Item().Text($"Firmado digitalmente {how} el {PdfLayout.MexicoTime(at):dd/MM/yyyy HH:mm}.")
                            .FontSize(8).FontColor(Colors.Grey.Darken1);
                    }
                });
            });
            page.Footer().Element(f => PdfLayout.Footer(f, now));
        })).GeneratePdf();
    }

    private static string Join(string? a, string? b)
        => string.Join(" ", new[] { a, b }.Where(s => !string.IsNullOrWhiteSpace(s))) is { Length: > 0 } s ? s : "—";
}
