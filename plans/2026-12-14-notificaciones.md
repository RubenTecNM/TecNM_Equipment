# Notificaciones en tiempo real Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Avisos por rol guardados en `notifications`, con toque en vivo por SignalR y respaldo por consulta, campana e historial en el frontend.

**Architecture:** Cada servicio de negocio llama `INotifier.Add` dentro de su transacción (la fila vive o muere con el cambio); el toque `{ unread }` sale por SignalR al grupo `user:{id}` solo después del commit. Destinatarios calculados en el servidor por `NotificationRecipients`. Un `BackgroundService` horario crea los avisos por tiempo con `dedupe_key`.

**Tech Stack:** .NET 10, EF Core database-first, PostgreSQL 18 (`inventario`), SignalR (framework compartido), Vue 3 + `@microsoft/signalr` (aprobada), xUnit + Testcontainers, `node --test`.

**Spec:** `specs/notificaciones.design.md`

**Prerrequisito de ejecución:** trabajar en un worktree propio (`feat/notificaciones`) que parta de un commit que ya incluya la auditoría (`ensure_audit_columns()`, `scripts/add-audit-columns.sql`). Hoy ese cambio está sin commit en el clon del Escritorio: pedir al usuario que autorice su commit antes de crear el worktree (AGENTS regla 2).

## Global Constraints

- Sin commits ni push sin autorización explícita del usuario (AGENTS regla 2). Cada tarea deja su cambio en el árbol de trabajo.
- Database-first: `database.sql` es la fuente; tabla nueva también en un script idempotente de `scripts/`, en `scripts/README.md`, en `PostgresTestSupport.cs` y enlazado en el `.csproj` de tests (`<Content Include=... Link="Sql\...">`).
- Toda tabla nueva queda cubierta por `SELECT ensure_audit_columns();` (9 campos de auditoría); soft delete solo (regla 20).
- Toda ruta con política; endpoints que escriben → permiso + script + prueba 403 (regla 21). Permiso nuevo: `notifications.use` para ADMIN, TECNICO y USUARIO_GENERAL; TECNICO y USUARIO_GENERAL se agregan en la matriz fija de `scripts/solo-logincontrol.sql` (si no, ese script los borra).
- Nadie recibe aviso de su propia acción; la cuenta `system` nunca es destinatario ni actor; comentarios internos de ticket nunca avisan al solicitante.
- Por SignalR solo viaja `{ "unread": n }`. Nunca datos de la entidad.
- Destinatarios con permisos reales de `role_permissions`, nunca roles fijos en código (salvo "ADMIN" para los avisos de administración del spec).
- Fallo al crear o empujar un aviso: se registra en log y nunca rompe la operación de negocio… excepto la inserción de la fila, que va en la misma transacción (si falla, falla la operación como cualquier otra escritura).
- Textos de aviso en español, sin nombres técnicos de evento. Constantes de tipo exactas (abajo).
- Sin librerías nuevas fuera de `@microsoft/signalr` (regla 10).
- Build y pruebas con `backend/TecnmInventario.slnx` (regla 17). Integración: un contenedor por clase; nunca correr toda la suite de integración de golpe (inunda Docker); filtrar por clase.
- Nunca tocar contenedores `tecnm-prod-*` ni `tecnm_inventario_db` desde pruebas. Verificación final en sandbox.

### Tipos de aviso (constantes en `NotificationTypes`)

| Tipo | Destinatarios |
|---|---|
| `ticket.created` | usuarios con `tickets.manage` cuyo rol no es ADMIN (ticket sin asignar) |
| `ticket.assigned` | asignado + solicitante |
| `ticket.commented` | solicitante (solo si el comentario no es interno) + asignado |
| `ticket.resolved` | solicitante |
| `ticket.autoclosed` | solicitante |
| `ticket.unassigned` (revisor, >4 h) | ADMIN |
| `incident.created` | portador actual del equipo (asignación activa) |
| `incident.assigned` | asignado |
| `incident.status` (en reparación) | portador |
| `incident.resolved` | portador + asignado |
| `incident.unassigned` (revisor, >4 h) | ADMIN |
| `maintenance.scheduled` | `performed_by` (asignado) + portador (programado) |
| `maintenance.completed` | portador |
| `maintenance.cancelled` | `performed_by` |
| `maintenance.overdue` (revisor) | `performed_by`; si es nulo, ADMIN |
| `asset.assigned` | nuevo portador |
| `asset.returned` | portador que devuelve |
| `voucher.pending` | asignatario del vale |
| `voucher.signed` | `created_by` y `witnessed_by` del vale |
| `inventory.differences` (al cerrar sesión) | ADMIN (resumen) + cada `checked_by` (las suyas) |
| `user.imported`, `user.role_changed` | ADMIN |
| `warranty.expiring` (revisor, ≤30 días) | ADMIN |
| `disposal.acta_pending` (revisor, 7 días sin documento de acta) | ADMIN |

