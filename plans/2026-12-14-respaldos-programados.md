# Respaldos programados — Plan de implementación

> **Para agentes:** sub-skill requerida: superpowers:subagent-driven-development (recomendada) o
> superpowers:executing-plans. Los pasos usan casillas (`- [ ]`).

**Objetivo:** reemplazar el respaldo fijo de las 02:00 por puntos de recuperación verificables (base completa +
almacén de documentos por SHA-256), con segundo destino sincronizado, retención con protección, restauración de prueba
y un panel donde el ADMIN elige horarios, retención, destinos y recursos.

**Arquitectura:** código nuevo en `backend/tools/TecnmCli/Backups/` (namespace `TecnmCli.Backups`), separado en
piezas puras y probables con carpetas temporales (destino, manifiesto, retención, sincronización, plan) y un solo
adaptador a Docker (`DockerBackupSource`). Una tarea programada cada hora llama `tecnm backup run --scheduled` y el plan
decide qué toca.

**Stack:** .NET 10 (CLI `TecnmCli`), `System.Formats.Tar`, `System.Security.Cryptography.SHA256`, `System.Text.Json`,
xUnit (`backend/tests/TecnmInventario.Api.Tests`, `InternalsVisibleTo` ya existe). Sin paquetes nuevos.

**Spec:** `specs/respaldos-programados.design.md` (leerlo completo antes de cada tarea; la sección "Garantías" manda).

## Restricciones globales

- AGENTS.md regla 2: **ningún `git commit` ni `push` sin autorización explícita del usuario.** Los pasos "Commit" de
  este plan significan: detenerse, mostrar el diff y pedir permiso. Mensajes sin `Co-Authored-By` (CONTRIBUTING).
- AGENTS.md regla 10: ninguna librería nueva.
- AGENTS.md regla 17: build y test siempre con `backend/TecnmInventario.slnx`.
- Textos al usuario en español, sin emojis; códigos de salida y `--json` como el resto del CLI (`ExitCodes`,
  `CliException`, `CommandResult`).
- Valores por omisión (exactos, del spec): nocturno `02:00` todos los días; retención `horasTodo 48`, `diarios 7`,
  `semanales 4`, `mensuales 6`; verificación completa `D 04:00`; prueba de restauración `D 04:30`; CPU umbral `70` %,
  posponer en tandas de `10` min hasta `60` min; aviso de copia atrasada `2` días; gracia de limpieza `24 h`;
  cuarentena `30` días; candado: esperar `10` min; margen de espacio `10 %`; prueba de restauración vieja a los `14`
  días; aviso "sin punto" a las `26 h` con cambios; contenedor de prueba `postgres:18-alpine --memory 256m --cpus 0.5`.
- Rutas y nombres del destino exactos del spec: `.tecnm-respaldos`, `.candado`, `.tmp/`, `puntos/<id>/manifiesto.json`,
  `puntos/<id>/base.dump`, `puntos/<id>/LEEME.txt`, `puntos/<id>/FIJADO`, `almacen/<2 hex>/<sha256>`, `indice.json`,
  `historial.jsonl`, `cuarentena/`. Id de punto: `yyyyMMdd-HHmmss` (igual que `BackupFiles.Stamp`).
- Configuración: `database/respaldos.json` (agregar a `.gitignore` junto a `.env.prod`).
- `pg_dump -Fc -Z zstd:3` y todo comando dentro de contenedores con `nice -n 19 ionice -c3`.

## Foco de revisión

1. **Destino que es la carpeta equivocada** (raíz de un disco, USB no montada, carpeta de red de otro sistema): nada se
   escribe ni se borra sin marcador con el mismo `repoId` → tests en Tarea 2.
2. **Dos procesos a la vez** (tarea horaria + `tecnm backup` manual): el segundo espera o se omite, nunca intercala
   escrituras → test con proceso hijo en Tarea 2 y orquestación en Tarea 9.
3. **Corte en cada etapa** de punto, sincronización, limpieza y restauración: nunca queda un punto visible incompleto
   → inyección de fallos por etapa en Tareas 4, 5, 6 y 8; corte real en Tarea 11.
4. **Bytes dañados o truncados** en cualquier destino: no se copian al otro, van a cuarentena y se reponen solo desde
   una copia sana → Tareas 6 y 7.
5. **Reloj y calendario:** cambio de horario de verano, equipo apagado a la hora programada, días sin elegir →
   Tarea 3 (`Due` con horas perdidas y `StartWhenAvailable`).

---

### Task 1: Manifiesto, hashes y escritura atómica verificada

**Archivos:**
- Crear: `backend/tools/TecnmCli/Backups/Manifest.cs`, `backend/tools/TecnmCli/Backups/AtomicFiles.cs`
- Test: `backend/tests/TecnmInventario.Api.Tests/CliBackups/ManifestTests.cs`, `.../CliBackups/AtomicFilesTests.cs`

**Interfaces (produce):**
- `record ManifestDoc(string StorageKey, string Sha256, long Bytes)`
- `record ManifestDb(string Archivo, long Bytes, string Sha256, long UltimoAuditLogId, long DocumentosVigentes)`
- `record Manifest(int Formato, string Punto, string Tipo, DateTimeOffset Creado, string VersionCli, string VersionEsquema, ManifestDb Base, IReadOnlyList<ManifestDoc> Documentos, string Sha256Manifiesto)`
  - `static Manifest Seal(Manifest m)` → misma instancia con `Sha256Manifiesto` = SHA-256 del JSON canónico (camelCase,
    sin `sha256Manifiesto`, documentos ordenados por `StorageKey` ordinal).
  - `bool IsSealed()`; `string ToJson()`; `static Manifest? TryParse(string json)` (null si no parsea o `Formato != 1`).
  - Tipos válidos: `programado`, `manual`, `previo-a-restaurar`, `previo-a-actualizar`.
