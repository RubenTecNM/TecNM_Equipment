# Scripts de inicialización de base de datos

Ejecutar **en este orden** contra la base de datos (`database/docker-compose.yml`,
puerto 5433):

```bash
# 1. Esquema completo (raíz del repo)
psql "$DATABASE_URL" -f ../database.sql

# 2. Seeds y permisos
psql "$DATABASE_URL" -f seed-database.sql          # catálogos (tipos, estados, fabricantes, modelos, ubicaciones…)
psql "$DATABASE_URL" -f seed-permissions.sql       # catálogo de permisos RBAC (ADMIN: todos)
psql "$DATABASE_URL" -f seed-documents.sql         # tipos/registros de documentos
psql "$DATABASE_URL" -f add-procurement-permission.sql
psql "$DATABASE_URL" -f add-incidents-permissions.sql
psql "$DATABASE_URL" -f seed-users-view-permission.sql   # permiso users.view (selector de asignaciones, solo ADMIN)
psql "$DATABASE_URL" -f add-auth-sessions.sql      # refresh_tokens + user_external_logins (cookies HttpOnly, vínculo con LoginControl)
psql "$DATABASE_URL" -f add-logincontrol-provider.sql   # user_external_logins acepta provider logincontrol (login central TecNM)
psql "$DATABASE_URL" -f add-tickets.sql           # mesa de ayuda: tickets, comentarios, categorías, permisos tickets.*, adjuntos TICKET
# add-maintenance-fields.sql: OBSOLETO, no se ejecuta (lo sustituye add-maintenance-workflow.sql, más abajo)
psql "$DATABASE_URL" -f add-inventory-counts.sql        # levantamiento físico: columnas, motivo AJUSTE_INVENTARIO, permiso inventory.manage
psql "$DATABASE_URL" -f add-admin-permissions.sql       # history.view (solo ADMIN)
psql "$DATABASE_URL" -f add-user-permission-grants.sql  # tabla de permisos delegados (sin uso: solo-logincontrol.sql da de baja lo vigente)
psql "$DATABASE_URL" -f add-locations-view-permission.sql   # permiso locations.view (solo lectura de ubicaciones, todos los roles)
psql "$DATABASE_URL" -f add-assistant-permission.sql    # assistant.use (asistente IA, ADMIN y USUARIO_GENERAL)
psql "$DATABASE_URL" -f add-assistant-ticket-permission.sql   # assistant.tickets.propose (borrador de ticket por IA)
psql "$DATABASE_URL" -f deactivate-system-account.sql   # cuenta técnica "system" inactiva (no inicia sesión)
psql "$DATABASE_URL" -f add-app-users-lower-indexes.sql   # unicidad de username y email sin distinguir mayúsculas
psql "$DATABASE_URL" -f add-license-user-assignments.sql   # licencias asignadas a un equipo O a una persona (user_id, CHECK)
psql "$DATABASE_URL" -f add-maintenance-workflow.sql   # mantenimiento: estado, inicio, incidente, costo, cancelación, CHECK e índices
psql "$DATABASE_URL" -f add-maintenance-permissions.sql   # permisos maintenance.view y maintenance.delete (y asignaciones de maintenance.manage)
psql "$DATABASE_URL" -f add-sso-auth-source.sql   # alta automática por LoginControl: auth_source, welcome_seen, password_hash NULL en SSO
psql "$DATABASE_URL" -f add-central-session.sql   # refresh_tokens: sesión central de LoginControl (validate-session)
psql "$DATABASE_URL" -f add-cli-auth-codes.sql   # códigos de un solo uso para que un ADMIN abra la CLI tecnm
psql "$DATABASE_URL" -f add-mail-outbox.sql   # bandeja de salida de correo (avisos de tickets por SMTP, apagado por defecto)
psql "$DATABASE_URL" -f add-timeline-views-and-row-locks.sql   # vistas de línea de tiempo y funciones lock_asset_row / lock_software_license (la API no usa SQL directo)
psql "$DATABASE_URL" -f add-custody-vouchers.sql   # vales de resguardo (custody_vouchers) y documents.owner_type CUSTODY_VOUCHER
psql "$DATABASE_URL" -f normalize-3nf.sql   # 3FN: el modelo define tipo y fabricante del equipo; sin total/garantía en compras, sin act_document_path ni central_user_id
psql "$DATABASE_URL" -f add-audit-columns.sql   # auditoría completa (created/updated/deleted, is_active, version) en todas las tablas salvo audit_log
psql "$DATABASE_URL" -f add-assignments-permission.sql   # assignments.manage: asignar/devolver y vales de resguardo (ADMIN; TECNICO por la matriz de solo-logincontrol.sql)
psql "$DATABASE_URL" -f add-notifications.sql   # tabla notifications y permiso notifications.use (ADMIN, TECNICO, USUARIO_GENERAL)
psql "$DATABASE_URL" -f add-tecnico-role.sql   # rol TECNICO con permisos fijos; users.import y users.roles.assign (solo ADMIN)
psql "$DATABASE_URL" -f solo-logincontrol.sql   # SIEMPRE AL FINAL: solo LoginControl, roles ADMIN/USUARIO_GENERAL y su matriz exacta
psql "$DATABASE_URL" -f seed-locations-demo.sql  # OPCIONAL, solo desarrollo: árbol de ejemplo (Edificio B)
psql "$DATABASE_URL" -f seed-assistant-demo.sql  # OPCIONAL, solo desarrollo: fabricantes y modelos de ejemplo (asistente IA, carga masiva)
```