"Portador" = `asset_assignments.assigned_to` de la asignación activa del equipo.

## Review Focus

1. Usuario con rol cambiado o desactivado mientras está conectado: deja de recibir toques al reconectar y la API le niega la lista (sesión revalidada) — prueba en Task 3.
2. Equipo sin portador (sin asignación activa): eventos de incidente/mantenimiento no fallan y simplemente no avisan a nadie de ese lado — prueba en Task 5.
3. Revisor horario corriendo dos veces seguidas: no duplica avisos (dedupe) — prueba en Task 7.
4. Un usuario pide `POST /api/notifications/{id}/read` con el id de un aviso ajeno: 404, sin revelar que existe — prueba en Task 4.
5. Conexión SignalR caída (nginx, CSRF, red): la campana sigue actualizándose por consulta cada 30 s — prueba en Task 8 (lógica de respaldo).

---

### Task 1: Tabla, entidad y permiso

**Files:**
- Modify: `database.sql` (tabla `notifications` antes de la sección de auditoría; permiso `notifications.use` en la semilla de permisos y en ADMIN)
- Create: `scripts/add-notifications.sql` (idempotente: tabla, índices, permiso, ADMIN, `SELECT ensure_audit_columns();`)
- Modify: `scripts/solo-logincontrol.sql` (matriz: `('TECNICO','notifications.use')`, `('USUARIO_GENERAL','notifications.use')`), `scripts/README.md`
- Create: `backend/Core/Entities/Notification.cs`; Modify: `backend/Data/TecnmInventarioDbContext.cs` (o `.Custom.cs`, siguiendo el patrón de entidades con soft delete)
- Modify: `backend/tests/TecnmInventario.Api.Tests/Integration/PostgresTestSupport.cs`, `TecnmInventario.Api.Tests.csproj`
- Test: `backend/tests/TecnmInventario.Api.Tests/Integration/NotificationsSchemaTests.cs`

Columnas: `notification_id bigint identity PK`, `user_id bigint NOT NULL → app_users`, `type varchar(40) NOT NULL`, `title varchar(160) NOT NULL`, `body varchar(500)`, `link varchar(300)`, `entity_type varchar(40)`, `entity_id bigint`, `dedupe_key varchar(120)`, `read_at timestamptz`. Índices: `(user_id, read_at)` y único parcial `(user_id, dedupe_key) WHERE dedupe_key IS NOT NULL AND NOT is_deleted`.

- [ ] **Step 1: Tests que fallan** — `Tabla_tiene_columnas_y_auditoria` (las 10 columnas + los 9 campos de auditoría), `Dedupe_repetido_falla_23505`, `Dedupe_nulo_se_permite_repetido`, `Script_es_idempotente` (correrlo dos veces), `Permiso_notifications_use_en_los_tres_roles_tras_solo_logincontrol`, y el modelo EF ida y vuelta (`ModeloEf_LeeYEscribeNotification`).
- [ ] **Step 2:** `dotnet test backend/TecnmInventario.slnx --filter "FullyQualifiedName~NotificationsSchemaTests"` → FAIL.
- [ ] **Step 3:** Implementar tabla, script, matriz, entidad y mapeo (`IsActive` con `= true` como en `MaintenanceRecord`).
- [ ] **Step 4:** Mismo filtro → PASS; además `--filter "FullyQualifiedName~SchemaTests|FullyQualifiedName~DbFieldLengthsTests"` sigue verde.

### Task 2: Reglas de destinatarios

**Files:**
- Create: `backend/Common/Notifications/NotificationTypes.cs` (constantes de la tabla), `backend/Common/Notifications/NotificationRecipients.cs`
- Test: `backend/tests/TecnmInventario.Api.Tests/NotificationRecipientsTests.cs` (InMemory, como el resto de pruebas unitarias del repo)