- `static class AtomicFiles`
  - `static string Sha256Hex(Stream s)` (minúsculas).
  - `record Staged(string TmpPath, string Sha256, long Bytes)`
  - `static Staged Stage(string tmpDir, Stream content)` → escribe a `tmpDir/<guid>`, hash al vuelo, `Flush(true)`.
  - `static void Publish(Staged f, string finalPath)` → relee y compara hash (`InvalidDataException` si no coincide);
    si `finalPath` ya existe con ese hash, borra el temporal; crea carpetas; `File.Move` sin sobrescribir; en Linux,
    fsync de la carpeta.
  - `static void WriteTextAtomic(string path, string text)` (temporal + `Flush(true)` + `File.Move(overwrite: true)`)
    para `respaldos.json` e `indice.json`.
  - `internal static Action<string>? Fault` — gancho de pruebas; se invoca con el nombre de la etapa
    (`"stage"`, `"publish:before-move"`) y puede lanzar.

- [ ] **Paso 1: tests que fallan**
  - `Seal_es_estable_y_detecta_cambios`: sellar dos veces da el mismo hash; cambiar un byte de `Bytes` de un documento
    hace que `IsSealed()` sea `false`; el orden de entrada de `Documentos` no cambia el hash.
  - `TryParse_rechaza_basura_y_formato_desconocido`: JSON truncado → `null`; `formato: 2` → `null`.
  - `Publish_no_deja_archivo_final_si_el_temporal_se_daño`: `Stage`, voltear un byte del temporal, `Publish` lanza
    `InvalidDataException` y `finalPath` no existe.
  - `Publish_cortado_antes_de_mover_no_deja_final`: `Fault` lanza en `"publish:before-move"` → no existe `finalPath`,
    el temporal sigue en `tmpDir`.
  - `Publish_idempotente`: publicar dos veces el mismo contenido al mismo destino no falla y deja un solo archivo.
- [ ] **Paso 2:** `dotnet test backend/TecnmInventario.slnx --filter "FullyQualifiedName~CliBackups"` → FALLA (no compila).
- [ ] **Paso 3:** implementar `Manifest.cs` y `AtomicFiles.cs` con las firmas de arriba.
- [ ] **Paso 4:** mismo comando → PASA.
- [ ] **Paso 5: Commit** (con autorización): `feat(cli): manifiesto y escritura atómica verificada de respaldos`

### Task 2: Destino de respaldo (marcador, candado, rutas, historial)

**Archivos:**
- Crear: `backend/tools/TecnmCli/Backups/BackupDestination.cs`, `backend/tools/TecnmCli/Backups/BackupHistory.cs`
- Modificar: `.gitignore` (agregar `database/respaldos.json`)
- Test: `.../CliBackups/BackupDestinationTests.cs`

**Interfaces:**
- Consume: `AtomicFiles`, `Manifest` (Tarea 1).
- Produce:
  - `sealed class BackupDestination`
    - `static BackupDestination Init(string path, string repoId)` → crea la carpeta y `.tecnm-respaldos`
      (`{"repoId":"…","formato":1}`); si la carpeta tiene archivos y no tiene marcador, lanza
      `CliException(ExitCodes.Usage, "BACKUP_DEST_NOT_EMPTY", …)` (el panel ofrece la subcarpeta `tecnm-respaldos/`).
    - `static BackupDestination? TryOpen(string path, string repoId)` → `null` si no existe, no hay marcador o el
      `repoId` es otro (nunca crea nada).
    - `string Root`, `string RepoId`, `string TmpDir`, `string BlobPath(string sha256)`, `string PointDir(string id)`.
    - `DestinationLock Lock(TimeSpan wait)` → abre `.candado` con `FileShare.None`, reintenta cada 2 s hasta `wait`;
      si no lo consigue lanza `BackupBusyException`. `DestinationLock : IDisposable`.
    - `bool HasBlob(string sha256)` (existe; el tamaño se compara contra el manifiesto donde haga falta).
    - `IReadOnlyList<string> PointIds()` (solo carpetas con `manifiesto.json`, ordenadas).
    - `Manifest? ReadManifest(string id)` (null si falta, no parsea o `!IsSealed()`).
    - `void PublishManifest(Manifest m)` → `Stage` + `Publish` a `puntos/<id>/manifiesto.json` y además escribe
      `LEEME.txt` (texto fijo con `pg_restore` y el script PowerShell/sh para copiar `almacen/xx/<sha>` →
      `storageKey` según el manifiesto).
    - `bool IsPinned(string id)`, `void Pin(string id, bool pinned)` (archivo `FIJADO`).
    - `long FreeBytes()` (`DriveInfo`; en UNC, `GetDiskFreeSpaceEx` vía P/Invoke en Windows).
  - `sealed class BackupHistory(string path)`: `void Append(HistoryEntry e)` (una línea JSON + `Flush(true)`);
    `IReadOnlyList<HistoryEntry> Read()` ignora líneas que no parsean.
  - `record HistoryEntry(DateTimeOffset At, string Job, string Outcome, string? PointId, string? Detail, double? CpuSeconds, long? Bytes)`;
    `Job` ∈ `punto|sync|verify|test-restore|gc`; `Outcome` ∈ `hecho|sin-cambios|pospuesto|omitido|pendiente|error|dañado`.

