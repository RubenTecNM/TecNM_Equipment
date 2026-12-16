using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TecnmCli.Backups;

/// <summary>Respaldo base de una cadena: "completo" o "diferencial". Desde: primer segmento de WAL que necesita. Fin: desde ahí se puede volver.</summary>
internal sealed record ChainBase(string Tipo, string Archivo, long Bytes, string Sha256, DateTimeOffset Fin, string Desde);

/// <summary>cadena.json: un completo y sus diferenciales, sellado con hash. Cortada: motivo por el que ya no recibe ciclos.</summary>
internal sealed record Chain(int Formato, string Id, DateTimeOffset Creada, string Sistema, IReadOnlyList<ChainBase> Bases, string? Cortada, string Sello)
{
    private static readonly JsonSerializerOptions Opts = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private string Hash() => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(this with { Sello = "" }, Opts))));
    public Chain Seal() => this with { Sello = Hash() };
    public string ToJson() => JsonSerializer.Serialize(this, Opts);

    public static Chain? TryParse(string json)
    {
        try
        {
            var c = JsonSerializer.Deserialize<Chain>(json, Opts);
            return c is { Formato: 1, Id: not null, Bases.Count: > 0 } && c.Sello == c.Hash() ? c : null;
        }
        catch (JsonException) { return null; }
    }
}

internal sealed record WalFile(string Nombre, string Sha256, long Bytes);

/// <summary>Un ciclo terminado: con su WAL se puede volver a cualquier instante hasta Hasta. Faltan: documentos que la base nombra y no están en disco.</summary>
internal sealed record ChainCycle(DateTimeOffset Hasta, IReadOnlyList<WalFile> Wal, IReadOnlyList<ManifestDoc> Documentos, IReadOnlyList<string> Faltan);

/// <summary>Última corrida del continuo (continuo/estado.json): lo leen el panel y "tecnm status".</summary>
internal sealed record ContinuousState(DateTimeOffset At, bool Ok, string? Detalle, DateTimeOffset? Hasta, string? SegundoPendiente);

/// <summary>Nombres de segmentos de WAL: 24 dígitos hexadecimales (línea de tiempo, registro, segmento de 16 MB).</summary>
internal static partial class WalName
{
    [GeneratedRegex("^[0-9A-F]{24}$")]
    private static partial Regex Format();

    public static bool IsSegment(string name) => Format().IsMatch(name);

