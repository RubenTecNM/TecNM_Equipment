# Spec — Notificaciones (avisos por usuario)

Diseño y decisiones: `specs/notificaciones.design.md`. Tabla y permiso: `scripts/add-notifications.sql`.

## Reglas
- La fila de `notifications` se guarda en la misma transacción que el cambio de negocio: si se revierte, no hay aviso.
- Después del commit sale por SignalR (`/api/hubs/notifications`, grupo `user:{id}`) solo `{ "unread": n }`. El navegador
  pide el contenido a la API. Si el hub falla, se registra en el log y la operación sigue.
- Servicios con `ITransactionRunner`: el toque va en `ITransactionHooks.OnCommit`. Servicios con transacción propia
  (regla 19): `AddAsync(..., ownTransaction: true)` y `NudgeAsync` después de su `CommitAsync`.
- Los destinatarios se calculan en `NotificationRecipients`. Nadie recibe aviso de su propia acción; nunca reciben la
  cuenta `system` ni las cuentas inactivas o borradas.
- El título se recorta a 160 caracteres y el cuerpo a 500.
- El enlace solo lleva a pantallas que la persona puede abrir: sin `assets.view`, `incidents.view` o
  `maintenance.view`, el aviso de ese equipo lleva a `/my-assets`.
- Cada quien ve y marca solo sus avisos; uno ajeno o inexistente da 404.

## Tipos y destinatarios
"Portador" es quien tiene la asignación activa del equipo.

| Tipo | Recibe |
|---|---|
| `ticket.created` | Quien tiene `tickets.manage`, salvo ADMIN |
| `ticket.assigned` | Asignado y solicitante |
| `ticket.commented` | Asignado y solicitante; si el comentario es interno, solo el asignado |
| `ticket.resolved`, `ticket.autoclosed` | Solicitante |
| `ticket.unassigned`, `incident.unassigned` (revisor, más de 4 h) | ADMIN |
| `incident.created`, `incident.status` (pasa a reparación) | Portador |
| `incident.assigned` | Asignado |
| `incident.resolved` | Portador y asignado |
| `maintenance.scheduled` | Responsable (`performed_by`) y portador |
| `maintenance.completed` | Portador |
| `maintenance.cancelled` | Responsable |
| `maintenance.overdue` (revisor) | Responsable; si no hay, ADMIN |
| `asset.assigned`, `asset.returned` | Portador nuevo / quien devuelve |
| `voucher.pending` (al asignar, al cambiar piezas o al generar el vale) | Resguardante |
| `voucher.signed` | Quien emitió el vale y el testigo |
| `inventory.differences` (al cerrar el conteo) | ADMIN, el total; cada persona que contó, solo las suyas |
| `user.imported`, `user.role_changed` | ADMIN |
| `warranty.expiring` (revisor, vence en 30 días o menos) | ADMIN |
| `disposal.acta_pending` (revisor, 7 días sin documento) | ADMIN |

Resolver un incidente al completar su mantenimiento (`resolveIncident`) solo manda `maintenance.completed`.

## Revisor
`NotificationsSweepService` corre al arrancar y cada hora. `dedupe_key` evita repetir un aviso. También da de baja
lógica los avisos leídos hace más de 90 días, hasta 200 por pasada, con su fila `DELETE` en `audit_log`.

## Endpoints
Todos piden `notifications.use` (los tres roles). Las escrituras exigen CSRF como el resto de la API; solo
`/api/hubs/notifications/negotiate` está exento, porque no escribe datos.

| Método y ruta | Respuesta |
|---|---|
| `GET /api/notifications?type=&unread=&pageNumber=&pageSize=` | Página de avisos, más recientes primero, y `groups` con los no leídos por tipo |
| `GET /api/notifications/unread-count` | `{ unread }` |
| `POST /api/notifications/{id}/read` | 204; 404 si es ajeno o no existe |
| `POST /api/notifications/read-all?type=` | `{ marked }` |

## Pruebas
- En memoria: `NotificationRecipientsTests`, `NotifierTests`.
- PostgreSQL real (requiere Docker): `Integration/NotificationsIntegrationTests`.

## Verificación manual en sandbox
- [ ] Una sesión por rol; el contador sube sin recargar al asignar un ticket y al asignar un equipo.
- [ ] Usuario general: los enlaces de sus avisos abren sin error de permisos.
- [ ] Con el WebSocket bloqueado en nginx, el contador se actualiza en 30 s.
- [ ] Al cerrar sesión se cierra la conexión del hub.