- [ ] **Paso 1: tests que fallan**
  - `TryOpen_sin_marcador_devuelve_null_y_no_crea_nada`: carpeta con un archivo ajeno → `null`; el contenido de la
    carpeta no cambió.
  - `TryOpen_con_otro_repoId_devuelve_null`.
  - `Init_en_carpeta_con_archivos_lanza_BACKUP_DEST_NOT_EMPTY`.
  - `Lock_exclusivo_y_se_suelta_al_morir_el_proceso` (solo Windows y Linux con `pwsh`/`sh`): un proceso hijo abre
    `.candado` en exclusiva; `Lock(TimeSpan.FromSeconds(1))` lanza `BackupBusyException`; se mata el hijo (`Kill`);
    `Lock` ahora funciona.
  - `PointIds_ignora_puntos_sin_manifiesto_o_con_manifiesto_dañado`.
  - `Historial_ignora_ultima_linea_incompleta`: escribir dos entradas y medio JSON → `Read()` devuelve 2.
- [ ] **Paso 2:** correr el filtro `CliBackups` → FALLA.
- [ ] **Paso 3:** implementar.
- [ ] **Paso 4:** → PASA.
- [ ] **Paso 5: Commit** (con autorización): `feat(cli): destino de respaldos con marcador y candado`

### Task 3: Plan configurable y "qué toca ahora"

**Archivos:**
- Crear: `backend/tools/TecnmCli/Backups/BackupPlan.cs`
- Test: `.../CliBackups/BackupPlanTests.cs`

**Interfaces (produce):**
- `record BackupPlan(bool Activo, Schedule Nocturno, IReadOnlyList<TimeOnly> PuntosExtra, RetentionPolicy Retencion, Destinations Destinos, WeeklySlot VerificacionCompleta, WeeklySlot PruebaRestauracion, ResourcePolicy Recursos)` con los
  valores por omisión de "Restricciones globales" en `static BackupPlan Default`.
  - `record Schedule(TimeOnly Hora, IReadOnlySet<DayOfWeek> Dias)`, `record WeeklySlot(DayOfWeek Dia, TimeOnly Hora)`,
    `record RetentionPolicy(int HorasTodo, int Diarios, int Semanales, int Mensuales)`,
    `record Destinations(string Principal, string? Segundo, int AvisarCopiaAtrasadaDias)`,
    `record ResourcePolicy(string Prioridad, int CpuUmbralPct, int PosponerMaxMin)`; `Prioridad` ∈ `baja|normal|sin-limite`.
  - JSON con los nombres del spec (`activo`, `nocturno.hora` `"02:00"`, `dias` `["L","M","X","J","V","S","D"]`, …).
  - `static BackupPlan Load(string path)` (sin archivo → `Default`; inválido → `CliException(ExitCodes.Usage, "BACKUP_PLAN_INVALID", …)` con el campo);
    `void Save(string path)` vía `AtomicFiles.WriteTextAtomic`.
  - `IReadOnlyList<string> Validate()` (mensajes en español: hora fuera de rango, retención < 1, umbral fuera de 10–100,
    sin días, segundo destino igual al principal).
- `enum BackupJob { Point, Sync, Verify, TestRestore, Collect }`
- `record BackupState(DateTimeOffset? LastPointAttempt, DateTimeOffset? LastVerify, DateTimeOffset? LastTestRestore, bool SyncPending)`
  (se arma del historial).
- `static IReadOnlyList<BackupJob> Due(BackupPlan p, BackupState s, DateTimeOffset now)`:
  un horario (nocturno en un día elegido, o punto extra) cuenta como debido si su último instante programado ≤ `now`
  es posterior al último intento; así una hora perdida (equipo apagado) corre al despertar, una sola vez. `Sync` si
  hay segundo destino y `SyncPending`. `Collect` siempre después de un `Point` hecho. Plan inactivo → vacío.

- [ ] **Paso 1: tests que fallan**
  - `Default_coincide_con_el_spec` (cada valor de "Restricciones globales").
  - `Json_ida_y_vuelta` y `Load_sin_archivo_da_Default`, `Load_invalido_nombra_el_campo`.
  - `Due_corre_el_nocturno_una_vez`: plan default, último intento ayer 02:00, `now` = hoy 02:05 → `[Point, Collect]`;
    con último intento hoy 02:01 → vacío.
  - `Due_recupera_hora_perdida`: último intento hace 3 días, `now` = hoy 09:00 → `Point` una sola vez.
  - `Due_respeta_dias`: días = L–V, `now` sábado 02:05 → sin `Point`.
  - `Due_cambio_de_horario`: `now` el día del cambio de horario (zona `America/Mexico_City` o una zona con DST en el
    test) → un solo `Point`.
  - `Due_verificacion_y_prueba_semanales`: domingo 04:05 sin verificación esa semana → contiene `Verify`; 04:35 →
    `TestRestore`.
  - `Validate_rechaza_segundo_igual_a_principal`.
- [ ] **Paso 2:** → FALLA. **Paso 3:** implementar. **Paso 4:** → PASA.
- [ ] **Paso 5: Commit** (con autorización): `feat(cli): plan de respaldos editable y cálculo de lo que toca`

### Task 4: Tomar un punto (fuente, índice, consistencia, publicación)

