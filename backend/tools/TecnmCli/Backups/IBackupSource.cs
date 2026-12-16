namespace TecnmCli.Backups;

/// <summary>Máximo audit_log_id y conteo de documents: si no cambian, no hay nada nuevo que respaldar.</summary>
internal sealed record ChangeMarker(long LastAuditLogId, long DocumentCount);

/// <summary>Fila de documents (incluidas las borradas lógicamente).</summary>
internal sealed record DocRow(string StorageKey, long SizeBytes);

/// <summary>Archivo en el almacén de documentos de la API; StorageKey relativo a la raíz, con '/'.</summary>
internal sealed record DocFile(string StorageKey, long Bytes, DateTimeOffset Modified);

/// <summary>La lectura de documentos de la fuente falló (tar salió con error); el punto puede reintentarla.</summary>
internal sealed class SourceReadException(string message) : IOException(message);

/// <summary>De dónde sale un punto: la base y los archivos de documentos.</summary>
internal interface IBackupSource
{
    ChangeMarker ReadChangeMarker();
    void DumpDatabase(Stream output);
    IReadOnlyList<DocRow> ListDocumentRows();
    IReadOnlyList<DocFile> ListDocumentFiles();
    /// <summary>tar sin compresión con esos archivos, nombrados por su storageKey.</summary>
    Stream OpenDocumentsTar(IReadOnlyList<string> storageKeys);
}
