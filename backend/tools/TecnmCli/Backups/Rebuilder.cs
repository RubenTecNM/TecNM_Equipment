using System.Formats.Tar;
using System.Globalization;

namespace TecnmCli.Backups;

/// <summary>Lo que hace falta para volver a un instante: un completo, a lo más un diferencial y el WAL seguido hasta esa hora, todo verificado.</summary>
internal sealed record RecoveryPlan(ChainStore Store, Chain Chain, ChainBase? Differential, IReadOnlyList<WalFile> Wal);

/// <summary>Reconstrucción a una fecha y hora (specs/respaldos-continuos.design.md): elegir la cadena y levantarla en un contenedor sin red.</summary>
internal static class Rebuilder
{
    /// <summary>
    /// La cadena más nueva que cubre la hora, del primer destino que la tenga sana; con un diferencial dañado se usa el
    /// anterior o solo el completo (más WAL que avanzar, mismo resultado). null si ninguna sirve.
    /// </summary>
    public static RecoveryPlan? Find(IReadOnlyList<BackupDestination> dests, DateTimeOffset target)
    {
        var sound = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        bool Sound(string path, string sha) => sound.TryGetValue(path, out var ok) ? ok : sound[path] = ChainStore.HashIs(path, sha);

        var stores = dests.Select(d => new ChainStore(d)).ToList();
        foreach (var id in stores.SelectMany(s => s.Ids()).Distinct().OrderDescending(StringComparer.Ordinal))
            foreach (var s in stores.Where(s => s.Ids().Contains(id)))
            {
                if (s.Read(id) is not { } c || c.Bases[0].Fin > target || !Sound(s.BasePath(id, c.Bases[0]), c.Bases[0].Sha256)) continue;
                var cycles = s.Cycles(id).ToList();
                var until = cycles.FindIndex(x => x.Hasta >= target);
                if (until < 0) continue;
                var all = cycles.Take(until + 1).SelectMany(x => x.Wal).ToList();
                foreach (var b in c.Bases.Where(b => b.Fin <= target).Reverse())
                {
                    if (!Sound(s.BasePath(id, b), b.Sha256)) continue;
                    var wal = all.Where(w => string.CompareOrdinal(w.Nombre, b.Desde) >= 0).ToList();
                    if (wal.Count == 0 || wal[0].Nombre != b.Desde
                        || wal.Zip(wal.Skip(1)).Any(p => WalName.Next(p.First.Nombre) != p.Second.Nombre)
                        || !wal.All(w => Sound(s.WalPath(id, w.Nombre), w.Sha256))) continue;
                    return new RecoveryPlan(s, c, b == c.Bases[0] ? null : b, wal);
                }
            }
        return null;
    }
}

/// <summary>
/// La base tal como estaba a una hora, en un contenedor temporal sin red. Es una fuente de respaldo normal: PointWriter
/// saca de aquí un punto "reconstruido" y lo que sigue es la restauración de siempre. Al cerrarla se borra el contenedor.
/// </summary>
internal sealed class RebuiltSource : IBackupSource, IDisposable
{
    private const string Label = "tecnm.reconstruir";
    private const string Home = "/var/lib/postgresql/reconstruir";
    private static readonly DateTimeOffset DocTime = DateTimeOffset.UnixEpoch.AddDays(1);
    private readonly string _container, _user, _db;
    private readonly ChainStore _store;
    private readonly Dictionary<string, ManifestDoc> _docs;

    /// <summary>Documentos que la base nombra a esa hora y que ya faltaban en disco cuando se respaldó.</summary>
    public IReadOnlyList<string> Missing { get; private set; } = [];

