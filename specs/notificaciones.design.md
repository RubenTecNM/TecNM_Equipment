# Notificaciones en tiempo real — diseño

Estado: aprobado por el usuario (2026-12-14; se prueba en sandbox antes de producción). Reemplaza el intento retirado de freebuff (guardado fuera del
repositorio): enviaba todo a todos, no conectaba y no persistía.

## Para qué

Que cada persona se entere a tiempo de lo que le toca hacer o de lo que le pasó a sus cosas, sin ruido.
Un aviso que no lleva a una acción o a una noticia propia no se manda.

## Quién recibe qué (decidido por el usuario)

| Rol | Recibe | No recibe |
|---|---|---|
| ADMIN | Incidentes sin asignar, tickets sin asignar, mantenimientos vencidos; compras/garantías por vencer, bajas pendientes de acta, diferencias en levantamientos; nuevos usuarios importados, cambios de rol. (Accesos denegados repetidos: bloque de monitoreo.) (Respaldos vencidos/fallidos, disco lleno, IA apagada: bloque de monitoreo, mismo canal.) | Cada comentario o cada ticket asignado a otro |
| TECNICO | Tickets asignados a él; tickets nuevos sin asignar solo si tiene `tickets.manage`; comentarios en sus tickets; incidentes asignados a él, resuelto/liberado; mantenimientos asignados a él, vencidos, cancelados; vales pendientes de firma donde participa; diferencias de su conteo | Tickets de otros técnicos, compras |
| USUARIO_GENERAL | Sus tickets (creado, asignado, comentado no interno, resuelto, cerrado automáticamente); equipos asignados a él (nuevo, devolución, cambio de piezas que pide firmar vale); incidentes de sus equipos (abierto, en reparación, resuelto); mantenimientos de sus equipos (programado, completado); vales pendientes de firma por él | Incidentes/mantenimientos de otros, administración |

Regla general: nadie recibe aviso de su propia acción. Los comentarios internos de ticket nunca avisan al solicitante.

### Adaptaciones aprobadas (el esquema no tiene estas relaciones)

1. "Mantenimiento asignado a él" = `maintenance_records.performed_by` mientras el mantenimiento está programado.
2. "Conteos asignados" no existe: se avisa de diferencias a quien contó (`inventory_records.checked_by`); el aviso de conteo asignado queda para cuando exista esa asignación.
3. "Equipos que atiende" un técnico = incidentes con `assigned_to` = él.

## Enfoque elegido

Opción A (aprobada): **tabla `notifications` como fuente de verdad + SignalR solo como "toque"** + respaldo
por consulta periódica. Dependencia nueva aprobada: `@microsoft/signalr` (frontend). El servidor usa SignalR
del framework compartido (sin NuGet nuevo).

Descartadas: B (solo consultar cada 30 s: sin dependencia pero con retraso; queda como respaldo de A) y
C (SSE: sin dependencia, pero el usuario pidió SignalR y nginx necesita ajustes parecidos).

## Cómo funciona

1. **Crear el aviso dentro de la misma transacción** que el cambio de negocio: `INotifier.Add(userIds, type,
   title, body, link, entity)` inserta filas en `notifications` usando el mismo `DbContext`. Si la transacción
   se revierte, el aviso desaparece con ella (no hay avisos fantasma).
2. **Destinatarios en el servidor**, con las reglas de la tabla de arriba, en un solo lugar
   (`NotificationRecipients`), nunca desde el cliente. Se excluye al actor.
3. **Toque en vivo después del commit**: `ITransactionHooks.OnCommit` manda por SignalR al grupo `user:{id}`
   de cada destinatario solo `{ unread: n }`. Ningún dato viaja por el canal; el navegador pide la lista a
   la API con su sesión y permisos de siempre. Errores del toque se registran en log y nunca rompen la operación.
4. **Grupos asignados por el servidor** en `OnConnectedAsync` (`user:{id}`); el hub no expone métodos para
   unirse a grupos. `[Authorize]` con la cookie de sesión existente.
5. **Revisor periódico** (`BackgroundService`, como `TicketAutoCloseService`, cada hora) para avisos por
   tiempo: tickets/incidentes sin asignar más de N horas, mantenimientos vencidos, garantías/compras por
   vencer, bajas pendientes de acta. Usa una clave de deduplicación (`dedupe_key`) para no repetir el mismo
   aviso cada hora.
6. **Respaldo**: si SignalR no conecta, el frontend consulta `GET /api/notifications/unread-count` cada 30 s.

### Tabla

