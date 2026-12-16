using TecnmInventario.Api.Modules.CustodyVouchers;

namespace TecnmInventario.Api.Tests;

/// <summary>Firma dibujada: solo un PNG real, con trazo y de tamaño razonable; el PDF lista cambios solo si los hay.</summary>
public class CustodyVoucherSignatureTests
{
    [Fact]
    public void Firma_con_trazo_es_valida()
        => Assert.Null(CustodyVoucherSignature.Validate(Convert.ToBase64String(TestPng.Create(300, 100, stroke: true)), out _));

    [Fact]
    public void Firma_vacia_o_invalida_se_rechaza()
    {
        Assert.NotNull(CustodyVoucherSignature.Validate("no-es-base64!!", out _));
        Assert.NotNull(CustodyVoucherSignature.Validate(Convert.ToBase64String("%PDF-1.7 hola"u8.ToArray()), out _));
        Assert.NotNull(CustodyVoucherSignature.Validate(Convert.ToBase64String(TestPng.Create(300, 100, stroke: false)), out _));
        Assert.NotNull(CustodyVoucherSignature.Validate(Convert.ToBase64String(new byte[CustodyVoucherSignature.MaxBytes + 1]), out _));
        Assert.NotNull(CustodyVoucherSignature.Validate("", out _));
    }

    [Fact]
    public void Firma_valida_devuelve_los_bytes()
    {
        var png = TestPng.Create(50, 20, stroke: true);
        Assert.Null(CustodyVoucherSignature.Validate(Convert.ToBase64String(png), out var bytes));
        Assert.Equal(png, bytes);
    }

    [Fact]
    public void Vale_pdf_incluye_cambios_solo_si_hay()
    {
        QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;
        var sin = new CustodyVoucherContent("TEC-PC-0001", "Equipo de cómputo", "HP", "ProDesk", "SN1", "Asignado",
            "Lab 1", "Ana López", "Resguardo", DateTime.UtcNow, []);
        var con = sin with { Changes = [new CustodyVoucherChange("Memoria RAM", "16 GB", null, "AGREGADO", DateTime.UtcNow)] };

        Assert.DoesNotContain(CustodyVoucherPdf.Lines(sin), l => l.Contains(CustodyVoucherPdf.ChangesTitle));
        Assert.Contains(CustodyVoucherPdf.Lines(con), l => l.Contains(CustodyVoucherPdf.ChangesTitle));
        Assert.Contains(CustodyVoucherPdf.Lines(con), l => l.Contains("Memoria RAM") && l.Contains("16 GB"));

        var pdf = CustodyVoucherPdf.Render(con, 12, TestPng.Create(300, 100, true), "PRESENCIAL", "Admin Sis", DateTime.UtcNow);
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(pdf, 0, 4));
        Assert.True(CustodyVoucherPdf.Render(sin, 12, null, null, null, null).Length > 1000);
    }
}