**Interfaces:**
- Produces: `Task<IReadOnlyList<long>> NotificationRecipients.ForAsync(string type, NotificationContext ctx, CancellationToken ct)`; `record NotificationContext(long? ActorId, long? TicketId = null, long? IncidentId = null, long? MaintenanceId = null, long? AssetId = null, long? VoucherId = null, long? InventorySessionId = null, bool InternalComment = false)`.

- [ ] **Step 1: Tests que fallan**, uno por fila de la tabla de tipos, más: `Excluye_al_actor`, `Comentario_interno_no_avisa_al_solicitante`, `Cuenta_system_nunca_es_destinatario`, `Ticket_created_usa_permisos_reales_no_roles` (TECNICO sin `tickets.manage` en `role_permissions` → no recibe), `Equipo_sin_portador_no_falla` (lista vacía), `Usuario_inactivo_o_borrado_no_recibe`.
- [ ] **Step 2:** `--filter "FullyQualifiedName~NotificationRecipientsTests"` → FAIL.
- [ ] **Step 3:** Implementar; consultas con `AsNoTracking`, sin N+1 (una consulta por tipo).
- [ ] **Step 4:** → PASS.

### Task 3: Notificador, hub e infraestructura

**Files:**
- Create: `backend/Common/Notifications/INotifier.cs`, `Notifier.cs`, `NotificationsHub.cs`
- Modify: `backend/Program.cs` (AddSignalR, `MapHub<NotificationsHub>("/hubs/notifications")` con la política por defecto, CORS: headers `X-Requested-With`, `X-SignalR-User-Agent`), `backend/Common/Middleware/CsrfMiddleware.cs` (exento solo `/hubs/notifications/negotiate`), cookie de sesión en el hub y `CloseOnAuthenticationExpiration`
- Modify: `frontend/nginx/default.conf.template` (`location /hubs/` con `Upgrade`/`Connection`), `frontend/vite.config.ts` (proxy `/hubs` con `ws: true`)
- Test: `backend/tests/TecnmInventario.Api.Tests/Integration/NotifierIntegrationTests.cs`

**Interfaces:**
- Produces: `Task INotifier.AddAsync(string type, NotificationContext ctx, string title, string? body, string? link, CancellationToken ct)` — calcula destinatarios, inserta filas en el `DbContext` actual (sin `SaveChanges` propio cuando hay transacción en curso; el llamador guarda), y si hay `TransactionRunner` registra `OnCommit` para el toque; `Task INotifier.NudgeAsync(IEnumerable<long> userIds, CancellationToken ct)` — para servicios con transacción propia, llamar después de su `CommitAsync`; `Task<int> INotifier.AddForUsersAsync(IEnumerable<long> userIds, string type, string title, string? body, string? link, string? entityType, long? entityId, string? dedupeKey, CancellationToken ct)` — usado por el revisor (Task 7).
- Hub: grupo `user:{id}` en `OnConnectedAsync`; sin métodos públicos.

- [ ] **Step 1: Tests que fallan** — `Aviso_se_revierte_con_la_transaccion` (Postgres real: operación que falla después de `AddAsync` → 0 filas), `Toque_sale_solo_despues_del_commit` (cliente de prueba conectado; nada antes del commit, `{unread:1}` después), `Cliente_solo_recibe_su_grupo`, `Negotiate_no_exige_csrf_pero_otras_rutas_si`, `Error_al_empujar_no_rompe_la_operacion` (hub caído → operación OK, log), `Sesion_revocada_cierra_o_rechaza_la_conexion` (Review Focus 1).
- [ ] **Step 2:** `--filter "FullyQualifiedName~NotifierIntegrationTests"` → FAIL.
- [ ] **Step 3:** Implementar. Las pruebas del toque reemplazan `IHubContext<NotificationsHub>` por un doble que registra los envíos (grupo + carga) en `ApiFactory`; no se agrega el paquete cliente de SignalR. `Cliente_solo_recibe_su_grupo` verifica el nombre de grupo que asigna `OnConnectedAsync` llamando al hub con un `HubCallerContext` de prueba.
- [ ] **Step 4:** → PASS.

### Task 4: API de notificaciones

**Files:**
- Create: `backend/Modules/Notifications/NotificationsController.cs`, `NotificationsService.cs`, `NotificationsDTOs.cs`, `specs/notifications.spec.md`
- Test: `backend/tests/TecnmInventario.Api.Tests/Integration/NotificationsApiTests.cs`

