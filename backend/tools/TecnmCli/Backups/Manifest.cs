using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TecnmCli.Backups;

internal sealed record ManifestDoc(string StorageKey, string Sha256, long Bytes);

internal sealed record ManifestDb(string Archivo, long Bytes, string Sha256, long UltimoAuditLogId, long DocumentosVigentes);

/// <summary>Manifiesto de un punto de recuperación; un punto existe solo si existe su manifiesto sellado.</summary>
internal sealed record Manifest(
    int Formato, string Punto, string Tipo, DateTimeOffset Creado, string VersionCli, string VersionEsquema,
    ManifestDb Base, IReadOnlyList<ManifestDoc> Documentos, string Sha256Manifiesto)
{
    public static readonly string[] TiposValidos = ["programado", "manual", "previo-a-restaurar", "previo-a-actualizar", "reconstruido"];

    private static readonly JsonSerializerOptions Opts = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private static IReadOnlyList<ManifestDoc> Sorted(IReadOnlyList<ManifestDoc> d) =>
        [.. d.OrderBy(x => x.StorageKey, StringComparer.Ordinal)];

    /// <summary>SHA-256 del JSON canónico: sin sha256Manifiesto, documentos ordenados, sin sangría.</summary>
    private string ComputeHash()
    {
        var node = JsonSerializer.SerializeToNode(this with { Documentos = Sorted(Documentos) }, Opts)!.AsObject();
        node.Remove("sha256Manifiesto");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(node.ToJsonString())));
    }

    // Devuelve una copia: un record posicional es inmutable, no se puede reusar la misma instancia.
    public static Manifest Seal(Manifest m) => m with { Documentos = Sorted(m.Documentos), Sha256Manifiesto = m.ComputeHash() };

    public bool IsSealed() => Sha256Manifiesto == ComputeHash();

    public string ToJson() => JsonSerializer.Serialize(this, Opts);

    public static Manifest? TryParse(string json)
    {
        try
        {
            var m = JsonSerializer.Deserialize<Manifest>(json, Opts);
            if (m is null || m.Formato != 1 || m.Base is null || m.Documentos is null || m.Punto is null
                || m.Sha256Manifiesto is null || !TiposValidos.Contains(m.Tipo)) return null;
            return m;
        }
        catch (JsonException) { return null; }
    }
}
