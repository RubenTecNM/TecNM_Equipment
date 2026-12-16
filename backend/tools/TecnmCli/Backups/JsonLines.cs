using System.Text;
using System.Text.Json;

namespace TecnmCli.Backups;

/// <summary>Archivo que solo crece, un objeto JSON por línea. Una línea cortada (apagón) se ignora al leer y la siguiente escritura la quita.</summary>
internal static class JsonLines
{
    private static readonly JsonSerializerOptions Opts = new(JsonSerializerDefaults.Web);

    public static void Append<T>(string path, T item)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        var prefix = "";
        if (fs.Length > 0)
        {
            fs.Seek(-1, SeekOrigin.End);
            if (fs.ReadByte() != '\n')
            {
                // Un corte dejó la última línea sin terminar: si está completa solo le falta el salto; si no, se quita.
                var all = new byte[fs.Length];
                fs.Position = 0;
                fs.ReadExactly(all);
                var start = Array.LastIndexOf(all, (byte)'\n') + 1;
                try
                {
                    using var _ = JsonDocument.Parse(all.AsMemory(start));
                    prefix = "\n";
                }
                catch (JsonException) { fs.SetLength(start); }
            }
        }
        fs.Seek(0, SeekOrigin.End);
        fs.Write(new UTF8Encoding(false).GetBytes(prefix + JsonSerializer.Serialize(item, Opts) + "\n"));
        fs.Flush(true);
    }

    public static IReadOnlyList<T> Read<T>(string path, Func<T, bool> valid) where T : class
    {
        if (!File.Exists(path)) return [];
        var list = new List<T>();
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var sr = new StreamReader(fs);
        while (sr.ReadLine() is { } line)
        {
            try
            {
                if (JsonSerializer.Deserialize<T>(line, Opts) is { } x && valid(x)) list.Add(x);
            }
            catch (JsonException) { }
        }
        return list;
    }
}
