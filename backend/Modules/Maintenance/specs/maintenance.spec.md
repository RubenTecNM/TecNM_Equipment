# Spec — Mantenimiento (Maintenance)

## Propósito

Mantenimientos **preventivos y correctivos** de los activos con un flujo de estados (programar, iniciar,
completar o cancelar), su calendario de vencimientos y el registro retroactivo de intervenciones ya hechas.
Iniciar un mantenimiento **saca el activo de circulación** (EN_MANTENIMIENTO); cerrarlo o cancelarlo lo
libera según sus incidentes y asignación. Backend: `backend/Modules/Maintenance/` (lotes M.1-M.5 y
registro retroactivo). Frontend: `frontend/src/modules/maintenance/README.md`.

## Estados

| Estado | Significado | Fechas que exige (CHECK) |
| --- | --- | --- |
| `PROGRAMADO` | Agendado, aún no empieza | `scheduled_at` |
| `EN_CURSO` | En ejecución; el activo está EN_MANTENIMIENTO | `started_at` |
| `COMPLETADO` | Terminado (terminal) | `started_at` y `performed_at`, con `performed_at >= started_at` |
| `CANCELADO` | Cancelado con motivo (terminal) | `cancelled_at` |

Transiciones (`MaintenanceStatusTransitions`): PROGRAMADO → EN_CURSO | CANCELADO; EN_CURSO → COMPLETADO | CANCELADO.
El registro retroactivo crea directamente un COMPLETADO.

## Permisos

| Permiso | Roles | Qué permite |
| --- | --- | --- |
| `maintenance.view` | ADMIN | Listado, detalle, calendario |
| `maintenance.manage` | ADMIN | Altas, iniciar, completar, cancelar, editar, técnicos, evidencias (`MAINTENANCE`) |
| `maintenance.delete` | ADMIN | Borrado lógico |

Scripts: `scripts/add-maintenance-workflow.sql` (esquema) y `scripts/add-maintenance-permissions.sql`.

## Endpoints

| Método | Ruta | Permiso | Descripción |
| --- | --- | --- | --- |
| `GET` | `/api/maintenance` | view | Paginado (`pageSize` ≤ 100). Filtros: `assetId`, `status` (repetible), `maintenanceTypeId`, `performedBy`, `from`, `to`, `search` (≤ 200; código de activo o descripción), `onlyOpen`. Orden: realizado, iniciado o programado más reciente primero. 404 si `assetId` no existe |
| `GET` | `/api/maintenance/{id}` | view | Detalle: datos del listado + descripción, piezas, costo, estado del activo antes/después, incidente, cancelación, creado. 404 si no existe o está borrado |
| `GET` | `/api/maintenance/schedule?days=N` | view | `overdue` (PROGRAMADO con fecha pasada), `upcoming` (PROGRAMADO dentro de la ventana) y `dueWithoutSchedule` (último preventivo COMPLETADO por activo cuyo próximo vence en la ventana sin nada PROGRAMADO o EN_CURSO), más `counts`. `days` 1-365; por omisión `Maintenance:ScheduleWindowDays` (30) |
| `GET` | `/api/maintenance/technicians` | manage | Usuarios activos que pueden atender mantenimientos |
| `POST` | `/api/maintenance` | manage | Programar: `assetId`, `maintenanceTypeId`, `scheduledAt`, `performedBy?`, `description?` → 201 PROGRAMADO |
| `POST` | `/api/maintenance/start` | manage | Iniciar sin programar: `assetId`, `maintenanceTypeId`, `performedBy?` (por omisión quien inicia), `description?`, `incidentId?` (abierto, del activo) → 201 EN_CURSO |
| `POST` | `/api/maintenance/record` | manage | Registro retroactivo (ver abajo) → 201 COMPLETADO |
| `POST` | `/api/maintenance/{id}/start` | manage | Iniciar un PROGRAMADO: `expectedVersion`, `incidentId?` |
| `POST` | `/api/maintenance/{id}/complete` | manage | Completar un EN_CURSO: `expectedVersion`, `description?`, `partsUsed?`, `cost?`, `nextMaintenanceAt?` (futura). Textos vacíos conservan lo guardado. `performed_at` lo pone el servidor. Respuesta con `released`, `assetStatusCode`, `openIncidents` |
| `POST` | `/api/maintenance/{id}/cancel` | manage | Cancelar PROGRAMADO o EN_CURSO: `expectedVersion`, `reason` (obligatorio, ≤ 500). Misma respuesta de liberación |
| `PUT` | `/api/maintenance/{id}` | manage | Editar con el estado completo de los editables. PROGRAMADO: `scheduledAt`, `maintenanceTypeId`, `performedBy`, `description`. EN_CURSO: `performedBy`, `description` (los otros omitidos = sin cambio; un valor distinto = 400). `performedBy`/`description` en null los borran. COMPLETADO/CANCELADO no se editan |
| `DELETE` | `/api/maintenance/{id}?expectedVersion=N` | delete | Borrado lógico. EN_CURSO → 400. Con documentos → 409 "El mantenimiento tiene documentos asociados." |

### Registro retroactivo (`POST /api/maintenance/record`)

Para capturar una intervención que ya ocurrió.