**Archivos:**
- Crear: `backend/tools/TecnmCli/Backups/IBackupSource.cs`, `.../Backups/DocumentIndex.cs`,
  `.../Backups/PointWriter.cs`, `.../Backups/DockerBackupSource.cs`
- Test: `.../CliBackups/PointWriterTests.cs` (con `FakeBackupSource` en el mismo archivo)

**Interfaces:**
- Consume: Tareas 1–2.
- Produce:
  - `interface IBackupSource`
    - `ChangeMarker ReadChangeMarker()` → `record ChangeMarker(long LastAuditLogId, long DocumentCount)`
      (`SELECT coalesce(max(audit_log_id),0)` y `count(*)` de `documents`).
    - `void DumpDatabase(Stream output)`
    - `IReadOnlyList<DocRow> ListDocumentRows()` → `record DocRow(string StorageKey, long SizeBytes)` (todas las filas
      de `documents`, incluidas las borradas lógicamente).
    - `IReadOnlyList<DocFile> ListDocumentFiles()` → `record DocFile(string StorageKey, long Bytes, DateTimeOffset Modified)`.
    - `Stream OpenDocumentsTar(IReadOnlyList<string> storageKeys)` → `tar` sin compresión.
  - `sealed class DocumentIndex(string path)`: `bool TryGet(DocFile f, out string sha256)`; `void Set(DocFile f, string sha256)`;
    `void Save()` (atómico). Archivo ausente o dañado → índice vacío.
  - `sealed class PointWriter(BackupDestination dest, IBackupSource src, DocumentIndex index, BackupHistory history, Func<DateTimeOffset> clock)`
    - `PointResult TakePoint(string tipo, bool force = false)` → `record PointResult(PointOutcome Outcome, string? PointId, string? Detail)`,
      `enum PointOutcome { Done, NoChanges, Failed }`.
    - Orden obligatorio (spec "Cómo se toma un punto" y "Garantías" 2 y 3): candado → marcador de cambios (igual al del
      último manifiesto y `!force` → `NoChanges`) → dump a `.tmp` → filas de `documents` → archivos → índice / `tar`
      de los que faltan → hash al leer, comparar tamaño y fecha del encabezado con el listado y con `SizeBytes`
      (reintento una vez; si sigue distinto → `Failed` con el `storageKey`) → `Publish` de blobs nuevos y del dump →
      `PublishManifest` → `index.Save()` → historial.
    - Una fila sin archivo en disco → `Failed` ("falta el archivo de <storageKey>"); no se publica.
    - `AtomicFiles.Fault` se invoca también con `"point:after-dump"`, `"point:after-blobs"`, `"point:before-manifest"`.
  - `sealed class DockerBackupSource(Deployment d, ResourcePolicy r)`: implementa con `docker compose exec -T` usando
    el prefijo `nice -n 19 ionice -c3` cuando `Prioridad == "baja"` (`nice -n 10` en `normal`, nada en `sin-limite`);
    `pg_dump -Fc -Z zstd:3`; listado con `find <ruta de documentos> -type f -printf '%P\t%s\t%T@\n'` y
    `tar cf - -C <ruta> -T -`. La ruta y la relación `storage_key` ↔ archivo se leen de
    `backend/Common/Storage/LocalDiskFileStorageService.cs` y del compose (regla 9: no adivinar). Exponer en
    `Deployment` lo que haga falta (`Compose`, `Env`) como `internal`.

- [ ] **Paso 1: tests que fallan** (fuente falsa en memoria, destino en carpeta temporal)
  - `Punto_completo_publica_manifiesto_dump_y_blobs`: 3 documentos → manifiesto sellado con 3 `Documentos`, cada blob en
    `almacen/xx/<sha>` con el hash correcto, `base.dump` con su hash.
  - `Sin_cambios_no_escribe_nada`: segundo `TakePoint` con el mismo `ChangeMarker` → `NoChanges`; sin carpetas nuevas.
  - `Documentos_repetidos_no_se_releen`: segundo punto con un documento nuevo → la fuente recibe en `OpenDocumentsTar`
    solo ese `storageKey`.
  - `Documento_modificado_fuera_del_sistema_es_contenido_nuevo`: cambiar bytes y fecha de un archivo → nuevo blob; el
    blob anterior sigue y el manifiesto anterior sigue sellado; historial con "documento modificado fuera del sistema".
  - `Documento_que_cambia_durante_la_lectura_no_publica`: la fuente devuelve un tamaño distinto en el `tar` las dos
    veces → `Failed` con el `storageKey`; `PointIds()` sin cambios.
  - `Fila_sin_archivo_no_publica`.
  - `Corte_en_cada_etapa_no_deja_punto` (Theory con `"point:after-dump"`, `"point:after-blobs"`,
    `"point:before-manifest"`, `"publish:before-move"`): `Fault` lanza → `PointIds()` igual que antes; el siguiente
    `TakePoint` sin fallo funciona y reutiliza los blobs ya publicados.
  - `Disco_lleno_no_publica`: `Fault` lanza `IOException("No queda espacio")` en `"stage"` → `Failed`; sin punto.
- [ ] **Paso 2:** → FALLA. **Paso 3:** implementar. **Paso 4:** → PASA.
- [ ] **Paso 5: prueba contra Docker real** (sandbox o instalación de prueba): `tecnm backup run --force` dos veces
  seguidas → primero `hecho`, segundo `sin-cambios`; subir un PDF desde la app → el siguiente punto agrega 1 blob.
- [ ] **Paso 6: Commit** (con autorización): `feat(cli): puntos de recuperación con almacén por SHA-256`

