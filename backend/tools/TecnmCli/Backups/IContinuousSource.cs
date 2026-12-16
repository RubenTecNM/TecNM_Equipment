using System.Globalization;
using System.Text.RegularExpressions;

namespace TecnmCli.Backups;

/// <summary>De dónde sale el respaldo continuo: la base en marcha y su carpeta de tránsito.</summary>
internal interface IContinuousSource
{
    /// <summary>Crea el tránsito si falta y devuelve el identificador del clúster.</summary>
    string Prepare(int capMb);
    /// <summary>Motivo si el archivado se cortó (tope o disco lleno); null si está sano.</summary>
    string? CutReason();
    /// <summary>Vacía el tránsito y vuelve a permitir el archivado.</summary>
    void ClearTransit();
    /// <summary>Cierra el segmento en curso y espera a que llegue al tránsito. Todo lo confirmado hasta Hasta queda en Segment o antes.</summary>
    (DateTimeOffset Hasta, string Segment) CloseSegment();
    IReadOnlyList<string> ListTransit();
    Stream OpenTransitTar(IReadOnlyList<string> segments);
    void DeleteTransit(IReadOnlyList<string> segments);
    /// <summary>Respaldo base comprimido; con <paramref name="full"/>, solo lo que cambió desde ese completo.</summary>
    void TakeBase(Stream output, Stream? full);
    /// <summary>Primer segmento de WAL que necesita un respaldo base.</summary>
    string ReadStartSegment(Stream baseFile);
    DateTimeOffset Clock();
    IReadOnlyList<DocRow> ListDocumentRows();
    Stream OpenDocumentsTar(IReadOnlyList<string> storageKeys);
}

internal sealed partial class DockerContinuousSource(Deployment d, BackupPlan plan, Func<bool> apiRunning) : IContinuousSource
{
    internal const string Transit = "/var/lib/postgresql/continuo";
    private const string UtcNow = "to_char(clock_timestamp() AT TIME ZONE 'UTC', 'YYYY-MM-DD\"T\"HH24:MI:SS.US\"Z\"')";
    private DockerBackupSource? _docs;
    private DockerBackupSource Docs => _docs ??= new DockerBackupSource(d, plan.Recursos, apiRunning());

    [GeneratedRegex(@"START WAL LOCATION: \S+ \(file ([0-9A-F]{24})\)")]
    private static partial Regex StartWal();

    private string[] Sh(string script, params string[] args) => d.Compose(["exec", "-T", "db", "nice", "-n", "10", "sh", "-c", script, "sh", .. args]);
    private string Psql(params string[] sql) => DockerBackupSource.Text(Sh(
        "exec psql -X -A -t -q -v ON_ERROR_STOP=1 -U \"$POSTGRES_USER\" -d \"$POSTGRES_DB\" \"$@\"", [.. sql.SelectMany(s => new[] { "-c", s })])).Trim();
    private static DateTimeOffset Time(string s) => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    /// <summary>¿La base arrancó con la configuración del respaldo continuo? (docker-compose.prod.yml; exige recrear el contenedor).</summary>
    public bool ArchivingEnabled() =>
        Psql("SELECT current_setting('archive_mode') = 'on' AND current_setting('summarize_wal') = 'on' AND current_setting('archive_command') LIKE '%archivar-wal.sh%'") == "t";

    internal static CliException NotReady() => new(ExitCodes.NotReady, "CONTINUOUS_NOT_READY",
        "La base todavía no arrancó con la configuración del respaldo continuo.", "Ejecuta tecnm update --yes: reinicia la base unos segundos.");

    public string Prepare(int capMb)
    {
        if (!ArchivingEnabled()) throw NotReady();
        DockerBackupSource.Text(Sh($"mkdir -p {Transit} && echo \"$1\" > {Transit}/tope-kb && chown -R postgres:postgres {Transit} && chmod 700 {Transit}",
            (capMb * 1024L).ToString(CultureInfo.InvariantCulture)));
        return Psql("SELECT system_identifier FROM pg_control_system()");
    }

