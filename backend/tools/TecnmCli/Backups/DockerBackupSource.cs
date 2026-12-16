using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace TecnmCli.Backups;

/// <summary>
/// Fuente real: docker compose exec en los contenedores db y api, con la prioridad de ResourcePolicy.
/// Documentos: volumen en /data/documents (Dockerfile Storage__LocalPath, compose "documents:/data/documents");
/// storageKey es la ruta relativa a esa raíz (LocalDiskFileStorageService.ResolveSafePath).
/// Con la api detenida (o reiniciándose), sus comandos van a un contenedor de un solo uso con el mismo volumen.
/// </summary>
internal sealed class DockerBackupSource(Deployment d, ResourcePolicy r, bool apiRunning) : IBackupSource
{
    private const string DocumentsRoot = "/data/documents";

    // ionice puede faltar o estar bloqueado en una imagen: se prueba y, si no sirve, queda solo nice.
    private const string LowPriority =
        "if ionice -c3 true >/dev/null 2>&1; then exec nice -n 19 ionice -c3 \"$@\"; else exec nice -n 19 \"$@\"; fi";

    private string[] Exec(string service, params string[] cmd) => d.Compose(Deployment.ServiceCommand(service, service != "api" || apiRunning, r.Prioridad switch
    {
        "baja" => ["sh", "-c", LowPriority, "sh", .. cmd],
        "normal" => ["nice", "-n", "10", .. cmd],
        _ => cmd,
    }));

    private string[] Psql(string sql)
    {
        var env = d.Env;
        return Exec("db", "psql", "-X", "-A", "-t", "-q", "-v", "ON_ERROR_STOP=1", "-F", "\t",
            "-U", env["POSTGRES_USER"], "-d", env["POSTGRES_DB"], "-c", sql);
    }

    internal string Query(string sql) => Text(Psql(sql));

    internal const string MarkerSql = "SELECT (SELECT coalesce(max(audit_log_id), 0) FROM inventario.audit_log), (SELECT count(*) FROM inventario.documents)";
    internal const string DocumentsSql = "SELECT storage_key, size_bytes FROM inventario.documents";

    internal static IReadOnlyList<DocRow> ParseRows(string text) =>
        [.. Lines(text).Select(l => l.Split('\t')).Select(c => new DocRow(c[0], long.Parse(c[1], CultureInfo.InvariantCulture)))];

    private static string[] Lines(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public ChangeMarker ReadChangeMarker()
    {
        var cols = Text(Psql(MarkerSql))
            .Trim().Split('\t');
        return new ChangeMarker(long.Parse(cols[0], CultureInfo.InvariantCulture), long.Parse(cols[1], CultureInfo.InvariantCulture));
    }

    public void DumpDatabase(Stream output)
    {
        var env = d.Env;
        Run(Exec("db", "pg_dump", "-Fc", "-Z", "zstd:3", "-U", env["POSTGRES_USER"], "-d", env["POSTGRES_DB"]), output);
    }

    public IReadOnlyList<DocRow> ListDocumentRows() => ParseRows(Text(Psql(DocumentsSql)));

    // Un nombre raro (tab o salto de línea) no debe tumbar el listado: lo que no parsea se ignora; las filas de la base
    // deciden el manifiesto y una fila sin archivo falla el punto con su nombre.
    public IReadOnlyList<DocFile> ListDocumentFiles() =>
        [.. Text(Exec("api", "find", DocumentsRoot, "-type", "f", "-printf", "%P\\t%s\\t%T@\\n")).Split('\n')
            .Select(ParseFindLine).OfType<DocFile>()];

    /// <summary>"clave\ttamaño\tfecha-unix"; se parte por los dos últimos tabs porque la clave podría traer tabs.</summary>
    internal static DocFile? ParseFindLine(string line)
    {
        var t2 = line.LastIndexOf('\t');
        var t1 = t2 > 0 ? line.LastIndexOf('\t', t2 - 1) : -1;
        if (t1 <= 0
            || !long.TryParse(line.AsSpan(t1 + 1, t2 - t1 - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var size)
            || !decimal.TryParse(line.AsSpan(t2 + 1), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var secs))
            return null;
        return new DocFile(line[..t1], size, DateTimeOffset.UnixEpoch.AddTicks((long)(secs * TimeSpan.TicksPerSecond)));
    }

    public Stream OpenDocumentsTar(IReadOnlyList<string> storageKeys)
    {
        var p = Start(Exec("api", "tar", "cf", "-", "-C", DocumentsRoot, "--verbatim-files-from", "-T", "-"), stdin: true);
        var names = Encoding.UTF8.GetBytes(string.Join("\n", storageKeys) + "\n");
        // Si tar termina antes (error), la tubería se cierra: el error llega por el código de salida.
        _ = Task.Run(() => { try { using var i = p.StandardInput.BaseStream; i.Write(names); } catch (IOException) { } });
        return new ProcessOutput(p, p.StandardError.ReadToEndAsync());
    }

    internal static Process Start(string[] args, bool stdin)
    {
        var psi = new ProcessStartInfo("docker")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = stdin,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        return Process.Start(psi) ?? throw new IOException("No se pudo iniciar docker.");
    }

    internal static void Run(string[] args, Stream output, Stream? input = null)
    {
        using var p = Start(args, stdin: input is not null);
        var err = p.StandardError.ReadToEndAsync();
        // Si el comando termina antes de leer todo, la tubería se cierra: manda su código de salida.
        if (input is not null)
            _ = Task.Run(() => { try { using var i = p.StandardInput.BaseStream; input.CopyTo(i); } catch (Exception e) when (e is IOException or ObjectDisposedException) { } });
        p.StandardOutput.BaseStream.CopyTo(output);
        p.WaitForExit();
        if (p.ExitCode != 0) throw new IOException($"Falló un comando en el contenedor: {err.Result.Trim()}");
    }

    internal static string Text(string[] args, Stream? input = null)
    {
        using var ms = new MemoryStream();
        Run(args, ms, input);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    /// <summary>stdout de un proceso; al cerrarlo espera el fin y falla si el proceso falló (tar avisa archivos que cambiaron).</summary>
    internal sealed class ProcessOutput(Process p, Task<string> stderr) : Stream
    {
        private readonly Stream _out = p.StandardOutput.BaseStream;
        private bool _disposed;

        public override int Read(byte[] buffer, int offset, int count) => _out.Read(buffer, offset, count);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_disposed)
            {
                _disposed = true;
                using (p)
                {
                    _out.CopyTo(Null); // el relleno final del tar; sin esto el proceso podría quedar bloqueado escribiendo
                    p.WaitForExit();
                    if (p.ExitCode != 0) throw new SourceReadException($"tar falló en el contenedor: {stderr.Result.Trim()}");
                }
            }
            base.Dispose(disposing);
        }
    }
}
