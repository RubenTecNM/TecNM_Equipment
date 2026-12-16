# Módulo notifications (avisos)

Avisos propios de cada usuario: la campana del encabezado muestra los no leídos y el
panel los agrupa por tipo; esta pantalla es el historial completo con filtro y paginación.

## Rutas (`routes.ts`)

| Ruta | Página | Menú |
| --- | --- | --- |
| `/notificaciones` | `views/NotificationsPage.vue` — historial con filtro por tipo y paginación | — (se llega desde la campana) |

## Permisos

- `notifications.use` (ADMIN, TECNICO y USUARIO_GENERAL): ver y marcar las propias.
  El servidor solo devuelve los avisos del usuario de la sesión y responde 404 al marcar uno ajeno.

## Piezas compartidas

- `shared/api/notifications.ts`: cliente HTTP (`GET /api/notifications`, `unread-count`,
  `POST /{id}/read`, `POST /read-all`).
- `shared/realtime/notificationsLogic.ts`: lógica pura (agrupar por tipo, títulos en español,
  preferencia de sonido en `localStorage` con clave `tecnm.notificaciones.sonido`, apagado por omisión).
- `shared/realtime/notificationsHub.ts`: conexión SignalR al hub `/api/hubs/notifications` (solo recibe
  `{ unread }`); si no conecta, consulta `unread-count` cada 30 s; se detiene al cerrar sesión.
- `shared/realtime/notificationsStore.ts`: estado compartido de la campana (contador, sonido y una sola conexión aunque haya campana en móvil y escritorio).
- `shared/realtime/notificationAlerts.ts` y `shared/components/NotificationAlerts.vue`: avisos emergentes (abajo).
- `shared/components/NotificationBell.vue`: campana del encabezado (escritorio y móvil).

## Pantalla

- Campana: contador de no leídos con `aria-live="polite"`, panel con los no leídos agrupados por
  tipo (título en español, nunca el tipo técnico), marcar uno, marcar todo y enlace al historial.
- Abrir un aviso (campana, historial, recuadro o Windows) lo marca como leído.
- Recuadro dentro del sistema, bajo la campana: 8 s a la vista (se detiene con el ratón o el foco encima). Con la pantalla
  oculta no corre el tiempo. Lo que ya había al entrar no se anuncia; varios casi juntos salen en uno ("Tienes N avisos nuevos").
- Aviso de Windows: solo con el sistema abierto en una pestaña que no está a la vista. Cada persona lo activa en la campana
  (`tecnm.notificaciones.escritorio` en `localStorage`). Muestra solo el título, porque lo lee cualquiera frente a la pantalla.
  Exige HTTPS de confianza en ese equipo (o localhost); si no, el botón no aparece o el navegador lo bloquea.
- Historial: filtro por tipo, paginación de 20, marcar uno o todos; los avisos leídos se ven sin resaltado.