### Task 5: Retención, protección y limpieza

**Archivos:**
- Crear: `backend/tools/TecnmCli/Backups/Retention.cs`
- Test: `.../CliBackups/RetentionTests.cs`

**Interfaces:**
- Consume: `BackupDestination`, `RetentionPolicy`, `BackupHistory`.
- Produce:
  - `record PointInfo(string Id, DateTimeOffset Created, string Tipo, bool Pinned)`
  - `static IReadOnlySet<string> Retention.Keep(IReadOnlyList<PointInfo> points, RetentionPolicy p, DateTimeOffset now, string? lastFullyVerified, string? lastTestRestored, string? beingRestored)`
    — todos los de las últimas `HorasTodo`; el último de cada uno de los últimos `Diarios` días con punto, de las
    últimas `Semanales` semanas ISO y de los últimos `Mensuales` meses; más los protegidos del spec (verificado, probado,
    `previo-a-*` de 30 días, fijados, el que se restaura).
  - `static GcReport Retention.Collect(BackupDestination d, RetentionPolicy p, DateTimeOffset now, TimeSpan grace, string? lastFullyVerified, string? lastTestRestored)`
    → `record GcReport(int PointsRemoved, int BlobsRemoved, long BytesFreed, string? SkippedReason)`.
    Bajo candado: borra manifiestos (y su carpeta) que no están en `Keep`; **si algún manifiesto restante no se puede
    leer, no barre** (`SkippedReason`); barre blobs no nombrados con fecha > `grace`; limpia `.tmp/` > `grace` y
    `cuarentena/` > 30 días.

- [ ] **Paso 1: tests que fallan**
  - `Keep_abuelo_padre_hijo` con 120 puntos diarios sintéticos → exactamente los esperados (contar diarios, semanales,
    mensuales y las 48 h).
  - `Keep_nunca_suelta_protegidos` (fijado viejo, `previo-a-restaurar` de hace 10 días, último verificado, último probado).
  - `Collect_no_borra_blob_compartido`: blob nombrado por un punto que se queda y otro que sale → sigue.
  - `Collect_respeta_gracia`: blob huérfano de hace 1 h (respaldo en curso simulado) → sigue; de hace 25 h → se borra.
  - `Collect_no_barre_si_un_manifiesto_esta_dañado`: dañar un manifiesto restante → `BlobsRemoved == 0` y `SkippedReason` no vacío.
  - `Collect_espera_el_candado`: con el candado tomado por otro `Lock`, `Collect` con espera corta lanza
    `BackupBusyException` y no borra nada.
  - `Collect_cortado_a_media_barrida_se_completa_despues`: `Fault` en `"gc:sweep"` tras el primer blob → segunda
    llamada termina; ningún blob nombrado desapareció.
- [ ] **Pasos 2–4:** FALLA → implementar → PASA.
- [ ] **Paso 5: Commit** (con autorización): `feat(cli): retención con protección y limpieza por marcar y barrer`

### Task 6: Sincronización al segundo destino sin propagar daños

**Archivos:**
- Crear: `backend/tools/TecnmCli/Backups/Syncer.cs`
- Test: `.../CliBackups/SyncerTests.cs`

**Interfaces:**
- Consume: Tareas 1, 2, 5.
- Produce:
  - `static bool Syncer.CopyVerified(string sourcePath, string expectedSha256, BackupDestination to, string finalPath)`
    → `false` si el hash leído del origen no coincide (no escribe nada); si el destino ya tiene el archivo con otro
    contenido, lo mueve a `cuarentena/<fecha>-<nombre>` y publica la copia buena.
  - `static SyncReport Syncer.Sync(BackupDestination from, BackupDestination to, int marginPct = 10)`
    → `record SyncReport(int PointsCopied, int FilesCopied, long Bytes, IReadOnlyList<string> Damaged, string? SkippedReason)`.
    Candados en orden principal → segundo. Por cada punto válido de `from` que `to` no tiene: calcula bytes faltantes;
    si `to.FreeBytes() < faltantes * 1.10` → `SkippedReason = "sin espacio: faltan X MB"` sin escribir. Copia blobs y
    dump con `CopyVerified`, **al final** el manifiesto (validado con `IsSealed`). Un origen dañado va a `Damaged` y
    ese punto no se publica en `to`. Después aplica `Retention.Collect` en `to`.
  - Destino no disponible (`TryOpen` → null, `IOException` de red o dispositivo) → `SkippedReason = "segundo destino no disponible"`; el estado
    queda `pendiente`.

- [ ] **Paso 1: tests que fallan** (dos carpetas temporales)
  - `Sync_copia_todo_y_cada_destino_restaura_solo`: tras `Sync`, borrar la carpeta principal entera; para cada punto de
    `to`, todo lo que nombra el manifiesto existe con su hash.
  - `Sync_solo_copia_lo_que_falta`: segundo `Sync` → `FilesCopied == 0`.
  - `Sync_no_propaga_blob_dañado`: voltear un byte de un blob en `from` → no aparece en `to`, el punto que lo usa no se
    publica en `to`, `Damaged` lo nombra.
  - `Sync_reemplaza_dañado_del_destino_via_cuarentena`: blob dañado en `to` y sano en `from` → queda el sano y el dañado
    en `cuarentena/`.
  - `Sync_cortado_se_reanuda` (Theory: `Fault` en `"sync:after-blob"` y en `"sync:before-manifest"`): no hay punto
    visible en `to`; el segundo `Sync` lo completa.
  - `Sync_sin_espacio_no_escribe`: `FreeBytes` falso (hacer `FreeBytes` virtual o pasar `Func<long>` en el test) por
    debajo del margen → `SkippedReason` con "sin espacio" y `to` intacto.
  - `Sync_destino_desconectado`: borrar el marcador de `to` → `SkippedReason` "no disponible"; nada escrito.
