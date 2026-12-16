using System.Text.Json;

namespace TecnmCli.Backups;

/// <summary>Caché storageKey → (tamaño, fecha, sha256) para no releer documentos ya guardados. Ausente o dañado → vacío.</summary>
internal sealed class DocumentIndex
{
    private sealed record Entry(long Bytes, DateTimeOffset Modified, string Sha256);

    private static readonly JsonSerializerOptions Opts = new(JsonSerializerDefaults.Web);
    private readonly string _path;
    private readonly Dictionary<string, Entry> _entries;

    public DocumentIndex(string path)
    {
        _path = path;
        try { _entries = JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(path), Opts) ?? []; }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { _entries = []; }
    }

    public bool TryGet(DocFile f, out string sha256)
    {
        sha256 = "";
        if (!_entries.TryGetValue(f.StorageKey, out var e) || e is null || e.Bytes != f.Bytes || e.Modified != f.Modified
            || e.Sha256 is not { Length: 64 }) return false;
        sha256 = e.Sha256;
        return true;
    }

    public void Set(DocFile f, string sha256) => _entries[f.StorageKey] = new Entry(f.Bytes, f.Modified, sha256);

    public void Save() => AtomicFiles.WriteTextAtomic(_path, JsonSerializer.Serialize(_entries, Opts));
}
