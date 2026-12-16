using System.Formats.Tar;
using System.Text.RegularExpressions;

namespace TecnmCli.Backups;

/// <summary>Punto elegido para restaurar; mientras no se libere, su destino queda con el candado tomado.</summary>
internal sealed record RestoreSource(BackupDestination Dest, Manifest Manifest) : IDisposable
{
    internal DestinationLock? Lock { get; init; }
    public void Dispose() => Lock?.Dispose();
}

/// <summary>Los pasos que tocan el despliegue; Deployment los hace con docker compose.</summary>
internal interface IRestoreTarget
{
    bool StageDocuments(Stream tar);
    void StopApi();
    bool RestoreDatabase(Stream dump);
    /// <summary>Código de salida de DocumentsSwapScript: 0 bien, 2 no pudo regresar lo vivo, otro falló y regresó.</summary>
    int SwapDocuments();
    void DiscardStaged();
    bool ApplySchema();
    void StartApi();
}

/// <summary>
/// Restauración de un punto (spec "Restauración", Garantías 4 y 5): un solo destino de principio a fin, verificado antes
/// de tocar nada; documentos preparados aparte y cambiados solo si la base quedó bien.
/// </summary>
internal static partial class PointRestorer
{
    [GeneratedRegex(@"^\d{8}-\d{6}$")]
    private static partial Regex PointIdFormat();

    // /data/documents es la raíz del volumen (un punto de montaje): no se puede renombrar, así que la preparación vive
    // dentro de él en .restaurando y el cambio mueve las entradas una por una. $1 = raíz de los documentos.
    private const string Reserved = ".restaurando|.anterior";

    /// <summary>tar por stdin → $1/.restaurando (se borra antes). Falla sin tocar nada si quedó un cambio a medias.</summary>
    internal const string DocumentsStageScript =
        "cd \"$1\" || exit 1\n"
        + "if [ -e .anterior ]; then echo \"$1/.anterior existe: una restauración anterior quedó a medias; revísala antes de repetir\" >&2; exit 1; fi\n"
        + "rm -rf .restaurando && mkdir .restaurando && tar xf - -C .restaurando\n";

    /// <summary>Lo vivo pasa a .anterior y lo preparado a la raíz; si algo falla, lo vivo regresa. Al final se borra .anterior.</summary>
    internal const string DocumentsSwapScript =
        "cd \"$1\" || exit 1\n"
        + "[ -d .restaurando ] || exit 1\n"
        + "[ ! -e .anterior ] || exit 1\n"
        + "move_all() {\n"
        + "  for f in \"$1\"/* \"$1\"/.[!.]* \"$1\"/..?*; do\n"
        + "    [ -e \"$f\" ] || [ -L \"$f\" ] || continue\n"
        + "    case \"${f##*/}\" in " + Reserved + ") continue ;; esac\n"
        + "    mv -- \"$f\" \"$2\"/ || return 1\n"
        + "  done\n"
        + "}\n"
        + "clear_live() {\n"
        + "  for f in ./* ./.[!.]* ./..?*; do\n"
        + "    [ -e \"$f\" ] || [ -L \"$f\" ] || continue\n"
        + "    case \"${f##*/}\" in " + Reserved + ") continue ;; esac\n"
        + "    rm -rf -- \"$f\"\n"
        + "  done\n"
        + "}\n"
        + "mkdir .anterior || exit 1\n"
        + "move_all . .anterior || { move_all .anterior . && rmdir .anterior && exit 1; echo \"los documentos vivos quedaron en $1/.anterior\" >&2; exit 2; }\n"
        + "move_all .restaurando . || { clear_live; move_all .anterior . && rmdir .anterior && exit 1; echo \"los documentos vivos quedaron en $1/.anterior\" >&2; exit 2; }\n"
        + "rm -rf .anterior .restaurando\n"
        + "exit 0\n";

    public const int LeftoverPrevious = 2, LeftoverStaged = 3;

    /// <summary>Restos de una restauración anterior: sale con LeftoverPrevious si hay .anterior, LeftoverStaged si solo .restaurando.</summary>
    internal const string DocumentsLeftoverScript =
        "cd \"$1\" || exit 9\n[ -e .anterior ] && exit 2\n[ -e .restaurando ] && exit 3\nexit 0\n";

    /// <summary>Borra solo la preparación; .anterior nunca (puede ser lo único que queda de lo vivo).</summary>
    internal const string DocumentsDiscardScript = "cd \"$1\" && rm -rf .restaurando\n";