    /// <summary>Apaga el archivado: sin la carpeta de tránsito, archivar-wal.sh no guarda nada.</summary>
    public void Remove() => DockerBackupSource.Text(Sh($"rm -rf {Transit}"));

    public string? CutReason() =>
        DockerBackupSource.Text(Sh($"cat {Transit}/CORTADA 2>/dev/null || true")).Trim() is { Length: > 0 } why ? why : null;

    // La marca al final: mientras exista no se archiva, así que no se borra un segmento recién llegado.
    public void ClearTransit() => DockerBackupSource.Text(Sh($"rm -f {Transit}/*.zst {Transit}/.*.tmp; rm -f {Transit}/CORTADA"));

    public (DateTimeOffset Hasta, string Segment) CloseSegment()
    {
        // La marca es una transacción posterior a Hasta: PostgreSQL solo puede detenerse en una hora si hay un COMMIT después de ella.
        var lines = Psql($"SELECT {UtcNow}", "SELECT pg_logical_emit_message(true, 'tecnm', 'ciclo')", "SELECT pg_walfile_name(pg_switch_wal())").Split('\n');
        var (hasta, segment) = (Time(lines[0].Trim()), lines[^1].Trim());
        var result = DockerBackupSource.Text(Sh(
            $"i=0; while [ $i -lt 60 ]; do [ -e {Transit}/$1.zst ] && exit 0; [ -e {Transit}/CORTADA ] && break; i=$((i+1)); sleep 1; done; echo no", segment)).Trim();
        if (result.Length > 0) throw new IOException(CutReason() is { } why ? $"el archivado se cortó: {why}" : $"el segmento {segment} no llegó al tránsito en 60 s");
        return (hasta, segment);
    }

    public IReadOnlyList<string> ListTransit() =>
        [.. DockerBackupSource.Text(Sh($"ls {Transit}")).Split('\n').Select(l => l.Trim())
            .Where(l => l.EndsWith(".zst", StringComparison.Ordinal)).Select(l => l[..^4]).Where(WalName.IsSegment).Order(StringComparer.Ordinal)];

    public Stream OpenTransitTar(IReadOnlyList<string> segments)
    {
        var p = DockerBackupSource.Start(Sh($"cd {Transit} && exec tar cf - -T -"), stdin: true);
        using (var w = p.StandardInput) foreach (var s in segments) w.Write(s + ".zst\n");
        return new DockerBackupSource.ProcessOutput(p, p.StandardError.ReadToEndAsync());
    }

    public void DeleteTransit(IReadOnlyList<string> segments)
    {
        foreach (var chunk in segments.Chunk(200))
            DockerBackupSource.Text(Sh($"cd {Transit} && rm -f -- \"$@\"", [.. chunk.Select(s => s + ".zst")]));
    }

    // -X none: el WAL que le falta al respaldo base es el mismo que ya guardan los ciclos.
    public void TakeBase(Stream output, Stream? full) => DockerBackupSource.Run(Sh(
        "set -o pipefail; m=; if [ \"$1\" = dif ]; then m=$(mktemp); zstd -dqc | tar -xOf - backup_manifest > \"$m\" || exit 1; fi; "
        + "timeout 3600 pg_basebackup -U \"$POSTGRES_USER\" -D - -Ft -X none -c fast ${m:+--incremental=\"$m\"} | zstd -q -3; r=$?; [ -z \"$m\" ] || rm -f \"$m\"; exit $r",
        full is null ? "completo" : "dif"), output, full);

    public string ReadStartSegment(Stream baseFile)
    {
        var label = DockerBackupSource.Text(Sh("set -o pipefail; zstd -dqc | tar -xOf - backup_label"), baseFile);
        return StartWal().Match(label) is { Success: true } m ? m.Groups[1].Value : throw new IOException("el respaldo base no trae backup_label");
    }

    public DateTimeOffset Clock() => Time(Psql($"SELECT {UtcNow}"));
    public IReadOnlyList<DocRow> ListDocumentRows() => Docs.ListDocumentRows();
    public Stream OpenDocumentsTar(IReadOnlyList<string> storageKeys) => Docs.OpenDocumentsTar(storageKeys);
}
