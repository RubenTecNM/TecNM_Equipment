using System.Globalization;
using TecnmCli.Backups;

namespace TecnmCli;

/// <summary>Último documento subido y cuánta gente guardó algo hace poco: se enseña antes de cortar el servicio.</summary>
internal sealed record UploadActivity(int PeopleNow, string? LastFile, DateTimeOffset? LastAt);

/// <summary>Documentos que una actualización no debe perder: lo que había antes contra lo que hay después.</summary>
internal static class DocumentCheck
{
    /// <summary>Perdidas: filas que ya no están. SinArchivo: filas de ahora cuyo archivo falta o pesa distinto.</summary>
    public static (IReadOnlyList<string> Lost, IReadOnlyList<string> NoFile) Compare(
        IReadOnlyList<DocRow> before, IReadOnlyList<DocRow> after, IReadOnlyList<DocFile> files)
    {
        var rows = after.Select(r => r.StorageKey).ToHashSet(StringComparer.Ordinal);
        var sizes = files.DistinctBy(f => f.StorageKey).ToDictionary(f => f.StorageKey, f => f.Bytes, StringComparer.Ordinal);
        return ([.. before.Where(r => !rows.Contains(r.StorageKey)).Select(r => r.StorageKey)],
            [.. after.Where(r => !sizes.TryGetValue(r.StorageKey, out var bytes) || bytes != r.SizeBytes).Select(r => r.StorageKey)]);
    }

    public static string Describe(UploadActivity a, DateTimeOffset now)
    {
        var last = a.LastAt is { } at ? $"Último archivo subido: {a.LastFile}, {Ago(now - at)}." : "Todavía no hay archivos subidos.";
        return last + (a.PeopleNow == 0 ? " Nadie ha guardado nada en los últimos 5 minutos."
            : $" {a.PeopleNow} {(a.PeopleNow == 1 ? "persona guardó" : "personas guardaron")} algo en los últimos 5 minutos: puede haber gente trabajando.");
    }

    private static string Ago(TimeSpan t) => t.TotalSeconds < 60 ? $"hace {Math.Max(0, (int)t.TotalSeconds)} s"
        : t.TotalMinutes < 60 ? $"hace {(int)t.TotalMinutes} min" : t.TotalHours < 24 ? $"hace {(int)t.TotalHours} h" : $"hace {(int)t.TotalDays} días";
}

internal sealed partial class Deployment
{
    // file_name va al final y sin caracteres de control: es texto del usuario.
    private const string ActivitySql =
        "SELECT (SELECT count(DISTINCT performed_by) FROM inventario.audit_log a JOIN inventario.app_users u ON u.user_id = a.performed_by"
        + " WHERE a.performed_at > now() - interval '5 minutes' AND u.username <> 'system'),"
        + " to_char(d.created_at AT TIME ZONE 'UTC', 'YYYY-MM-DD\"T\"HH24:MI:SS\"Z\"'), regexp_replace(d.file_name, '[[:cntrl:]]', ' ', 'g')"
        + " FROM (SELECT 1) x LEFT JOIN LATERAL (SELECT created_at, file_name FROM inventario.documents WHERE NOT is_deleted ORDER BY document_id DESC LIMIT 1) d ON true";

    /// <summary>Aviso para quien va a cortar el servicio; null si la base no responde (la operación dará su propio error).</summary>
    internal string? ActivityNote()
    {
        try
        {
            var cols = new DockerBackupSource(this, ReadBackupPlan().Recursos, apiRunning: true).Query(ActivitySql).Trim('\r', '\n').Split('\t', 3);
            DateTimeOffset? at = cols[1].Length == 0 ? null : DateTimeOffset.Parse(cols[1], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            return DocumentCheck.Describe(new UploadActivity(int.Parse(cols[0], CultureInfo.InvariantCulture), cols[2], at), DateTimeOffset.Now);
        }
        catch (Exception e) when (e is IOException or CliException or FormatException or IndexOutOfRangeException or KeyNotFoundException) { return null; }
    }

    private IReadOnlyList<DocRow> DocumentRows() => new DockerBackupSource(this, ReadBackupPlan().Recursos, apiRunning: true).ListDocumentRows();

    /// <summary>Después de actualizar: todo documento que había sigue, y cada uno tiene su archivo completo.</summary>
    private bool CheckDocuments(IReadOnlyList<DocRow> before)
    {
        try
        {
            var src = new DockerBackupSource(this, ReadBackupPlan().Recursos, ApiRunning());
            // Filas primero: el archivo se escribe antes que su fila, así que el de toda fila leída ya está en disco.
            var after = src.ListDocumentRows();
            var (lost, noFile) = DocumentCheck.Compare(before, after, src.ListDocumentFiles());
            static string Some(IReadOnlyList<string> keys) => string.Join(", ", keys.Take(5)) + (keys.Count > 5 ? ", …" : "");
            if (lost.Count > 0) Ui.Error($"{lost.Count} documentos que había antes ya no están en la base: {Some(lost)}");
            if (noFile.Count > 0) Ui.Error($"{noFile.Count} documentos no tienen su archivo completo: {Some(noFile)}");
            if (lost.Count + noFile.Count > 0) return false;
            var added = after.Count - before.Count;
            Ui.Ok($"{after.Count} documentos, todos con su archivo" + (added > 0 ? $" ({added} {(added == 1 ? "subido" : "subidos")} durante la actualización)." : "."));
            if (ActivityNote() is { } note) Ui.Info(note);
            return true;
        }
        catch (IOException e)
        {
            Ui.Error($"No se pudieron revisar los documentos: {e.Message}");
            return false;
        }
    }
}
