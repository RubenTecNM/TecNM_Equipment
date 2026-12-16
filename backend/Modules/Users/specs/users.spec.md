# Spec — Usuarios (Users)

## Propósito

Las cuentas se crean y actualizan solas al entrar por LoginControl (`backend/Modules/Auth/specs/auth.spec.md`). No hay
edición de cuentas, contraseñas ni permisos por persona. Queda el **selector** de usuarios para asignar (equipos,
licencias, tickets, incidentes, mantenimientos), el **alta previa** desde el directorio de LoginControl y la
**asignación del rol** TECNICO o USUARIO_GENERAL por un ADMIN (pantalla Usuarios).

## Modelo

`app_users`: user_id, username (único), email (único), first_name, last_name, role_id, status
(`activo`/`inactivo`/`suspendido`), `auth_source` (siempre `'sso'`), version, auditoría + soft-delete.
`password_hash` (siempre NULL), `welcome_seen` y la tabla `user_permission_grants` quedan sin uso
(`scripts/solo-logincontrol.sql`).

## Roles

| Rol | Quién | Permisos |
| --- | --- | --- |
| `ADMIN` | Correo de un dominio de `Auth:AllowedEmailDomains` que está en `Auth:AdminEmails` (se recalcula en cada login) | Todos (incluye `users.import` y `users.roles.assign`) |
| `TECNICO` | Lo asigna un ADMIN desde la app; el login lo respeta | `tickets.create`, `tickets.manage`, `incidents.view`, `incidents.create`, `incidents.resolve`, `maintenance.view`, `maintenance.manage`, `assets.view`, `assignments.manage`, `components.manage`, `software.manage`, `history.view`, `locations.view`, `users.view`, `assistant.use`, `assistant.tickets.propose`, `notifications.use` |
| `USUARIO_GENERAL` | Cualquier otra cuenta institucional (alumnos y maestros) | `tickets.create`, `locations.view`, `assistant.use`, `assistant.tickets.propose`, `notifications.use` |

Los permisos por rol son **fijos** (no hay pantalla de roles ni de permisos): `scripts/add-tecnico-role.sql` crea el rol
TECNICO y los permisos nuevos de ADMIN, y `scripts/solo-logincontrol.sql` (el último de `scripts/README.md`) deja la
matriz exacta de los tres roles (ADMIN = todos).

Rol en cada login por LoginControl (`AuthService.SyncRoleAsync`): correo (solo de un dominio permitido) en
`Auth:AdminEmails` → ADMIN; era ADMIN y ya no está → USUARIO_GENERAL; TECNICO o USUARIO_GENERAL fuera de la lista → se
respeta. Cada cambio se audita (`app_users`, UPDATE).

Tickets: con `tickets.manage` (ADMIN y TECNICO) se ven y gestionan todos; USUARIO_GENERAL ve y comenta solo los suyos.
Los selectores de técnico (tickets, incidentes, mantenimiento) son por permiso del rol: ADMIN y TECNICO activos.

## Endpoints

| Método | Ruta | Permiso | Descripción |
| --- | --- | --- | --- |
| `GET` | `/api/users?search=&permission=` | `users.view` (solo ADMIN) | Selector: solo activos, máx. 50; `permission` filtra a quien lo tiene (p. ej. `tickets.manage` para asignar) |
| `GET` | `/api/users/directory?q=` | `users.import` (solo ADMIN) | Busca personas en LoginControl (alta previa al primer login). `q` recortado, mínimo 3 caracteres (400). Con `@` busca por correo; sin espacios y con dígito, por matrícula; si no, por nombre completo (minúsculas, sin espacios). 404 de LoginControl = lista vacía. Solo personas con correo de `Auth:AllowedEmailDomains`. Responde `[{ centralUserId, fullName, email, enrollmentNumber?, career?, semester?, localUserId? }]`; `career` sale de `student.careerName` de LoginControl; `localUserId` = cuenta ya ligada o, sin vínculo, la activa con ese correo. LoginControl caído, timeout, 5xx, 401/403 o sin configurar = 503 "No se pudo consultar LoginControl. Inténtalo más tarde." |
| `POST` | `/api/users/directory/{centralUserId}/import` | `users.import` (solo ADMIN) | Alta explícita e idempotente de esa persona. Responde `{ userId, fullName, email, created }` |
| `GET` | `/api/users/accounts?search=&pageNumber=&pageSize=` | `users.roles.assign` (solo ADMIN) | Cuentas no borradas (sin la técnica `system`), paginadas y buscables por nombre, usuario o correo. Responde `PagedResult<{ userId, username, fullName, email, roleCode, status, version, canAssignRole }>`; `canAssignRole=false` en cuentas ADMIN y en la propia |
| `PUT` | `/api/users/{userId}/role` | `users.roles.assign` (solo ADMIN) | `{ role, expectedVersion }`; `role` solo `TECNICO` o `USUARIO_GENERAL` (400). Sobre una cuenta ADMIN o la propia: 400. Inexistente: 404; borrada: 400. Versión vieja: 409 (aunque el rol sea el mismo). Mismo rol con versión correcta: 200 sin escribir ni auditar. Cambio: una transacción, auditoría UPDATE `{Role, Version}` antes/después, y al confirmar se borra la caché de validación de sesión de esa cuenta (su JWT con el rol viejo da 401 y el refresh emite el nuevo). Responde `{ userId, roleCode, version }` |

## Reglas de negocio

- El usuario firma `created_by` / `updated_by` / `performed_by` en todo el sistema; por eso nunca se borra.
- Quién entra lo decide LoginControl (dominios permitidos y exclusiones); quién es ADMIN, `Auth:AdminEmails`.
- El alta previa por un administrador (directorio de LoginControl) está en "Alta previa desde LoginControl".

## Alta previa desde LoginControl

Un ADMIN (permiso `users.import`) puede buscar a una persona y darla de alta antes de su primer login para asignarle un activo.
El backend consulta la API de usuarios de LoginControl (servidor a servidor: `Authorization: Bearer <ApiKey>` y `X-Module-Id`,
mismas credenciales `Auth:LoginControl` del canje; cliente `LoginControlDirectoryClient`, timeout 5 s, `GET /api/modules/users/{id}`,
`/by-email`, `/by-enrollment/{matrícula}` y `/api/modules/users?fullName=`).

Importar (`POST /api/users/directory/{centralUserId}/import`), todo en una transacción con auditoría INSERT:

1. Si ya existe el vínculo `user_external_logins` (`logincontrol`, subject = id central): responde esa cuenta con `created=false`.
2. Si no, vuelve a pedir la persona a LoginControl por id (nunca se confía en el cliente): 404 = "La persona no existe en LoginControl.".
3. Sin correo de un dominio permitido: regla de negocio (400).
4. Cuenta local activa con ese correo: si ya tiene otro vínculo LoginControl o hay más de una candidata, regla de negocio (400); si no, se liga (`created=false`).
5. Si no hay cuenta: se crea igual que el alta automática del login (`CentralAccounts.CreateAsync`: `auth_source` `sso`, sin contraseña, `USUARIO_GENERAL`, activa) más su vínculo (`created=true`).

Una carrera con los índices únicos responde 409; al reintentar ya existe el vínculo. Después, un ADMIN puede asignarle TECNICO; ADMIN solo por `Auth:AdminEmails`.

## Implementación

- Módulo: `backend/Modules/Users/`
