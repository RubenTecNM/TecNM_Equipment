using System.Security.Cryptography;

namespace TecnmCli.Backups;

/// <summary>Escritura a temporal, verificación por hash y renombrado atómico.</summary>
internal static class AtomicFiles
{
    internal sealed record Staged(string TmpPath, string Sha256, long Bytes);

    /// <summary>Gancho de pruebas: recibe la etapa ("stage", "publish:before-move") y puede lanzar.</summary>
    internal static Action<string>? Fault;

    public static string Sha256Hex(Stream s) => Convert.ToHexStringLower(SHA256.HashData(s));

    private static string HashFile(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Sha256Hex(fs);
    }

    public static Staged Stage(string tmpDir, Stream content)
    {
        Directory.CreateDirectory(tmpDir);
        var tmp = Path.Combine(tmpDir, Guid.NewGuid().ToString("N"));
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long bytes = 0;
        try
        {
            using var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var buf = new byte[81920];
            int n;
            while ((n = content.Read(buf, 0, buf.Length)) > 0)
            {
                hash.AppendData(buf, 0, n);
                fs.Write(buf, 0, n);
                bytes += n;
            }
            Fault?.Invoke("stage");
            fs.Flush(true);
        }
        catch
        {
            // Un temporal a medias nunca sirve; sin esto, un origen ilegible deja uno nuevo en cada corrida.
            try { File.Delete(tmp); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw;
        }
        return new Staged(tmp, Convert.ToHexStringLower(hash.GetHashAndReset()), bytes);
    }

    public static void Publish(Staged f, string finalPath)
    {
        if (HashFile(f.TmpPath) != f.Sha256)
            throw new InvalidDataException($"El temporal no coincide con su hash: {f.TmpPath}");
        if (File.Exists(finalPath) && HashFile(finalPath) == f.Sha256)
        {
            File.Delete(f.TmpPath);
            return;
        }
        var dir = Path.GetDirectoryName(Path.GetFullPath(finalPath))!;
        Directory.CreateDirectory(dir);
        Fault?.Invoke("publish:before-move");
        try { File.Move(f.TmpPath, finalPath, overwrite: false); }
        // Un punto y un ciclo continuo pueden publicar a la vez el mismo documento del almacén: gana el primero.
        catch (IOException) when (File.Exists(finalPath) && File.Exists(f.TmpPath) && HashFile(finalPath) == f.Sha256)
        {
            File.Delete(f.TmpPath);
            return;
        }
        FsyncDirectory(dir);
    }

    public static void WriteTextAtomic(string path, string text)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, "." + Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var bytes = new System.Text.UTF8Encoding(false).GetBytes(text);
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(true);
            }
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch (IOException) { }
            throw;
        }
        FsyncDirectory(dir);
    }

    // Mejor esfuerzo: en Windows no se puede abrir una carpeta como archivo.
    private static void FsyncDirectory(string dir)
    {
        if (OperatingSystem.IsWindows()) return;
        try
        {
            using var h = File.OpenHandle(dir, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            RandomAccess.FlushToDisk(h);
        }
        catch (Exception) { }
    }
}