| Campo | Regla |
| --- | --- |
| `assetId`, `maintenanceTypeId` | Existentes |
| `performedAt` | Obligatoria, no futura (holgura de 2 minutos) |
| `startedAt?` | ≤ `performedAt`; por omisión = `performedAt` |
| `description` | Obligatoria ("qué se hizo"), ≤ 4000 |
| `partsUsed?` | ≤ 4000 |
| `cost?` | ≥ 0, máximo 2 decimales |
| `nextMaintenanceAt?` | Posterior a `performedAt` |
| `performedBy?` | Técnico válido; por omisión quien registra |
| `incidentId?` | Del mismo activo, en cualquier estado |

- No cambia el estado del activo ni resuelve el incidente (solo lo vincula). `status_before_id` y
  `status_after_id` quedan null (dato desconocido). Se permite aunque el activo tenga un EN_CURSO.
- Activo borrado lógicamente o DADO_DE_BAJA → 400.
- Respuesta 201 + `Location`: `maintenanceRecordId`, `status`, `assetId`, `performedAt`, `version`.
- Aparece en listado, detalle y, si es preventivo con próximo en la ventana, en `dueWithoutSchedule`.

## Reglas de negocio

- **Regla 19:** los handlers que deciden según el activo (iniciar, completar, cancelar, registrar) abren su
  transacción, toman `AssetRowLock` primero, recargan y comparan versiones después del lock.
- **Un solo EN_CURSO por activo** (`ux_maintenance_one_in_progress`); un segundo inicio → 400
  "El activo ya tiene un mantenimiento en curso."
- **Liberación del activo** (`AssetReleasePolicy`, compartida con ResolveIncident): con otro EN_CURSO queda
  EN_MANTENIMIENTO; con un incidente EN_REPARACION, EN_MANTENIMIENTO; con otros incidentes abiertos, CON_FALLA;
  si no, ASIGNADO (asignación vigente) o DISPONIBLE.
- Mientras hay un EN_CURSO el activo no se mueve, no se asigna y no sale de EN_MANTENIMIENTO por
  `PATCH /status`.
- **Baja del activo** (`POST /api/disposals`): con un EN_CURSO → 400 "El activo tiene un mantenimiento en curso.
  Ciérralo o cancélalo antes de darlo de baja."; los PROGRAMADOS se cancelan en la misma transacción
  ("Cancelado por baja del activo.", auditados).
- **Concurrencia:** toda escritura lleva `expectedVersion`; versión vieja → 409 "El mantenimiento fue modificado
  por otro usuario mientras tanto." Un PUT sin cambios reales no escribe ni audita (regla 15).
- **Auditoría:** INSERT/UPDATE/DELETE en `audit_log` con proyección explícita, en la misma transacción.
- **Regla 20:** los registros borrados no salen en listado, detalle ni calendario; operar sobre un mantenimiento
  cuyo activo está borrado → 400.

## Datos

`maintenance_records`: `status`, `scheduled_at`, `started_at`, `performed_at` (cierre; no existe `completed_at`),
`next_maintenance_at`, `description`, `parts_used`, `cost numeric(14,2)`, `incident_id`, `performed_by`,
`status_before_id`/`status_after_id`, `cancelled_at`, `cancellation_reason`, más versión y borrado lógico.
CHECK `ck_maintenance_records_*`. `maintenance_types`: PREVENTIVO, CORRECTIVO.
`scripts/add-maintenance-fields.sql` es OBSOLETO (lo sustituye y corrige `add-maintenance-workflow.sql`).

## Frontend

- `/maintenance`: Calendario y Lista con filtros en la URL; altas (programar, iniciar ahora).
- `/maintenance/:id`: detalle con acciones según estado y permisos, 409 con "Recargar" y evidencias.
- Ficha del activo: lista compacta, aviso de EN_CURSO, registrar realizado, programar e iniciar ahora.
- Modal de baja: aviso de EN_CURSO (bloquea) y de PROGRAMADOS que se cancelarán.

## Criterios de aceptación

- [x] Programar, iniciar, completar y cancelar con bloqueo y liberación del activo
- [x] Un solo mantenimiento en curso por activo
- [x] Listado paginado con filtros, detalle y calendario (vencidos, próximos, preventivos sin programar)
- [x] Editar y borrar con versión; borrado bloqueado por evidencias
- [x] Registro retroactivo de un mantenimiento ya realizado
- [x] La baja del activo respeta el mantenimiento en curso y cancela los programados
- [ ] Correctivo que resuelve su incidente en un paso (pendiente: `plans/pendientes-backend.md`)
- [ ] Recordatorios por correo (backlog)

## Vale de resguardo al completar (specs/vale-resguardo.design.md)
- Si al completar el activo vuelve a `ASIGNADO` y desde su vale vigente se instalaron o retiraron componentes,
  en la misma transacción se cierra ese vale (firmado → `CERRADO`, pendiente → `CANCELADO`) y se crea uno
  `PENDIENTE` (`CAMBIO_COMPONENTES`) para el mismo resguardante. Sin cambios, o si el activo queda `DISPONIBLE`,
  no se emite vale. Cancelar un mantenimiento no emite vale. Pruebas: `CustodyVoucherMaintenanceTests`.