    /// <exception cref="IOException">Docker no arrancó el contenedor o PostgreSQL no llegó a esa hora.</exception>
    public RebuiltSource(RecoveryPlan plan, DateTimeOffset target, string user, string db)
    {
        (_store, _user, _db) = (plan.Store, user, db);
        _docs = _store.Cycles(plan.Chain.Id).SelectMany(c => c.Documentos).DistinctBy(d => d.StorageKey).ToDictionary(d => d.StorageKey, StringComparer.Ordinal);
        var label = $"{Label}={_store.Dest.RepoId}";
        // Quien llama tiene el candado de proceso: uno con esta etiqueta es de un proceso que murió.
        var old = Shell.Capture("docker", ["ps", "-aq", "--filter", $"label={label}"]).Output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (old.Length > 0) Shell.Capture("docker", ["rm", "-f", "-v", .. old]);

        _container = "tecnm-reconstruir-" + Guid.NewGuid().ToString("N")[..8];
        var (code, output) = Shell.Capture("docker", ["run", "-d", "--rm", "--init", "--name", _container, "--network", "none", "--label", label,
            "--memory", "1g", "--cpus", "1", "--user", "postgres", "--entrypoint", "sleep", "postgres:18-alpine", "14400"]);
        if (code != 0) throw new IOException($"{TestRestorer.NotStarted}: {output.Trim()}");
        try
        {
            Unpack(plan.Store.BasePath(plan.Chain.Id, plan.Chain.Bases[0]), "completo");
            if (plan.Differential is { } dif)
            {
                Unpack(plan.Store.BasePath(plan.Chain.Id, dif), "diferencial");
                Sh($"cd {Home} && pg_combinebackup completo diferencial -o datos && rm -rf completo diferencial");
            }
            else Sh($"mv {Home}/completo {Home}/datos");
            SendWal(plan);
            // Sin hot_standby no importa con cuántas conexiones corre producción; sin red, "trust" no expone nada.
            Sh($"cd {Home} && chmod 700 datos && echo 'local all all trust' > datos/pg_hba.conf && touch datos/recovery.signal && cat >> datos/postgresql.auto.conf <<EOF\n"
                + $"restore_command = 'zstd -dqc {Home}/wal/%f.zst > %p'\nrecovery_target_time = '$1'\nrecovery_target_action = 'promote'\n"
                + "hot_standby = off\narchive_mode = off\nlisten_addresses = ''\nEOF\n"
                // pg_ctl da por listo un servidor que todavía avanza: se espera a que acepte conexiones, o a que se rinda.
                + "pg_ctl -D datos -l registro start > /dev/null\n"
                + "until pg_isready -q; do pg_ctl -D datos status > /dev/null || { grep -E 'FATAL|PANIC' registro | tail -1 >&2; exit 1; }; sleep 0.5; done",
                null, target.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture) + "+00");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private string[] Exec(string script, params string[] args) => ["exec", "-i", _container, "sh", "-c", script, "sh", .. args];
    private void Sh(string script, Stream? input = null, params string[] args) => DockerBackupSource.Text(Exec(script, args), input);
    private string Psql(string sql) => DockerBackupSource.Text(Exec("exec psql -X -A -t -q -v ON_ERROR_STOP=1 -F '\t' -U \"$1\" -d \"$2\" -c \"$3\"", _user, _db, sql)).Trim();

    private void Unpack(string file, string dir)
    {
        using var f = File.OpenRead(file);
        Sh($"set -o pipefail; mkdir -p {Home}/$1 && cd {Home}/$1 && chmod 700 . && zstd -dqc | tar xf - && pg_verifybackup -q -n .", f, dir);
    }

    private void SendWal(RecoveryPlan plan)
    {
        using var p = DockerBackupSource.Start(Exec($"mkdir -p {Home}/wal && tar xf - -C {Home}/wal"), stdin: true);
        var err = p.StandardError.ReadToEndAsync();
        try
        {
            using var stdin = p.StandardInput.BaseStream;
            using var w = new TarWriter(stdin, TarEntryFormat.Pax, leaveOpen: true);
            foreach (var s in plan.Wal)
            {
                using var f = File.OpenRead(plan.Store.WalPath(plan.Chain.Id, s.Nombre));
                w.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, s.Nombre + ".zst") { DataStream = f });
            }
        }
        catch (IOException) when (p.WaitForExit(5000) && p.ExitCode != 0) { } // la causa está en el error de tar
        p.WaitForExit();
        if (p.ExitCode != 0) throw new IOException($"no se pudo llevar el WAL al contenedor: {err.Result.Trim()}");
    }

    public ChangeMarker ReadChangeMarker()
    {
        var cols = Psql(DockerBackupSource.MarkerSql).Split('\t');
        return new ChangeMarker(long.Parse(cols[0], CultureInfo.InvariantCulture), long.Parse(cols[1], CultureInfo.InvariantCulture));
    }

    public void DumpDatabase(Stream output) => DockerBackupSource.Run(Exec("exec pg_dump -Fc -Z zstd:3 -U \"$1\" -d \"$2\"", _user, _db), output);

    public IReadOnlyList<DocRow> ListDocumentRows()
    {
        var rows = DockerBackupSource.ParseRows(Psql(DockerBackupSource.DocumentsSql));
        Missing = [.. rows.Where(r => !_docs.ContainsKey(r.StorageKey)).Select(r => r.StorageKey)];
        return [.. rows.Where(r => _docs.ContainsKey(r.StorageKey))];
    }

    public IReadOnlyList<DocFile> ListDocumentFiles() => [.. _docs.Values.Select(d => new DocFile(d.StorageKey, d.Bytes, DocTime))];

    public Stream OpenDocumentsTar(IReadOnlyList<string> storageKeys)
    {
        var tmp = new FileStream(Path.GetTempFileName(), FileMode.Open, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose);
        using (var w = new TarWriter(tmp, TarEntryFormat.Pax, leaveOpen: true))
            foreach (var key in storageKeys)
            {
                var doc = _docs[key];
                var blob = _store.Dest.BlobPath(doc.Sha256);
                if (!ChainStore.HashIs(blob, doc.Sha256)) throw new SourceReadException($"el documento {key} falta o está dañado en el almacén");
                using var f = File.OpenRead(blob);
                w.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, key) { ModificationTime = DocTime, DataStream = f });
            }
        tmp.Position = 0;
        return tmp;
    }

    public void Dispose() => Shell.Capture("docker", ["rm", "-f", "-v", _container]);
}