    /// <summary>
    /// Principal y luego segundo: el primero donde el punto tiene manifiesto válido y todo lo que nombra pasa la
    /// verificación. Devuelve el destino con su candado tomado; null si no hay copia sana en ninguno.
    /// </summary>
    /// <exception cref="BackupBusyException">Un destino siguió ocupado tras la espera.</exception>
    public static RestoreSource? Find(BackupPlan p, string repoId, string pointId, TimeSpan? lockWait = null)
    {
        if (!PointIdFormat().IsMatch(pointId)) return null;
        foreach (var (name, path) in new[] { ("principal", p.Destinos.Principal), ("segundo", p.Destinos.Segundo) })
        {
            if (path is null || BackupDestination.TryOpen(path, repoId) is not { } d) continue;
            var l = d.Lock(lockWait ?? TimeSpan.FromMinutes(10));
            var m = d.ReadManifest(pointId);
            if (m is not null && m.Punto == pointId && Verifier.VerifyPoint(d, m))
            {
                if (name == "segundo") Ui.Info($"Se usa la copia del segundo destino: {d.Root}");
                return new RestoreSource(d, m) { Lock = l };
            }
            l.Dispose();
            if (m is not null) Ui.Warn($"El punto {pointId} no pasó la verificación en el destino {name} ({d.Root}).");
        }
        return null;
    }

    /// <summary>tar con cada documento del manifiesto nombrado por su storageKey, leído del almacén del destino.</summary>
    public static void WriteDocumentsTar(BackupDestination d, Manifest m, Stream output)
    {
        foreach (var doc in m.Documentos)
            if (!PointWriter.SafeKey(doc.StorageKey) || doc.StorageKey.Split('/')[0] is ".restaurando" or ".anterior")
                throw new InvalidDataException($"Nombre de documento no válido en el manifiesto: {doc.StorageKey}");
        using var w = new TarWriter(output, TarEntryFormat.Pax, leaveOpen: true);
        foreach (var doc in m.Documentos)
        {
            using var f = File.OpenRead(d.BlobPath(doc.Sha256));
            w.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, doc.StorageKey) { DataStream = f });
        }
    }

    /// <summary>Run con su línea en el historial del destino (restore hecho|error), también si algo lanza; el historial es de mejor esfuerzo.</summary>
    public static string? RunAndRecord(RestoreSource s, IRestoreTarget t)
    {
        string? error;
        try { error = Run(s, t); }
        catch (Exception e)
        {
            Record(s, $"{e.GetType().Name}: {e.Message}");
            throw;
        }
        Record(s, error);
        return error;
    }

    private static void Record(RestoreSource s, string? error)
    {
        try
        {
            new BackupHistory(Path.Combine(s.Dest.Root, "historial.jsonl"))
                .Append(new HistoryEntry(DateTimeOffset.Now, "restore", error is null ? "hecho" : "error", s.Manifest.Punto, error, null, null));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Preparar → detener api → base → (solo si salió bien) cambiar documentos → esquema → iniciar api. null = todo bien.</summary>
    public static string? Run(RestoreSource s, IRestoreTarget t)
    {
        bool staged;
        using (var tar = new FileStream(Path.GetTempFileName(), FileMode.Open, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose))
        {
            WriteDocumentsTar(s.Dest, s.Manifest, tar);
            tar.Position = 0;
            staged = t.StageDocuments(tar);
        }
        if (!staged)
        {
            t.DiscardStaged();
            return "No se pudieron preparar los documentos: no se cambió nada.";
        }

        t.StopApi();
        try
        {
            bool db;
            using (var dump = File.OpenRead(Path.Combine(s.Dest.PointDir(s.Manifest.Punto), Path.GetFileName(s.Manifest.Base.Archivo))))
                db = t.RestoreDatabase(dump);
            if (!db)
            {
                t.DiscardStaged();
                return "La restauración de la base falló; la transacción se revirtió y la base y los documentos siguen como estaban.";
            }

            string? error = null;
            switch (t.SwapDocuments())
            {
                case 0: break;
                case 2: // nada más se toca: lo vivo está en .anterior y hay que revisarlo a mano
                    error = "La base se restauró, pero el cambio de documentos falló y no se pudo regresar: los documentos vivos "
                        + "quedaron en /data/documents/.anterior; revísalo a mano antes de usar el sistema.";
                    break;
                default:
                    t.DiscardStaged();
                    error = "La base se restauró, pero los documentos no se pudieron cambiar: siguen los anteriores. Repite la restauración.";
                    break;
            }
            // El punto puede ser de una versión anterior: se lleva al esquema que espera esta API antes de encenderla.
            if (!t.ApplySchema())
                error = (error + " Faltó actualizar el esquema: corrige el error de arriba y ejecuta tecnm update.").Trim();
            return error;
        }
        finally { t.StartApi(); }
    }
}