Rutas (todas `[Authorize(Policy = "notifications.use")]`): `GET /api/notifications?type=&unread=&page=&pageSize=` (paginación del repo, orden `created_at desc`), `GET /api/notifications/unread-count`, `POST /api/notifications/{id}/read`, `POST /api/notifications/read-all` (opcional `?type=`). Respuesta de lista con `type`, `title`, `body`, `link`, `createdAt`, `readAt`, más `groups: [{ type, unread }]`.

- [ ] **Step 1: Tests que fallan** — `Lista_solo_propias`, `Agrupa_por_tipo_con_conteo`, `Marcar_ajena_da_404` (Review Focus 4), `Read_all_por_tipo`, `Sin_permiso_403_con_texto_generico` (como `ForbiddenProblemDetailsTests`), `Sin_sesion_401`, `Escrituras_exigen_csrf`.
- [ ] **Step 2:** `--filter "FullyQualifiedName~NotificationsApiTests"` → FAIL.
- [ ] **Step 3:** Implementar siguiendo el patrón de módulos (validadores, DTOs, versión).
- [ ] **Step 4:** → PASS.

### Task 5: Emisión desde tickets, incidentes y mantenimiento

**Files:**
- Modify: `backend/Modules/Tickets/TicketsService.cs` (`CreateTicketAsync`, `AssignTicketAsync`, `AddTicketCommentAsync`, `ResolveTicketAsync`), `backend/Modules/Tickets/TicketAutoCloseService.cs` (`ticket.autoclosed`, actor nulo)
- Modify: `backend/Modules/Incidents/IncidentsService.cs` (`CreateIncidentAsync`, `AssignIncidentAsync`, `UpdateIncidentStatusAsync` solo al pasar a en reparación, `ResolveIncidentAsync`) — transacción propia: `AddAsync` antes de su `CommitAsync`, `NudgeAsync` después
- Modify: `backend/Modules/Maintenance/MaintenanceService.cs` (`ScheduleMaintenanceAsync`, `CompleteMaintenanceAsync`, `CancelMaintenanceAsync`) — mismo patrón
- Test: `backend/tests/TecnmInventario.Api.Tests/Integration/NotificationsEmissionTests.cs`

- [ ] **Step 1: Tests que fallan** — por cada método listado, la fila esperada para el destinatario correcto y ninguna para el actor; `Comentario_interno_solo_avisa_al_asignado`; `Incidente_en_equipo_sin_portador_no_falla` (Review Focus 2); `Rollback_de_incidente_no_deja_aviso` (conflicto de versión forzado).
- [ ] **Step 2:** `--filter "FullyQualifiedName~NotificationsEmissionTests"` → FAIL.
- [ ] **Step 3:** Implementar con textos del spec en español; `link` a la ruta del frontend del detalle.
- [ ] **Step 4:** → PASS; además las clases de integración existentes de Tickets, Incidents y Maintenance siguen verdes (filtrar por clase).

### Task 6: Emisión desde equipos, vales, levantamientos y usuarios

**Files:**
- Modify: `backend/Modules/Assets/AssetsService.cs` (`CreateAssetAssignmentAsync` → `asset.assigned`, `EndAssetAssignmentAsync` → `asset.returned`)
- Modify: `backend/Modules/CustodyVouchers/CustodyVouchersService.cs` (`IssueForAssignmentAsync` → `voucher.pending`, `SignAsync` → `voucher.signed`)
- Modify: `backend/Modules/InventorySessions/InventorySessionsService.cs` (`CloseInventorySessionAsync` → `inventory.differences`, solo si hay diferencias)
- Modify: `backend/Modules/Users/UsersService.cs` (`ImportDirectoryUserAsync` → `user.imported`, `AssignUserRoleAsync` → `user.role_changed`)
- Test: añadir casos a `NotificationsEmissionTests.cs`

- [ ] **Step 1: Tests que fallan** — uno por evento; `Cierre_sin_diferencias_no_avisa`; `Cada_contador_recibe_solo_las_suyas`.
- [ ] **Step 2:** → FAIL. **Step 3:** Implementar. **Step 4:** → PASS + clases existentes de esos módulos verdes.

### Task 7: Revisor horario

**Files:**
- Create: `backend/Modules/Notifications/NotificationsSweepService.cs` (`BackgroundService`, intervalo 1 h, como `TicketAutoCloseService`) y `NotificationsSweep.cs` (lógica probable sin temporizador)
- Modify: `backend/Program.cs` (registro)
- Test: `backend/tests/TecnmInventario.Api.Tests/Integration/NotificationsSweepTests.cs`