| Script | Contenido |
| --- | --- |
| `seed-database.sql` | Catálogos base (activos, ubicaciones, incidentes, mantenimiento, software, procurement) |
| `seed-permissions.sql` | Catálogo base de permisos `<modulo>.<accion>`; ADMIN recibe todos |
| `seed-documents.sql` | Datos de documentos / evidencias |
| `add-procurement-permission.sql` | Permiso de procurement |
| `add-incidents-permissions.sql` | Permisos de incidents |
| `seed-users-view-permission.sql` | Permiso `users.view` (GET /api/users, selector de usuarios para asignaciones), solo ADMIN |
| `add-auth-sessions.sql` | Tablas `refresh_tokens` (solo hash SHA-256, rotación por familia) y `user_external_logins` (vínculo por `subject`; hoy solo `logincontrol`) |
| `add-maintenance-fields.sql` | **OBSOLETO, no ejecutar en instalaciones nuevas.** Columnas `incident_id` y `cost numeric(12,2)` del mantenimiento anterior; lo sustituye `add-maintenance-workflow.sql`, que también corrige una BD donde ya se ejecutó (reutiliza la FK de `incident_id` y el CHECK de `cost`, amplía `cost` a `numeric(14,2)` y rellena el estado de las filas existentes). Se conserva solo como referencia |
| `add-inventory-counts.sql` | Levantamiento físico: `inventory_sessions.location_id`; en `inventory_records` ubicación esperada, revisión y ajuste de conciliación; motivo `AJUSTE_INVENTARIO`; permiso `inventory.manage` (ADMIN) |
| `add-admin-permissions.sql` | Permiso `history.view` (bitácora y línea de tiempo), solo ADMIN |
| `add-assistant-permission.sql` | Permiso `assistant.use` (asistente IA de solo lectura) para ADMIN y USUARIO_GENERAL; cada herramienta exige además su propio permiso |
| `add-assistant-ticket-permission.sql` | Permiso `assistant.tickets.propose` (herramienta `proponer_ticket`: borrador que el usuario confirma) para USUARIO_GENERAL (y ADMIN, que tiene todos) |
| `seed-assistant-demo.sql` | OPCIONAL, solo desarrollo: fabricantes y modelos de ejemplo para probar el asistente IA y la carga masiva |
| `add-locations-view-permission.sql` | Permiso `locations.view` (ver ubicaciones sin modificarlas) para ADMIN y USUARIO_GENERAL |
| `deactivate-system-account.sql` | Deja inactiva la cuenta técnica `system` (firma procesos automáticos; su hash no es bcrypt) |
| `add-logincontrol-provider.sql` | El CHECK de `user_external_logins.provider` acepta `logincontrol` (login central LoginControl; `subject` = UUID del usuario en LoginControl) |
| `add-tickets.sql` | Tablas `ticket_categories` (catálogo + seed), `tickets` y `ticket_comments`; permisos `tickets.create` (ADMIN, USUARIO_GENERAL) y `tickets.manage` (ADMIN); `documents.owner_type` acepta `TICKET` |
| `add-user-permission-grants.sql` | Tabla `user_permission_grants` (permisos extra por usuario). **Sin uso:** ya no se conceden; `solo-logincontrol.sql` da de baja lógica (auditada) las vigentes. Se conserva mientras la API la lea |
| `add-app-users-lower-indexes.sql` | Índices únicos `ux_app_users_username_lower` y `ux_app_users_email_lower` sobre `lower(...)` de `app_users`; no quita los UNIQUE existentes; falla (sin cambios) si ya hay duplicados por mayúsculas |
| `add-maintenance-workflow.sql` | Amplía `maintenance_records`: `status` (PROGRAMADO/EN_CURSO/COMPLETADO/CANCELADO), `started_at`, `incident_id`, `cost`, `status_before_id`/`status_after_id`, `cancelled_at`, `cancellation_reason`; CHECK `ck_maintenance_records_*`, índice único parcial de un solo EN_CURSO por activo e índice por estado y fecha. Rellena las filas antiguas solo la primera vez (un bloque `DO` atómico); no re-escribe estados al repetirlo. Sobre una BD donde ya corrió `add-maintenance-fields.sql`: no crea una segunda FK sobre `incident_id`, amplía `cost` a `numeric(14,2)` renombra su FK y su CHECK a `fk_maintenance_records_incident` y `ck_maintenance_records_cost` (los busca por columna) y crea `ix_maintenance_records_next` si falta (no toca `ix_maintenance_records_asset`) |
| `add-maintenance-permissions.sql` | Permisos `maintenance.view` y `maintenance.delete`; asegura `maintenance.manage`. Los tres, solo ADMIN |
| `seed-locations-demo.sql` | **Opcional, solo desarrollo:** árbol de ejemplo (Edificio B → Plantas → Laboratorios/Oficinas → Rack); idempotente por `code`, no toca ED-A ni PRUEBA-LAB |
| `add-central-session.sql` | `refresh_tokens.central_session_id`, `central_session_expires_at` (nulos fuera de LoginControl) e índice parcial por `central_session_id`: la API valida la sesión central con `POST /api/modules/validate-session` y revoca por sesión |
| `add-cli-auth-codes.sql` | Tabla `cli_auth_codes` (solo hash SHA-256 del código, `expires_at`, `used_at`): un ADMIN genera un código en su perfil y la CLI lo canjea una vez en 5 minutos (`ai keys …`) |
| `add-mail-outbox.sql` | Tabla `mail_outbox` (destinatario, asunto, cuerpo, `attempts`, `next_attempt_at`, `sent_at`, `last_error`) e índice parcial de pendientes: la API encola avisos de tickets y `MailOutboxSender` los manda por SMTP con reintentos. Sin uso mientras `Mail:Enabled=false` |
| `add-timeline-views-and-row-locks.sql` | Vistas `v_asset_timeline_refs` y `v_incident_timeline_refs` (líneas de tiempo sobre `audit_log`) y funciones `lock_asset_row` / `lock_software_license` (`SELECT ... FOR UPDATE`). Ya vienen en `database.sql`; este script las aplica a una BD existente. Correrlo antes de desplegar la API |
| `add-custody-vouchers.sql` | Tabla `custody_vouchers` (vale de resguardo por asignación: estado, método y canal de firma, PDF firmado en `documents` con su SHA-256; un solo vale vigente por asignación) y `documents.owner_type` acepta `CUSTODY_VOUCHER`. Va después de `add-tickets.sql` (que también lista ese tipo) |
| `normalize-3nf.sql` | Normalización a 3FN (`specs/normalizacion-3fn.design.md`): `assets` solo guarda `model_id` (obligatorio; tipo y fabricante salen de `models`, "Genérico" si no hay modelo; conserva lo que mostraba cada equipo), `models.asset_type_id` obligatorio y único por (fabricante, tipo, nombre); quita `acquisitions.total_amount` y la garantía de la compra (la copia a `asset_warranties`), `asset_disposals.act_document_path` y `refresh_tokens.central_user_id`. Idempotente; en transacción |
| `add-audit-columns.sql` | Auditoría completa en **todas** las tablas salvo `audit_log` (bitácora inmutable): `created_at`, `created_by`, `updated_at`, `updated_by`, `is_active`, `is_deleted`, `deleted_at`, `deleted_by` y `version`. Llama a `ensure_audit_columns()` de `database.sql` (sección 14): agrega lo que falte, rellena una sola vez lo existente (`created_by` desde `author_id`/`user_id`/la compra; `created_at` desde `assigned_at`/`linked_at`/la compra; `updated_at = created_at`; lo borrado nace con `is_active = false`) sin mover `version`, y aplica `touch_version`, `prevent_invalid_soft_delete` (borrar desactiva, restaurar reactiva) y `fill_created_by` a todas. Va después de los scripts que crean tablas. Idempotente |
| `add-assignments-permission.sql` | Permiso `assignments.manage` (asignar/devolver equipos, generar, firmar en persona y subir vales de resguardo). Lo da a ADMIN; TECNICO lo recibe en la matriz de `solo-logincontrol.sql` |
| `add-tecnico-role.sql` | Rol `TECNICO` (lo asigna un ADMIN con `PUT /api/users/{id}/role`; el login no lo pisa) y permisos nuevos solo ADMIN: `users.import` (alta previa y vinculación desde LoginControl) y `users.roles.assign` (asignar TECNICO o USUARIO_GENERAL). Solo INSERT ... ON CONFLICT DO NOTHING; reactiva el rol si estaba dado de baja. La matriz de TECNICO la deja exacta `solo-logincontrol.sql`. Antes de `solo-logincontrol.sql` |
| `add-notifications.sql` | Tabla `notifications` (avisos por usuario: `type`, `title`, `body`, `link`, entidad, `dedupe_key` único parcial por usuario, `read_at`) con sus índices y el permiso `notifications.use` para ADMIN, TECNICO y USUARIO_GENERAL. Llama a `ensure_audit_columns()`. Idempotente |
| `check-migracion-logincontrol.sql` | **Solo lectura, no es un paso de instalación** (por eso no va en el bloque de arriba): en una transacción READ ONLY dice qué le falta a una BD existente (columnas, tablas, vistas, funciones, rol TECNICO, permisos nuevos) y qué cambiaría `solo-logincontrol.sql` (cuentas que cambian de rol, bajas lógicas, contraseñas, filas sobrantes de `role_permissions`) |
| `solo-logincontrol.sql` | **Siempre el último de producción.** Solo LoginControl con permisos fijos por rol. Matriz exacta: ADMIN = todos; TECNICO = `tickets.create`, `tickets.manage`, `incidents.view`, `incidents.create`, `incidents.resolve`, `maintenance.view`, `maintenance.manage`, `assets.view`, `assignments.manage`, `components.manage`, `software.manage`, `history.view`, `locations.view`, `users.view`, `assistant.use`, `assistant.tickets.propose`, `notifications.use`; USUARIO_GENERAL = `tickets.create`, `locations.view`, `assistant.use`, `assistant.tickets.propose`, `notifications.use`. Sin borrados (regla 20): RESPONSABLE_AREA y roles creados a mano, delegaciones y `users.manage`/`users.register`/`roles.manage` se dan de baja lógica (firma la cuenta `system`) con fila DELETE en `audit_log`; los usuarios de esos roles pasan a USUARIO_GENERAL (UPDATE auditado); TECNICO se conserva. Excepciones documentadas: vaciar `password_hash` (toda cuenta queda `auth_source='sso'`, `welcome_seen=true`; auditado sin el hash) y quitar de `role_permissions` las filas de TECNICO/USUARIO_GENERAL fuera de la matriz (una fila DELETE por cada una). Los vínculos `microsoft`/`google` se conservan sin uso. La primera vez revoca los refresh tokens (re-login). Re-ejecutable: la segunda corrida no cambia ni audita nada. Reiniciar la API después (caché de permisos) |

El esquema autoritativo del sistema es `database.sql` en la raíz del repo.
