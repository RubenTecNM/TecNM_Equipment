using TecnmCli.Backups;

namespace TecnmInventario.Api.Tests.CliBackups;

public class ManifestTests
{
    private static Manifest Sample(params ManifestDoc[] docs) => new(
        1, "20261214-020000", "programado", new DateTimeOffset(2026, 12, 14, 2, 0, 7, TimeSpan.FromHours(-6)),
        "1.0", "20261201", new ManifestDb("base.dump", 307200, "ab", 48211, 812), docs, "");

    private static readonly ManifestDoc A = new("2026/12/a.pdf", "aa", 10);
    private static readonly ManifestDoc B = new("2026/12/b.pdf", "bb", 20);

    [Fact]
    public void Seal_es_estable_y_detecta_cambios()
    {
        var s1 = Manifest.Seal(Sample(A, B));
        var s2 = Manifest.Seal(s1);
        Assert.Equal(s1.Sha256Manifiesto, s2.Sha256Manifiesto);
        Assert.True(s1.IsSealed());

        Assert.Equal(s1.Sha256Manifiesto, Manifest.Seal(Sample(B, A)).Sha256Manifiesto);

        var tampered = s1 with { Documentos = [A with { Bytes = 11 }, B] };
        Assert.False(tampered.IsSealed());
    }

    [Fact]
    public void ToJson_usa_camelCase_y_hace_viaje_de_ida_y_vuelta()
    {
        var s = Manifest.Seal(Sample(A));
        var json = s.ToJson();
        Assert.Contains("\"versionCli\"", json);
        Assert.Contains("\"ultimoAuditLogId\"", json);
        var back = Manifest.TryParse(json);
        Assert.NotNull(back);
        Assert.True(back!.IsSealed());
        Assert.Equal(s.Creado, back.Creado);
    }

    [Fact]
    public void TryParse_rechaza_basura_y_formato_desconocido()
    {
        var json = Manifest.Seal(Sample(A)).ToJson();
        Assert.Null(Manifest.TryParse(json[..(json.Length / 2)]));
        Assert.Null(Manifest.TryParse("null"));
        Assert.Null(Manifest.TryParse(json.Replace("\"formato\": 1", "\"formato\": 2")));
        Assert.Null(Manifest.TryParse(json.Replace("programado", "otro")));
    }
}