- [ ] **Pasos 2–4:** FALLA → implementar → PASA.
- [ ] **Paso 5: Commit** (con autorización): `feat(cli): sincronización verificada al segundo destino`

### Task 7: Verificación completa y reparación

**Archivos:**
- Crear: `backend/tools/TecnmCli/Backups/Verifier.cs`
- Test: `.../CliBackups/VerifierTests.cs`

**Interfaces:**
- Consume: Tareas 1, 2, 6 (`CopyVerified`).
- Produce:
  - `static VerifyReport Verifier.Verify(BackupDestination d, BackupDestination? other, bool full)`
    → `record VerifyReport(int FilesChecked, int Repaired, IReadOnlyList<string> DamagedPoints)`.
    `full=false`: solo los 2 últimos manifiestos (lectura y `IsSealed`) y existencia de lo que nombran.
    `full=true`: relee cada dump y blob y compara hashes. Un archivo dañado o faltante se repara desde `other` con
    `CopyVerified` (el dañado va a cuarentena); sin copia sana → su punto va a `DamagedPoints` y al historial `dañado`.

- [ ] **Paso 1: tests que fallan**
  - `Verify_full_detecta_y_repara_desde_el_otro`.
  - `Verify_no_repara_con_copia_dañada`: dañado en los dos → no cambia nada en ninguno; `DamagedPoints` con el punto.
  - `Verify_rapido_detecta_manifiesto_truncado` (simula apagón con caché de escritura: truncar `manifiesto.json` a la
    mitad) → el punto deja de aparecer en `PointIds()` y queda en `DamagedPoints`.
  - `Verify_reporta_blob_faltante`.
- [ ] **Pasos 2–4:** FALLA → implementar → PASA.
- [ ] **Paso 5: Commit** (con autorización): `feat(cli): verificación y reparación de respaldos`

### Task 8: Restaurar un punto (desde cualquier destino) sin dejar el sistema a medias

**Archivos:**
- Modificar: `backend/tools/TecnmCli/Deployment.cs` (`Restore`, `BackupStamps`, `Backup`)
- Crear: `backend/tools/TecnmCli/Backups/PointRestorer.cs`
- Test: `.../CliBackups/PointRestorerTests.cs`; `backend/tests/TecnmInventario.Api.Tests/CliDeployLogicTests.cs` (lo que cambie de `RestoreScript`)

**Interfaces:**
- Consume: Tareas 1, 2, 4 (`PointWriter` para el punto `previo-a-restaurar`), 7 (`Verify` de un punto).
- Produce:
  - `static RestoreSource? PointRestorer.Find(BackupPlan p, string repoId, string pointId)` → el primer destino
    (principal, luego segundo) donde el punto existe **y** pasa verificación completa de lo que nombra.
    `record RestoreSource(BackupDestination Dest, Manifest Manifest)`.
  - `static string PointRestorer.DocumentsStageScript` — script `sh` que recibe un `tar` por stdin y lo extrae en
    `/data/documents.restaurando` (borrándola antes si existe); y `DocumentsSwapScript` que hace
    `mv documents documents.anterior && mv documents.restaurando documents && rm -rf documents.anterior`.
  - `Deployment.Restore(string id)` acepta un id de punto o un stamp del formato anterior. Para un punto: verificar →
    punto `previo-a-restaurar` (si falla, no se restaura) → preparar documentos (tar armado desde el almacén con los
    `storageKey` del manifiesto) → detener api → `RestoreScript` actual con el `base.dump` → solo si salió bien,
    `DocumentsSwapScript` → scripts del esquema → iniciar api. Si falla la base, se borra `documents.restaurando` y no
    se cambia nada.
  - `Deployment.Backup()` (lo usan `tecnm backup` y `tecnm update`) toma el punto con `PointWriter`: tipo `manual`
    desde `backup` y `previo-a-actualizar` desde `update`, con `force: true` (un respaldo pedido siempre se toma).
  - `BackupStamps()` / `backup list` devuelven puntos de ambos destinos (`id`, destino, estado) más los del formato
    anterior marcados `formato-anterior`.

- [ ] **Paso 1: tests que fallan**
  - `Find_usa_el_segundo_si_el_principal_no_esta`.
  - `Find_salta_un_destino_con_el_punto_dañado` (blob dañado en el principal, sano en el segundo → devuelve el segundo).
  - `Tar_de_restauracion_reconstruye_storageKeys`: el `tar` armado desde el almacén tiene exactamente las rutas
    `storageKey` del manifiesto con los bytes correctos (leerlo con `TarReader`).
- [ ] **Pasos 2–4:** FALLA → implementar → PASA.
- [ ] **Paso 5: prueba real en sandbox**: restaurar un punto; restaurar con el principal renombrado (solo segundo);
  matar `docker compose exec` del restore a mitad (`taskkill`) → la base sigue como estaba (una transacción) y
  `/data/documents` intacto.
- [ ] **Paso 6: Commit** (con autorización): `feat(cli): restaurar puntos desde cualquier destino`

### Task 9: Recursos, prueba de restauración y corrida programada