    public static string Next(string name)
    {
        var log = uint.Parse(name.AsSpan(8, 8), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        var seg = uint.Parse(name.AsSpan(16, 8), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        (log, seg) = seg >= 0xFF ? (log + 1, 0) : (log, seg + 1);
        return name[..8] + log.ToString("X8", CultureInfo.InvariantCulture) + seg.ToString("X8", CultureInfo.InvariantCulture);
    }
}

/// <summary>Carpeta continuo/ de un destino (specs/respaldos-continuos.design.md). Una cadena existe solo si existe su cadena.json.</summary>
internal sealed partial class ChainStore(BackupDestination dest)
{
    private static readonly JsonSerializerOptions Opts = new(JsonSerializerDefaults.Web);

    [GeneratedRegex(@"^\d{8}-\d{6}$")]
    private static partial Regex IdFormat();

    public BackupDestination Dest => dest;
    public string Root => Path.Combine(dest.Root, "continuo");
    public string Dir(string id) => Path.Combine(Root, id);
    public string BasePath(string id, ChainBase b) => Path.Combine(Dir(id), Path.GetFileName(b.Archivo));
    public string WalPath(string id, string name) => Path.Combine(Dir(id), "wal", Path.GetFileName(name) + ".zst");
    private string ManifestPath(string id) => Path.Combine(Dir(id), "cadena.json");
    private string CyclesPath(string id) => Path.Combine(Dir(id), "ciclos.jsonl");
    private string StatePath => Path.Combine(Root, "estado.json");

    public DestinationLock Lock(TimeSpan wait) => dest.Lock(wait, BackupDestination.ContinuousLock);

    /// <summary>Cadenas publicadas, de la más vieja a la más nueva (también las dañadas: Read devuelve null).</summary>
    public IReadOnlyList<string> Ids() => !Directory.Exists(Root) ? []
        : [.. Directory.EnumerateDirectories(Root).Where(d => File.Exists(Path.Combine(d, "cadena.json")))
            .Select(d => Path.GetFileName(d)).Where(n => IdFormat().IsMatch(n)).Order(StringComparer.Ordinal)];

    public Chain? Read(string id)
    {
        try { return Chain.TryParse(File.ReadAllText(ManifestPath(id))) is { } c && c.Id == id ? c : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    public Chain Write(Chain c)
    {
        var s = c.Seal();
        AtomicFiles.WriteTextAtomic(ManifestPath(s.Id), s.ToJson());
        return s;
    }

    private static bool Valid(ChainCycle c) => c.Wal is not null && c.Documentos is not null && c.Faltan is not null;
    public IReadOnlyList<ChainCycle> Cycles(string id) => JsonLines.Read<ChainCycle>(CyclesPath(id), Valid);
    public void AppendCycle(string id, ChainCycle c) => JsonLines.Append(CyclesPath(id), c);

    /// <summary>Documentos que nombran las cadenas; null si algo no se pudo leer entero (entonces la limpieza no borra del almacén).</summary>
    public IReadOnlySet<string>? ReferencedDocuments()
    {
        var all = new HashSet<string>(StringComparer.Ordinal);
        if (!Directory.Exists(Root)) return all;
        foreach (var id in Ids())
        {
            if (Read(id) is null) return null;
            var cycles = Cycles(id);
            if (File.Exists(CyclesPath(id)) && File.ReadLines(CyclesPath(id)).Count(l => l.Length > 0) != cycles.Count) return null;
            foreach (var d in cycles.SelectMany(c => c.Documentos)) all.Add(d.Sha256);
        }
        return all;
    }

    public ContinuousState? ReadState()
    {
        try { return JsonSerializer.Deserialize<ContinuousState>(File.ReadAllText(StatePath), Opts); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    public void WriteState(ContinuousState s) => AtomicFiles.WriteTextAtomic(StatePath, JsonSerializer.Serialize(s, Opts));

    /// <summary>
    /// Borra cadenas enteras que terminaron hace más de <paramref name="days"/> días. Nunca la vigente (la última) ni la
    /// última sana, ni una que no se pudo leer. Primero cadena.json: un corte deja un resto que aquí mismo se limpia.
    /// </summary>
    public int Clean(int days, DateTimeOffset now)
    {
        if (!Directory.Exists(Root)) return 0;
        var ids = Ids();
        var healthy = ids.LastOrDefault(i => Read(i) is not null && Cycles(i).Count > 0);
        var removed = 0;
        foreach (var id in ids)
        {
            if (id == ids[^1] || id == healthy || Read(id) is not { } c) continue;
            var end = Cycles(id).Select(x => x.Hasta).Append(c.Creada).Max();
            if (end >= now - TimeSpan.FromDays(days)) continue;
            File.Delete(ManifestPath(id));
            Directory.Delete(Dir(id), recursive: true);
            removed++;
        }
        foreach (var dir in new DirectoryInfo(Root).EnumerateDirectories())
            if (IdFormat().IsMatch(dir.Name) && !File.Exists(ManifestPath(dir.Name)) && dir.LastWriteTimeUtc < now.UtcDateTime - TimeSpan.FromHours(24))
                dir.Delete(recursive: true);
        return removed;
    }

    /// <summary>Copia a <paramref name="to"/> lo que le falte. null = al día; si no, por qué quedó pendiente. Solo lee los ciclos nuevos.</summary>
    public string? CopyTo(ChainStore to, DateTimeOffset now)
    {
        try
        {
            if (BackupDestination.TryOpen(to.Dest.Root, to.Dest.RepoId) is null) return Syncer.Unavailable;
            using var _ = to.Lock(TimeSpan.FromSeconds(20));
            foreach (var id in Ids())
            {
                if (Read(id) is not { } c) return $"la cadena {id} está dañada en el principal";
                bool Put(string src, string sha, long bytes, string dst) =>
                    (new FileInfo(dst) is { Exists: true } f && f.Length == bytes) || Syncer.CopyVerified(src, sha, to.Dest, dst, now);
                foreach (var b in c.Bases)
                    if (!Put(BasePath(id, b), b.Sha256, b.Bytes, to.BasePath(id, b))) return $"{b.Archivo} de {id} está dañado en el principal";
                if (to.Read(id)?.Sello != c.Sello) to.Write(c);
                var (mine, theirs) = (Cycles(id), to.Cycles(id).Count);
                foreach (var cycle in mine.Skip(theirs))
                {
                    foreach (var w in cycle.Wal)
                        if (!Put(WalPath(id, w.Nombre), w.Sha256, w.Bytes, to.WalPath(id, w.Nombre))) return $"el segmento {w.Nombre} está dañado en el principal";
                    foreach (var d in cycle.Documentos)
                        if (!Put(dest.BlobPath(d.Sha256), d.Sha256, d.Bytes, to.Dest.BlobPath(d.Sha256))) return $"el documento {d.StorageKey} está dañado en el principal";
                    to.AppendCycle(id, cycle);
                }
            }
            return null;
        }
        catch (BackupBusyException) { return "segundo destino ocupado"; }
        catch (Syncer.SourceUnreadableException e) { return $"no se pudo leer el principal: {e.Message}"; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return BackupDestination.TryOpen(to.Dest.Root, to.Dest.RepoId) is null ? Syncer.Unavailable : $"no se pudo escribir en el segundo destino: {e.Message}";
        }
    }

    internal static bool HashIs(string path, string sha)
    {
        try
        {
            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return AtomicFiles.Sha256Hex(f) == sha;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    private sealed record Item(string Path, string? From, string Sha, long Bytes);

    /// <summary>
    /// Revisa las cadenas (full: relee cada archivo; si no, existencia y tamaño de la última) y repone lo dañado desde
    /// el otro destino. Devuelve lo que quedó dañado. Los archivos nunca cambian: se lee sin candado para no frenar los ciclos.
    /// </summary>
    public (int Checked, int Repaired, IReadOnlyList<string> Damaged) Verify(ChainStore? other, bool full, DateTimeOffset now)
    {
        int count = 0, repaired = 0;
        var damaged = new List<string>();
        foreach (var id in full ? Ids() : Ids().TakeLast(1))
        {
            count++;
            var c = Read(id);
            if (c is null)
            {
                if (other?.Read(id) is { } sane && TryRepair(() => Write(sane) is not null)) (c, repaired) = (sane, repaired + 1);
                else { damaged.Add($"continuo/{id}: cadena.json"); continue; }
            }
            var cycles = Cycles(id);
            var files = c.Bases.Select(b => new Item(BasePath(id, b), other?.BasePath(id, b), b.Sha256, b.Bytes))
                .Concat(cycles.SelectMany(x => x.Wal).Select(w => new Item(WalPath(id, w.Nombre), other?.WalPath(id, w.Nombre), w.Sha256, w.Bytes)))
                .Concat(cycles.SelectMany(x => x.Documentos).DistinctBy(d => d.Sha256).Select(d => new Item(dest.BlobPath(d.Sha256), other?.Dest.BlobPath(d.Sha256), d.Sha256, d.Bytes)));
            foreach (var f in files)
            {
                count++;
                if (full ? HashIs(f.Path, f.Sha) : new FileInfo(f.Path) is { Exists: true } i && i.Length == f.Bytes) continue;
                if (Read(id) is null) break; // la limpieza borró la cadena mientras se leía
                if (f.From is not null && File.Exists(f.From) && TryRepair(() => Syncer.CopyVerified(f.From, f.Sha, dest, f.Path, now))) repaired++;
                else damaged.Add($"continuo/{id}: {Path.GetFileName(f.Path)}");
            }
        }
        return (count, repaired, damaged);
    }

    private bool TryRepair(Func<bool> repair)
    {
        try
        {
            using var _ = Lock(TimeSpan.FromSeconds(20));
            return repair();
        }
        catch (Exception e) when (e is BackupBusyException or Syncer.SourceUnreadableException or InvalidDataException or IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Periodos a los que se puede volver, del más viejo al más nuevo; los seguidos se unen.</summary>
    public IReadOnlyList<(DateTimeOffset Desde, DateTimeOffset Hasta)> Windows()
    {
        var list = new List<(DateTimeOffset Desde, DateTimeOffset Hasta)>();
        foreach (var id in Ids())
        {
            if (Read(id) is not { } c || Cycles(id).LastOrDefault() is not { } last || last.Hasta < c.Bases[0].Fin) continue;
            if (list.Count > 0 && c.Bases[0].Fin <= list[^1].Hasta) list[^1] = (list[^1].Desde, last.Hasta);
            else list.Add((c.Bases[0].Fin, last.Hasta));
        }
        return list;
    }

    /// <summary>Lo que ocupan las cadenas, sin contar los documentos (están en el almacén).</summary>
    public long Bytes() => Directory.Exists(Root) ? new DirectoryInfo(Root).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) : 0;
}