`notifications`: `notification_id`, `user_id` (destinatario), `type` (p. ej. `ticket.assigned`), `title`,
`body`, `link` (ruta del frontend), `entity_type`, `entity_id`, `dedupe_key` (único por usuario cuando no es
nulo), `read_at`, más los 9 campos de auditoría de `ensure_audit_columns()`. Índice `(user_id, read_at)`.
Script de migración en `scripts/` + entrada en `PostgresTestSupport.cs` + entidad mapeada (database-first).
Retención: se ocultan leídas de más de 90 días (soft delete por el revisor periódico).

### API

- `GET /api/notifications?type=&unread=&page=` — historial propio, agrupable por tipo.
- `GET /api/notifications/unread-count`
- `POST /api/notifications/{id}/read`, `POST /api/notifications/read-all` (con CSRF como el resto).
- Hub `/api/hubs/notifications`.

### Infraestructura (lo que rompió el intento anterior)

- CSRF: el `negotiate` del hub va exento por ruta (`/api/hubs/notifications/negotiate`) — el hub no escribe datos.
- CORS: permitir los headers que manda el cliente de SignalR.
- nginx: `Upgrade`/`Connection` para WebSocket en `/api/hubs/`; Vite: proxy de `/api` con `ws: true`.
- Sesión: `CloseOnAuthenticationExpiration` y revalidación al reconectar (regla 21).

### Frontend

Campana en el encabezado con contador; panel con avisos agrupados por tipo, marcar leído, "marcar todo";
página de historial con filtro por tipo. Sonido corto opcional (apagado por defecto, preferencia del
usuario guardada en el navegador), `aria-live="polite"`, respeta `prefers-reduced-motion`. Textos en español
(nunca el nombre técnico del evento). Reconexión automática y reinicio tras perder la conexión; se desconecta
al cerrar sesión.

## Pruebas

- Unitarias: reglas de destinatarios por rol y evento (cada fila de la tabla de arriba), exclusión del actor,
  comentario interno.
- Integración con PostgreSQL real (Testcontainers, uno por clase): el aviso se guarda en la misma transacción
  y desaparece con un rollback; deduplicación del revisor; un USUARIO_GENERAL no puede leer avisos ajenos.
- Hub: un cliente solo recibe el toque de su propio grupo.

## Decisiones del constructor (marcadas como tales; el usuario puede corregirlas)

1. **Toque en servicios con transacción propia** (Incidents, Maintenance: `BeginTransactionAsync` por regla 19):
   la fila se escribe en su transacción y el servicio llama `INotifier.NudgeAsync(userIds)` justo después de su
   propio `CommitAsync`. En servicios con `TransactionRunner.RunAsync` se usa `ITransactionHooks.OnCommit`.
   No se refactoriza la regla 19.
2. **Mantenimiento vencido** = `status = PROGRAMADO` y `scheduled_at < now()`. Avisa a `performed_by` si existe;
   si es nulo, a ADMIN. Al crear/programar con `performed_by`, esa persona recibe "mantenimiento asignado".
3. **Compras por vencer** se lee como garantías por vencer (`asset_warranties.ends_on` en los próximos 30 días);
   `acquisitions` no tiene vencimiento.
4. **Diferencias en levantamientos**: un aviso al cerrar la sesión de levantamiento (resumen con el número de
   diferencias) a ADMIN, y a cada `checked_by` con las suyas.
5. **Cambio de piezas que pide firmar vale**: el disparador es la emisión del vale nuevo (queda cubierto por
   "vale pendiente de firma" al asignatario).
6. **Participante de un vale** (TECNICO) = quien lo emitió (`created_by`) o el testigo (`witnessed_by`): recibe
   "vale firmado". El asignatario recibe "vale pendiente de firma". ADMIN no recibe avisos de vales.
7. **Permiso**: nuevo `notifications.use` concedido a ADMIN, TECNICO y USUARIO_GENERAL por script (regla 21:
   toda ruta con política; prueba 403 sin el permiso). Cada usuario solo ve y marca sus propias filas.
8. **Sin actor en procesos de fondo**: "excluir al actor" aplica solo a acciones de usuario; la cuenta `system`
   nunca es destinatario ni actor.
9. **`tickets.manage`**: los destinatarios se calculan con los permisos reales del rol en `role_permissions`
   (nunca roles fijos en código).
10. **Una sola instancia** de la API: sin backplane de SignalR. nginx recibe un bloque `location /api/hubs/` nuevo
    con WebSocket.
11. **Bajas pendientes de acta** (usuario: opción a) = baja sin documento de tipo acta subido 7 días después de
    registrarse; aviso a ADMIN, deduplicado por baja.
12. **Accesos denegados repetidos** (usuario: opción b) se mueve al bloque de monitoreo; no va en este diseño.

## Fuera de alcance

Correo/push al celular, avisos de sistema (bloque de monitoreo, usará este canal), preferencias por tipo de aviso.

## Lo que decide quien construye

Textos exactos, umbral N de "sin asignar" (propuesta: 4 h hábiles → 4 h), orden de implementación por módulo.