**Archivos:**
- Crear: `backend/tools/TecnmCli/Backups/CpuGate.cs`, `.../Backups/TestRestorer.cs`, `.../Backups/BackupRunner.cs`
- Modificar: `backend/tools/TecnmCli/DeployLogic.cs` (`BackupSchedule`: trigger cada hora, `MaxAge` sigue 26 h),
  `backend/tools/TecnmCli/Deployment.cs` (`ScheduleBackup`, `BackupScheduled`, crontab `0 * * * *`), `Status`
- Test: `.../CliBackups/CpuGateTests.cs`, `.../CliBackups/BackupRunnerTests.cs`, `CliDeployLogicTests.cs` (XML de la tarea),
  `.../CliBackups/TestRestorerIntegrationTests.cs` (`[Trait("Category","Integration")]`)

**Interfaces:**
- Produce:
  - `static double? CpuGate.SampleCpuPercent()` (Windows: `GetSystemTimes` dos lecturas a 1 s; Linux: `/proc/stat`);
    `static bool CpuGate.WaitForQuiet(ResourcePolicy r, Func<double?> sample, Action<TimeSpan> sleep, out double? lastPct)`
    → `true` cuando baja del umbral; pospone en tandas de 10 min hasta `PosponerMaxMin`; al llegar al máximo devuelve
    `true` igual (y `lastPct` para el historial). `sin-limite` → `true` de inmediato. Lectura `null` → no espera.
  - `static TestRestoreResult TestRestorer.Run(BackupDestination d, string pointId)` →
    `record TestRestoreResult(bool Ok, string Detail)`: contenedor `docker run -d --rm --memory 256m --cpus 0.5 --network none postgres:18-alpine`
    con nombre `tecnm-prueba-<id>`, `pg_restore`, compara `max(audit_log_id)` y `count(*)` de `documents` con el
    manifiesto, revisa que todo `storage_key` de la base esté en el manifiesto y su blob exista con su hash;
    `docker rm -f` en `finally`.
  - `sealed class BackupRunner(Deployment d, BackupPlan p)`: `int RunScheduled(DateTimeOffset now)` y
    `int RunManual(bool force)`. Candado de proceso en `database/.respaldo.candado` (mismo mecanismo que el destino:
    si ya corre otro, historial `omitido` y salida 0). Arma `BackupState` del historial, llama `Due`, `WaitForQuiet`
    antes de `Point`/`Verify`/`TestRestore`, y ejecuta en orden `Point → Sync → Collect → Verify → TestRestore`.
    Cada trabajo registra en el historial resultado, CPU del proceso (`Process.TotalProcessorTime`) y bytes.
  - `BackupSchedule.WindowsTaskXml`: `<Repetition><Interval>PT1H</Interval></Repetition>` diario desde las 00:00 con
    los mismos `Settings` de hoy y `Arguments` = `backup run --scheduled`; `ExecutionTimeLimit` `PT4H`.

- [ ] **Paso 1: tests que fallan**
  - `WaitForQuiet_pospone_y_luego_corre`: muestras `[95, 95, 50]` → dos esperas de 10 min y `true`.
  - `WaitForQuiet_corre_al_llegar_al_maximo`: siempre 95, máximo 60 → 6 esperas y `true`.
  - `Tarea_de_Windows_cada_hora` (en `CliDeployLogicTests`): el XML contiene `PT1H`, `backup run --scheduled`,
    `StartWhenAvailable` y `DisallowStartIfOnBatteries` `false`.
  - `Runner_omite_si_otro_proceso_corre`: candado de proceso tomado → historial `omitido`, código 0.
  - `Runner_segundo_destino_desconectado_no_falla_el_punto`: punto `hecho`, sync `pendiente`; tras `AvisarCopiaAtrasadaDias`
    el estado del panel (Tarea 10) avisa.
  - `TestRestorer_detecta_dump_que_no_restaura` (Integration): dump truncado → `Ok == false`, contenedor borrado
    (`docker ps -a --filter name=tecnm-prueba-` vacío).
  - `TestRestorer_ok_con_punto_real` (Integration, Testcontainers como el resto de la suite).
- [ ] **Pasos 2–4:** FALLA → implementar → PASA (`--filter "FullyQualifiedName~CliBackups"` y luego con Integration).
- [ ] **Paso 5: Commit** (con autorización): `feat(cli): corrida programada, control de CPU y prueba de restauración`

### Task 10: Panel, comandos directos y documentación

**Archivos:**
- Crear: `backend/tools/TecnmCli/Tui/BackupPanel.cs`
- Modificar: `backend/tools/TecnmCli/Menu.cs` (opción P abre el panel), `backend/tools/TecnmCli/Commands.cs`
  (`Help` y `switch`), `backend/tools/TecnmCli/Tui/StatusDashboard.cs`, `backend/tools/TecnmCli/Tui/BackupDashboard.cs`,
  `specs/deployment.spec.md`, `docs/DESPLIEGUE.md`, `AGENTS.md` (línea de despliegue), `specs/respaldos-programados.design.md` (estado: implementado)
- Test: `.../CliBackups/BackupPanelTests.cs`, `CliDeployLogicTests.cs` (documentos de instalación)

