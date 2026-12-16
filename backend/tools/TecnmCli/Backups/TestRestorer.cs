namespace TecnmCli.Backups;

internal sealed record TestRestoreResult(bool Ok, string Detail);

/// <summary>
/// Restauración de prueba (spec "Restauración de prueba"): contenedor temporal postgres:18-alpine sin red, pg_restore
/// del punto, max(audit_log_id) y count(*) de documents contra el manifiesto, y cada storage_key de la base en el
/// manifiesto con su blob sano. La base de producción no se toca; el contenedor se borra siempre.
/// </summary>
internal static class TestRestorer
{
    /// <summary>Etiqueta con el repoId: al arrancar se borran los contenedores de prueba que dejó un proceso matado, solo los de este repositorio.</summary>
    public const string Label = "tecnm.respaldos";
    /// <summary>El contenedor no arrancó (Docker apagado): la prueba no corrió.</summary>
    public const string NotStarted = "no se pudo arrancar el contenedor de prueba";
    private const string Db = "tecnm_prueba";
    // Cada docker exec lleva timeout dentro del contenedor: un cuelgue no bloquea la corrida hasta el límite de la tarea (4 h).
    private const string RestoreTimeoutSec = "3600", QueryTimeoutSec = "600", ReadyTimeoutSec = "10";

    public static TestRestoreResult Run(BackupDestination d, string pointId)
    {
        var m = d.ReadManifest(pointId);
        if (m is null || m.Punto != pointId) return new(false, "manifiesto inválido o inexistente");

        var container = "tecnm-prueba-" + pointId;
        RemoveLeftovers(d.RepoId);
        // Uno sin etiqueta con este nombre (versión anterior) se borra; uno con etiqueta de otro repositorio es de otro clon: se deja.
        if (Shell.Capture("docker", ["inspect", "-f", $"{{{{index .Config.Labels \"{Label}\"}}}}", container]) is (0, var owner) && owner.Trim().Length == 0)
            Shell.Capture("docker", ["rm", "-f", "-v", container]);

        // Sin red ni puertos: trust no expone nada y evita inventar una contraseña.
        var (code, output) = Shell.Capture("docker", ["run", "-d", "--rm", "--name", container,
            "--memory", "256m", "--cpus", "0.5", "--network", "none", "--label", $"{Label}={d.RepoId}", "-e", "POSTGRES_HOST_AUTH_METHOD=trust", "postgres:18-alpine"]);
        if (code != 0) return new(false, $"{NotStarted}: {output.Trim()}");

        try
        {
            // Por TCP local: el servidor temporal de initdb solo escucha por socket, así no se confunde con el definitivo.
            if (!WaitReady(container, TimeSpan.FromSeconds(90))) return new(false, "el contenedor de prueba no respondió");

            var (dbCode, dbOut) = Psql(container, "postgres", $"CREATE DATABASE {Db};");
            if (dbCode != 0) return new(false, $"no se pudo crear la base de prueba: {dbOut.Trim()}");

            int restoreCode;
            string restoreOut;
            using (var dump = File.OpenRead(Path.Combine(d.PointDir(pointId), "base.dump")))
                try
                {
                    (restoreCode, restoreOut) = Shell.Capture("docker", ["exec", "-i", container,
                    "timeout", RestoreTimeoutSec, "nice", "-n", "19", "ionice", "-c3",
                    "pg_restore", "-h", "127.0.0.1", "-U", "postgres", "-d", Db, "--no-owner", "--no-privileges"], dump);
                }
                // pg_restore que se rinde a media entrada cierra la tubería.
                catch (IOException e) { return new(false, $"pg_restore falló: {e.Message}"); }
            if (restoreCode != 0) return new(false, $"pg_restore falló: {Last(restoreOut)}");

            var (maxCode, maxOut) = Psql(container, Db, "SELECT coalesce(max(audit_log_id), 0) FROM inventario.audit_log;");
            if (maxCode != 0 || !long.TryParse(maxOut.Trim(), out var maxId)) return new(false, $"no se pudo consultar audit_log: {Last(maxOut)}");
            // El manifiesto anota el marcador leído justo antes de pg_dump: el dump puede traer más, nunca menos.
            if (maxId < m.Base.UltimoAuditLogId)
                return new(false, $"max(audit_log_id) {maxId} menor que el del manifiesto {m.Base.UltimoAuditLogId}");

            var (cntCode, cntOut) = Psql(container, Db, "SELECT count(*) FROM inventario.documents;");
            if (cntCode != 0 || !long.TryParse(cntOut.Trim(), out var cnt)) return new(false, $"no se pudo contar documents: {Last(cntOut)}");
            // Con escrituras entre el marcador y el dump (maxId mayor) el conteo puede diferir; sin ellas debe ser igual.
            if (maxId == m.Base.UltimoAuditLogId && cnt != m.Base.DocumentosVigentes)
                return new(false, $"count(documents) {cnt} distinto del manifiesto {m.Base.DocumentosVigentes}");

            var (keysCode, keysOut) = Psql(container, Db, "SELECT storage_key FROM inventario.documents;");
            if (keysCode != 0) return new(false, $"no se pudo listar storage_key: {Last(keysOut)}");
            var byKey = m.Documentos.ToDictionary(x => x.StorageKey, StringComparer.Ordinal);
            foreach (var key in keysOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!byKey.TryGetValue(key, out var doc)) return new(false, $"{key} está en la base pero no en el manifiesto");
                var blob = d.BlobPath(doc.Sha256);
                if (!File.Exists(blob)) return new(false, $"falta en el almacén el documento {key}");
                using var f = File.OpenRead(blob);
                if (AtomicFiles.Sha256Hex(f) != doc.Sha256) return new(false, $"documento {key} dañado en el almacén");
            }

            return new(true, $"restauró bien: audit_log hasta {maxId}, {cnt} documentos");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new(false, $"no se pudo leer el punto: {e.Message}");
        }
        finally
        {
            Shell.Capture("docker", ["rm", "-f", "-v", container]);
        }
    }

    private static void RemoveLeftovers(string repoId)
    {
        var (code, ids) = Shell.Capture("docker", ["ps", "-aq", "--filter", $"label={Label}={repoId}"]);
        var list = ids.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (code == 0 && list.Length > 0) Shell.Capture("docker", ["rm", "-f", "-v", .. list]);
    }

    private static (int Code, string Output) Psql(string container, string db, string sql) =>
        Shell.Capture("docker", ["exec", container, "timeout", QueryTimeoutSec, "psql", "-X", "-A", "-t", "-q", "-v", "ON_ERROR_STOP=1",
            "-h", "127.0.0.1", "-U", "postgres", "-d", db, "-c", sql]);

    private static string Last(string output) =>
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "";

    private static bool WaitReady(string container, TimeSpan timeout)
    {
        var end = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < end)
        {
            if (Shell.Capture("docker", ["exec", container, "timeout", ReadyTimeoutSec, "pg_isready", "-h", "127.0.0.1", "-U", "postgres"]).Code == 0) return true;
            Thread.Sleep(1000);
        }
        return false;
    }
}