**Interfaces:**
- Produces: `Task<int> NotificationsSweep.RunOnceAsync(DateTimeOffset now, CancellationToken ct)` (número de avisos creados).

Reglas y `dedupe_key`: `ticket.unassigned` (>4 h sin asignar, `ticket:{id}:unassigned`), `incident.unassigned` (>4 h, `incident:{id}:unassigned`), `maintenance.overdue` (`PROGRAMADO` y `scheduled_at < now`, `maintenance:{id}:overdue`), `warranty.expiring` (`ends_on` entre hoy y +30 días, `warranty:{id}:expiring`), `disposal.acta_pending` (baja de más de 7 días sin documento de tipo acta, `disposal:{id}:acta`). Limpieza: soft delete de avisos leídos con `read_at < now - 90 días`.

- [ ] **Step 1: Tests que fallan** — uno por regla (justo antes y justo después del umbral), `Dos_corridas_no_duplican` (Review Focus 3), `Limpieza_oculta_leidas_de_mas_de_90_dias_y_no_las_no_leidas`, `Error_en_una_regla_no_detiene_las_demas`.
- [ ] **Step 2:** `--filter "FullyQualifiedName~NotificationsSweepTests"` → FAIL. **Step 3:** Implementar (inserción con `ON CONFLICT DO NOTHING` sobre el índice único parcial; toque a los destinatarios con avisos nuevos). **Step 4:** → PASS.

### Task 8: Frontend — campana, panel, historial

**Files:**
- Modify: `frontend/package.json`/`package-lock.json` (`@microsoft/signalr`)
- Create: `frontend/src/shared/api/notifications.ts` (cliente HTTP con el `http.ts` existente), `frontend/src/shared/realtime/notificationsHub.ts` (conexión, reconexión automática + reinicio en `onclose`, desconexión al cerrar sesión, respaldo por consulta cada 30 s), `frontend/src/shared/realtime/notificationsLogic.ts` (agrupar por tipo, textos de grupo en español, decidir sonido), `frontend/src/shared/components/NotificationBell.vue`, `frontend/src/modules/notifications/NotificationsPage.vue` + ruta `/notificaciones`
- Modify: `frontend/src/app/layouts/MainLayout.vue` (campana en el encabezado), router
- Test: `frontend/src/shared/realtime/notificationsLogic.spec.ts`, `frontend/src/shared/realtime/notificationsHub.spec.ts`

Comportamiento: contador de no leídos; panel con grupos por tipo (título en español por tipo), marcar uno, marcar todo, "ver historial"; historial con filtro por tipo y paginación; sonido corto opcional apagado por defecto (preferencia en `localStorage`, clave `tecnm.notificaciones.sonido`); `aria-live="polite"` para el contador; respeta `prefers-reduced-motion`; nunca muestra el nombre técnico del tipo.

- [ ] **Step 1: Tests que fallan** — `agrupa_por_tipo_y_suma_no_leidos`, `titulo_de_grupo_nunca_es_el_tipo_tecnico`, `sonido_solo_si_preferencia_activa_y_subio_el_contador`, `respaldo_consulta_cada_30s_si_no_conecta` (Review Focus 5, con temporizador falso), `se_desconecta_al_cerrar_sesion`.
- [ ] **Step 2:** `npm test` (en `frontend/`) → FAIL.
- [ ] **Step 3:** Implementar siguiendo los componentes y estilos existentes.
- [ ] **Step 4:** `npm test` → PASS; `npm run build` y `npm run lint` sin errores.

### Task 9: Documentación y verificación en sandbox

**Files:**
- Modify: `backend/Modules/Notifications/specs/notifications.spec.md` (completo), `specs/notificaciones.design.md` (estado: implementado), `AGENTS.md` (módulo Notifications y permiso en la lista correspondiente), `docs/DESPLIEGUE.md` (nginx `/hubs/`, script `add-notifications.sql` en el orden de instalación)

- [ ] **Step 1:** Escribir la lista de verificación manual en el spec del módulo: un usuario por rol en sandbox, un evento de cada tipo, campana en vivo, corte de SignalR (detener el WebSocket en nginx) → respaldo por consulta, cierre de sesión.
- [ ] **Step 2:** Build completo `dotnet build backend/TecnmInventario.slnx` sin errores nuevos; pruebas unitarias `--filter "FullyQualifiedName!~Integration"` verdes; clases de integración de este plan, una por una, verdes; `npm run build` verde.
- [ ] **Step 3:** Entregar al usuario la lista para correrla en sandbox (no se toca producción).