**Interfaces:**
- Produce:
  - `static IReadOnlyList<Note> BackupPanel.Summary(BackupPlan p, IReadOnlyList<HistoryEntry> h, DestinationsStatus s, DateTimeOffset now)`
    — las líneas del bloque superior del spec (último punto, segundo destino, última prueba, próximos, semana, espacio)
    y los avisos: sin punto > 26 h con cambios, copia atrasada > `AvisarCopiaAtrasadaDias`, prueba fallida o > 14 días,
    puntos dañados.
  - Opciones 1–6 y R, H, T, V, X, F, P, D como en el panel del spec; horas con `Ui.Choose` (24 opciones `HH:00` más
    "otra" con `Ui.Ask` validada `HH:mm`), días con casillas, destinos con `Ui.Ask` + validación (existe, escribible,
    espacio libre ≥ 7 × promedio semanal de las últimas 4, aviso de unidad mapeada con la UNC propuesta vía
    `WNetGetConnection`, búsqueda del marcador en otras unidades si el destino no responde; si la UNC pide usuario, ofrecer guardarlo con
    `cmdkey /add:<servidor> /user:<usuario> /pass` — la contraseña la teclea el admin en `cmdkey`, nunca pasa por el JSON).
  - Comandos (con `--json`): `backup` (= `backup run`), `backup run [--scheduled] [--force]`, `backup list`,
    `backup plan [show]`, `backup plan set --hora HH:MM --dias L,M,X --extra HH:MM,… --diarios N --semanales N --mensuales N --principal RUTA --segundo RUTA|off --cpu N --posponer N --prioridad baja|normal|sin-limite`,
    `backup sync`, `backup verify [--full]`, `backup test-restore`, `backup pin|unpin PUNTO`,
    `restore --backup PUNTO --yes`, `schedule-backup`.

- [ ] **Paso 1: tests que fallan**
  - `Summary_avisa_copia_atrasada`, `Summary_avisa_prueba_vieja`, `Summary_sin_avisos_con_todo_al_dia`.
  - `Plan_set_valida_y_guarda` (parser de `backup plan set` → `BackupPlan` y `Validate()`).
  - Los tests existentes de documentos de instalación (`Los_documentos_de_instalacion_no_citan_scripts_inexistentes`)
    siguen pasando.
- [ ] **Pasos 2–4:** FALLA → implementar → PASA.
- [ ] **Paso 5:** `dotnet build backend/TecnmInventario.slnx` sin warnings nuevos; `tecnm backup plan show --json`
  devuelve el plan por omisión.
- [ ] **Paso 6: Commit** (con autorización): `feat(cli): panel de respaldos y comandos`

### Task 11: Pruebas de fallos reales (con evidencia)

No es código: es la corrida en una máquina real con la instalación de prueba (`tecnm` publicado, Docker Desktop) y
dos destinos reales: **una USB** y **una carpeta de red** (`\\<equipo>\tecnm-prueba`, compartida desde otra PC o desde
la misma con `New-SmbShare`). Cada caso guarda en `odd/tasks/respaldos-fallos.md`: comando, salida, `historial.jsonl`
relevante y el resultado de `tecnm backup verify --full`.

- [ ] **Corte de proceso durante el punto:** `tecnm backup run --force` y `taskkill /F` del proceso a los 1, 3 y 5 s
  (con documentos de prueba suficientes para que dure). Esperado: sin punto nuevo visible; el candado queda libre; la
  siguiente corrida publica y reutiliza blobs; `verify --full` limpio.
- [ ] **USB fuera a mitad de la sincronización:** iniciar `tecnm backup sync` y desconectar la USB. Esperado:
  `pendiente`, ningún punto visible a medias en la USB al reconectar; el siguiente `sync` termina; `verify --full` de la
  USB limpio.
- [ ] **Carpeta de red caída:** quitar el recurso compartido (`Remove-SmbShare` o desconectar la red) durante `sync`.
  Esperado: igual que la USB; el aviso de copia atrasada aparece al pasar `AvisarCopiaAtrasadaDias` (simularlo con el
  reloj del plan en 0 días).
- [ ] **Destino lleno:** USB pequeña (o partición/VHD de 50 MB) como segundo destino con más datos que espacio.
  Esperado: "sin espacio: faltan X MB", nada escrito; el principal intacto.
- [ ] **Corrupción:** voltear bytes de un blob y truncar un `base.dump` y un `manifiesto.json` en el principal.
  Esperado: `verify --full` repara desde el segundo, deja los dañados en `cuarentena/` y la sincronización no copia lo
  dañado hacia el segundo.
- [ ] **Apagón simulado:** máquina virtual o equipo de prueba: apagar a la fuerza (botón o `Stop-VM -TurnOff`) durante
  `backup run`. Esperado al encender: la tarea corre al despertar (`StartWhenAvailable`), la validación rápida no
  encuentra puntos falsos, `verify --full` limpio.
- [ ] **Carpeta equivocada:** configurar como segundo destino `D:\` con archivos y una ruta de USB sin montar.
  Esperado: rechazo con `BACKUP_DEST_NOT_EMPTY` / "no disponible"; ningún archivo creado ni borrado.
- [ ] **Dos corridas a la vez:** `tecnm backup run --force` en dos terminales. Esperado: una corre, la otra `omitido`.
- [ ] **Restauración desde el segundo destino** con el principal renombrado, y **prueba de restauración** forzada
  (`tecnm backup test-restore`) con un dump dañado → falla visible en el panel.
- [ ] **Consumo:** registrar CPU y RAM de `tecnm` y del contenedor durante un punto con 500 documentos nuevos
  (`docker stats --no-stream`, Administrador de tareas) y confirmar que con `prioridad baja` la API sigue respondiendo
  (`curl` a `/api/health` en bucle sin errores).
- [ ] **Commit** (con autorización): `docs: evidencia de pruebas de fallos de respaldos`
