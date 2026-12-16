using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace TecnmCli.Backups;

/// <summary>Otro proceso tiene el candado del destino y no se soltó en el tiempo de espera.</summary>
internal sealed class BackupBusyException(string message) : Exception(message);

internal sealed class DestinationLock(FileStream fs) : IDisposable
{
    public void Dispose() => fs.Dispose();
}

/// <summary>Carpeta de respaldos: solo se escribe si tiene el marcador con el mismo repoId.</summary>
internal sealed class BackupDestination
{
    public const string MarkerName = ".tecnm-respaldos";
    private static readonly JsonSerializerOptions Opts = new(JsonSerializerDefaults.Web);

    private BackupDestination(string root, string repoId) { Root = root; RepoId = repoId; }

    public string Root { get; }
    public string RepoId { get; }
    public string TmpDir => Path.Combine(Root, ".tmp");
    internal Func<long>? FreeBytesOverride { get; set; }

    private sealed record Marker(string RepoId, int Formato);

    /// <summary>repoId del marcador de la carpeta; null si no hay marcador legible.</summary>
    internal static string? ReadRepoId(string path)
    {
        try { return JsonSerializer.Deserialize<Marker>(File.ReadAllText(Path.Combine(path, MarkerName)), Opts)?.RepoId; }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    public static BackupDestination Init(string path, string repoId)
    {
        var root = Path.GetFullPath(path);
        if (File.Exists(Path.Combine(root, MarkerName)))
        {
            if (ReadRepoId(root) != repoId)
                throw new CliException(ExitCodes.Usage, "BACKUP_DEST_OTHER_REPO", $"La carpeta {root} pertenece a otro repositorio de respaldos.", "Elige otra carpeta.");
        }
        else
        {
            // Los respaldos del formato anterior (database/backups/) conviven con los puntos: no son "otros archivos".
            if (HasForeignFiles(root))
                throw new CliException(ExitCodes.Usage, "BACKUP_DEST_NOT_EMPTY", $"La carpeta {root} tiene archivos y no es un destino de respaldos.", "Usa una subcarpeta tecnm-respaldos/ dentro de ella.");
            Directory.CreateDirectory(root);
            AtomicFiles.WriteTextAtomic(Path.Combine(root, MarkerName), JsonSerializer.Serialize(new Marker(repoId, 1), Opts));
        }
        return new BackupDestination(root, repoId);
    }

    /// <summary>¿La carpeta existe y tiene algo que no es de respaldos (ni del formato anterior)? Así no se adopta.</summary>
    /// <exception cref="CliException">No se pudo listar la carpeta (permisos, red).</exception>
    internal static bool HasForeignFiles(string root)
    {
        try
        {
            AtomicFiles.Fault?.Invoke("dest:list:" + root);
            return Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Select(Path.GetFileName).Any(n => !IsLegacy(n!));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new CliException(ExitCodes.Usage, "BACKUP_DEST_UNREADABLE", $"No se puede leer el contenido de {root}: {e.Message}",
                "Revisa los permisos de la carpeta (o la red) o elige otra; no se guardó nada.");
        }
    }

    private static bool IsLegacy(string name) =>
        name == "respaldo.log" || BackupFiles.Stamps([name]).Count > 0
        || (name.StartsWith(BackupFiles.DocsPrefix, StringComparison.Ordinal) && name.EndsWith(BackupFiles.DocsExtension, StringComparison.Ordinal));

    /// <summary>Nunca crea nada: null si no existe, no hay marcador o es de otro repositorio.</summary>
    public static BackupDestination? TryOpen(string path, string repoId)
    {
        var root = Path.GetFullPath(path);
        return ReadRepoId(root) == repoId ? new BackupDestination(root, repoId) : null;
    }

    public string BlobPath(string sha256) => Path.Combine(Root, "almacen", sha256[..2], sha256);
    public string PointDir(string id) => Path.Combine(Root, "puntos", id);
    private string ManifestPath(string id) => Path.Combine(PointDir(id), "manifiesto.json");

    /// <summary>Candado del respaldo continuo: aparte, para que un ciclo de 5 minutos no espere a una verificación larga.</summary>
    public const string ContinuousLock = ".candado-continuo";

    public DestinationLock Lock(TimeSpan wait, string name = ".candado")
    {
        Directory.CreateDirectory(Root);
        var path = Path.Combine(Root, name);
        var deadline = DateTime.UtcNow + wait;
        while (true)
        {
            try { return new DestinationLock(new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)); }
            catch (IOException)
            {
                var left = deadline - DateTime.UtcNow;
                if (left <= TimeSpan.Zero)
                    throw new BackupBusyException("Otro proceso está usando el destino de respaldos.");
                Thread.Sleep(left < TimeSpan.FromSeconds(2) ? left : TimeSpan.FromSeconds(2));
            }
        }
    }

    public bool HasBlob(string sha256) => File.Exists(BlobPath(sha256));

    /// <summary>Carpetas de puntos que tienen manifiesto.json, aunque esté dañado; quien llama detecta el daño con <c>ReadManifest(id) == null</c>.</summary>
    public IReadOnlyList<string> PointIds()
    {
        var dir = Path.Combine(Root, "puntos");
        if (!Directory.Exists(dir)) return [];
        return [.. Directory.EnumerateDirectories(dir).Where(d => File.Exists(Path.Combine(d, "manifiesto.json")))
            .Select(d => Path.GetFileName(d)).Order(StringComparer.Ordinal)];
    }

    public Manifest? ReadManifest(string id)
    {
        try
        {
            var m = Manifest.TryParse(File.ReadAllText(ManifestPath(id)));
            return m is not null && m.IsSealed() ? m : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>El manifiesto es siempre lo último en aparecer: sin él el punto no existe.</summary>
    public void PublishManifest(Manifest m)
    {
        AtomicFiles.WriteTextAtomic(Path.Combine(PointDir(m.Punto), "LEEME.txt"), Readme);
        using var ms = new MemoryStream(new UTF8Encoding(false).GetBytes(m.ToJson()));
        var staged = AtomicFiles.Stage(TmpDir, ms);
        AtomicFiles.Publish(staged, ManifestPath(m.Punto));
    }

    public bool IsPinned(string id) => File.Exists(Path.Combine(PointDir(id), "FIJADO"));

    public void Pin(string id, bool pinned)
    {
        var f = Path.Combine(PointDir(id), "FIJADO");
        if (pinned) AtomicFiles.WriteTextAtomic(f, "fijado\n");
        else File.Delete(f);
    }

    public long FreeBytes()
    {
        if (FreeBytesOverride is { } o) return o();
        return FreeBytesAt(Root);
    }

    /// <summary>Espacio libre de la unidad o recurso de una carpeta que existe (también antes de tener marcador).</summary>
    public static long FreeBytesAt(string dir)
    {
        // GetDiskFreeSpaceEx sirve también para rutas UNC, donde DriveInfo no.
        if (OperatingSystem.IsWindows())
        {
            if (!GetDiskFreeSpaceEx(DiskQueryPath(dir), out var free, out _, out _))
                throw new IOException($"No se pudo leer el espacio libre de {dir}.", new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
            return (long)free;
        }
        return new DriveInfo(dir).AvailableFreeSpace;
    }

    /// <summary>Las rutas UNC (\\srv\share\dir) exigen barra final para GetDiskFreeSpaceEx.</summary>
    internal static string DiskQueryPath(string root) => Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDiskFreeSpaceEx(string dir, out ulong freeToCaller, out ulong total, out ulong totalFree);

    private const string Readme = """
        RESTAURACION MANUAL DE ESTE PUNTO

        Este punto se compone de base.dump (base de datos, formato pg_dump -Fc) y de los
        documentos listados en manifiesto.json. Cada documento esta en
        <destino>/almacen/<2 primeros caracteres del sha256>/<sha256> y debe copiarse a la
        ruta indicada por su "storageKey" dentro del almacen de documentos de la aplicacion.

        1. Restaurar la base:
             pg_restore --clean --if-exists -d <base> base.dump

        2. Copiar los documentos. PowerShell (ejecutar en la carpeta del destino, con $dest = carpeta de documentos):
             $m = Get-Content puntos\<punto>\manifiesto.json -Raw | ConvertFrom-Json
             foreach ($d in $m.documentos) {
               $t = Join-Path $dest $d.storageKey
               New-Item -ItemType Directory -Force (Split-Path $t) | Out-Null
               Copy-Item "almacen\$($d.sha256.Substring(0,2))\$($d.sha256)" $t
             }

           sh (requiere jq):
             jq -r '.documentos[] | "\(.sha256) \(.storageKey)"' puntos/<punto>/manifiesto.json |
             while read sha key; do
               mkdir -p "$DEST/$(dirname "$key")"
               cp "almacen/$(echo $sha | cut -c1-2)/$sha" "$DEST/$key"
             done

        3. Verificar que el sha256 de cada archivo copiado coincide con el del manifiesto.
        """;
}
