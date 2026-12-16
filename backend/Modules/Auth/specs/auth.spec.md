# Spec — Autenticación y Autorización (Auth)

## Propósito

El inventario entra **solo por LoginControl** (login central TecNM): es un módulo receptor. No hay login por
contraseña, registro, login directo con Google/Microsoft, administración de usuarios ni de roles, ni permisos por
persona. Dentro, cada operación se autoriza por RBAC con permisos `modulo.accion` y **dos roles**.

## Endpoints

| Método | Ruta | Permiso | Descripción |
| --- | --- | --- | --- |
| `GET` | `/auth/remote-login?ticket=` / `?code=&state=` | público (límite de login) | Receptor de LoginControl (ver abajo); siempre redirige |
| `POST` | `/api/auth/refresh` | público (cookie `tecnm_rt`) | Rota el refresh token y renueva el JWT |
| `POST` | `/api/auth/logout` | público | Revoca el refresh token y borra cookies (idempotente) |
| `GET` | `/api/auth/me` | autenticado | Perfil y **permisos efectivos** del rol |

`/auth/remote-login` va fuera de `/api`: es la ruta fija que LoginControl resuelve sobre la URL base del sitio;
nginx y el proxy de Vite la mandan a la API en el mismo origen de la SPA. La pantalla `/login` solo explica que se
entra desde el panel de LoginControl y traduce los `?error=`.

## Roles

| Rol | Quién | Permisos |
| --- | --- | --- |
| `ADMIN` | Correo (googleEmail o microsoftEmail) **de un dominio de `Auth:AllowedEmailDomains`** en `Auth:AdminEmails` | Todos |
| `TECNICO` | Lo asigna un ADMIN desde la app (`PUT /api/users/{id}/role`, spec de Users) | Ver spec de Users |
| `USUARIO_GENERAL` | Cualquier otra cuenta (alumnos y maestros) | `tickets.create`, `locations.view`, `assistant.use`, `assistant.tickets.propose` |

- En **cada login** (`SyncRoleAsync`; igualdad exacta, minúsculas y sin espacios): correo en `Auth:AdminEmails` → ADMIN;
  era ADMIN y ya no está → `USUARIO_GENERAL`; TECNICO o USUARIO_GENERAL fuera de la lista → se respeta (no se pisa
  lo que asignó un ADMIN). Un correo de un dominio no permitido nunca da ADMIN. Cada cambio se audita.
- Sin `assets.view`, `USUARIO_GENERAL` ve solo "Mis equipos" (`GET /api/assets/mine`) y sus tickets.
- Matriz y migración de bases existentes: `scripts/add-tecnico-role.sql` (crea TECNICO) y `scripts/solo-logincontrol.sql`
  (matriz exacta de los tres roles; RESPONSABLE_AREA y roles creados a mano: baja lógica y su gente pasa a
  `USUARIO_GENERAL`; TECNICO se conserva; todo auditado y sin borrados salvo las excepciones documentadas en el script).

## Sesión por cookies

| Cookie | Contenido | Flags | Vida |
| --- | --- | --- | --- |
| `tecnm_at` | JWT de acceso (rol y sesión central) | HttpOnly, SameSite=Lax, Path=/api | `Jwt:ExpirationMinutes` (15) |
| `tecnm_rt` | Refresh opaco (en BD solo SHA-256) | HttpOnly, SameSite=Strict, Path=/api/auth | `Auth:RefreshTokenDays` (7) |
| `tecnm_csrf` | Token CSRF double-submit | legible por JS, SameSite=Strict | igual que refresh |

- `Secure` en todas salvo `Auth:CookieSecure=false` (solo Development sobre HTTP).
- JwtBearer lee el token de la cookie; el header `Authorization: Bearer` sigue valiendo (curl/tests).
- `CsrfMiddleware`: POST/PUT/PATCH/DELETE autenticados por cookie exigen `X-CSRF-Token` = cookie `tecnm_csrf` (403 si no).
- Rotación: cada refresh revoca el anterior (`replaced_by_id`). Reusar un token revocado fuera de 30 s de gracia revoca toda la familia.
- SPA y API en el mismo origen (proxy de Vite en desarrollo, reverse proxy en producción); sin CORS.

## LoginControl

Contrato: `specs/module-access.spec.md` y `module-integration.md` de RubenTecNM/TecNM_LoginControl.

- Configuración `Auth:LoginControl` (`BaseUrl`, `ModuleId`, `ApiKey`); `ApiKey` solo en user-secrets o
  variables (`LOGINCONTROL_*` en `database/.env.prod`). Vacío = deshabilitado → `/login?error=central_no_configurado`.
- En LoginControl se registra solo la URL base HTTPS del sitio; LoginControl llama a `<sitio>/auth/remote-login`.
- Paso 1 (`ticket`, 64 hex): genera `state` (32 bytes base64url), lo guarda en la cookie `tecnm_lc_state`
  (HttpOnly, Secure, SameSite=Lax, path `/auth/remote-login`, 2 min) y redirige a
  `{BaseUrl}/api/modules/authorize?ticket=&state=`. `Referrer-Policy: no-referrer` en ambos pasos.
- Paso 2 (`code` 64 hex + `state`): borra la cookie **antes** de canjear y compara en tiempo constante; sin
  coincidencia no canjea. Canje `POST {BaseUrl}/api/modules/exchange` con `Authorization: Bearer ApiKey` y
  `{moduleId, code}` (10 s). `403` (módulo deshabilitado o usuario sin acceso) → `/login?error=central_sin_acceso`;
  red, timeout o 5xx → `/login?error=central_no_disponible`; cualquier otro error (400/401/409) →
  `/login?error=central_fallido`, sin detalles.
- **Quién entra**: el acceso en LoginControl es *opt-out*: cualquier cuenta institucional de un dominio permitido
  entra salvo exclusión del superadmin (o módulo `adminOnly`). Por eso los porteros reales del inventario son
  `Auth:AllowedEmailDomains` (el correo debe ser de un dominio permitido, igualdad exacta; fuera de Development la
  API no arranca con LoginControl configurado y sin dominios) y `Auth:AdminEmails` (único camino a ADMIN).
- Vínculo: `user_external_logins` con `provider = 'logincontrol'` y `subject` = UUID de LoginControl. Sin vínculo,
  se liga **una vez** por correo si coincide con **exactamente un** usuario activo de un dominio permitido; si no
  existe, se **crea** (`auth_source='sso'`, sin contraseña, `username` = parte local del correo con sufijo de
  desempate). Correo ambiguo, dominio no permitido, cuenta inactiva o borrada, o cuenta ligada a otra identidad →
  `/login?error=central_sin_acceso` (misma respuesta que "sin cuenta"). Una carrera (23505) revierte y responde
  igual. Altas, vínculos y cambios de rol se auditan.
- Éxito: sesión propia (mismas cookies) con la sesión central (`user.id`, `session.id`, `session.expiresAt`) en el
  JWT y en `refresh_tokens` (`scripts/add-central-session.sql`); redirige a la raíz de la SPA.
- Arranque (fuera de Development, `SecurityStartupValidator`): con `BaseUrl` exige `https`, `ModuleId` y `ApiKey`.
  El cliente HTTP no sigue redirecciones. `Auth:LoginControl:DevStub` (solo Development) simula LoginControl.

## Alta previa por un administrador

Una persona puede darse de alta antes de su primer login (`POST /api/users/directory/{id}/import`, spec de Users). Crea la misma cuenta y vínculo que el alta automática (`CentralAccounts.CreateAsync`, compartido) ; en su primer login entra por el vínculo existente. El rol sigue la regla de cada login (arriba).

El simulador de desarrollo (`DevStub`) también responde `GET /api/modules/users*` (dos personas ficticias; exige `Authorization` y `X-Module-Id`).

## Validación de sesión central

- En las peticiones autenticadas la API consulta `POST {BaseUrl}/api/modules/validate-session` con
  `Authorization: Bearer ApiKey` y `{moduleId, userId, sessionId, expiresAt}`. `204` = vigente.
- `401`, `403` o `404` (rechazo explícito) → se deniega la petición y se revocan los refresh tokens de esa sesión
  central (cerrar sesión en LoginControl o excluir al usuario cierra también el inventario).
- LoginControl no disponible (error de red, timeout u otro estado: 5xx, 429…) → NO se revoca: la sesión se conserva
  hasta su vencimiento central (`cexp`, = `central_session_expires_at`) con un aviso en el log; ya vencida, se deniega
  sin revocar. Mientras LoginControl esté caído solo entra el administrador local con su contraseña (abajo).
- Un "vigente" (o "no disponible") se recuerda 60 s por `sessionId` (`CentralSessionValidator`): un cierre central
  tarda hasta 60 s y una caída no se consulta en cada petición.

## Código para la CLI

`POST /api/cli/codes` (solo ADMIN, `users.view`, sesión normal entrada por LoginControl): genera un código de 8 caracteres
(sin 0/O/1/I/L), vigente 5 minutos y de un solo uso. Se devuelve una vez; la tabla `cli_auth_codes`
(`scripts/add-cli-auth-codes.sql`) guarda solo su SHA-256, el usuario y `expires_at`/`used_at`; la generación se audita (INSERT)
sin el código. La CLI `tecnm` (en el servidor) lo canjea con un `UPDATE ... WHERE used_at IS NULL AND expires_at > now() ... RETURNING`
que exige usuario activo con rol ADMIN y audita el uso (UPDATE); rechazo genérico si falla. La SPA lo ofrece en Perfil.

## Administrador local con contraseña (respaldo)

`POST /api/auth/local-login` `{password}` abre la sesión de `admin:local`. No hay contraseña para ninguna otra cuenta.

- Se permite si LoginControl **no está configurado** o **no responde** (`LocalAdminAccess`: `GET {BaseUrl}`; red, 5 s de espera o
  5xx = no responde; se recuerda 30 s). Si responde → 400, y cada petición y refresh de una sesión local abierta → 401.
- `GET /api/auth/providers` añade `localAdmin`: la cuenta tiene contraseña y ahora se puede usar. Sin eso la pantalla no la ofrece.
- La contraseña (mínimo 12) se fija o quita en el servidor: `tecnm admin password [remove --yes]` (menú 8). En la base solo queda
  PBKDF2-SHA256 con sal, 600,000 vueltas. Cambiarla revoca los refresh; un JWT ya emitido dura hasta 15 minutos.
- 5 fallos desde una IP, o 20 en total, en 15 minutos → bloqueo, también con la contraseña correcta. Se cuentan en `audit_log`
  (`LocalLogin: failed`), uno a la vez. En Docker Desktop (Windows) todas las personas llegan con la misma IP, así que ahí 5 fallos
  de cualquiera bloquean a todas; el enlace de `tecnm` (opción E) sigue sirviendo mientras LoginControl no esté configurado.
- La sesión local, por contraseña o por enlace, dura 1 hora como máximo: renovar no la alarga.

## Administrador local por enlace (solo sin LoginControl)

`GET /api/auth/local-admin?code=` abre la sesión de la cuenta `admin:local` con un código de 64 hex, de un solo uso y 1 minuto, que
solo crea la CLI en el servidor (`tecnm` → Admin; inserta la cuenta la primera vez y el hash en `cli_auth_codes`). Se audita la
creación y el uso. Si `Auth:LoginControl` está configurado se rechaza el enlace (`local_bloqueado`), y también cada petición y cada
refresh de una sesión local abierta mientras LoginControl responda. Código inválido, usado o vencido → `local_vencido`.

## Entradas de prueba (solo desarrollo)

Con `Auth:LoginControl:DevStub=true` en Development, `GET /api/auth/providers` añade `devLogins`
(`Auth:LoginControl:DevAdminEmail`, que debe estar en `Auth:AdminEmails`, y `DevUserEmail`, de un dominio permitido y fuera de
`AdminEmails`); en cualquier otro caso es `null`. La pantalla de login muestra «Modo prueba — solo desarrollo» con un botón
por correo que abre `/api/modules/dev-launch?email=...` (recorrido completo ticket → authorize → code → exchange → sesión).
`SecurityStartupValidator` impide arrancar con `DevStub` fuera de Development.

## Reglas de negocio

- JWT simétrico: `Jwt:Secret`, `Jwt:Issuer`, `Jwt:Audience` en **user-secrets** (nunca en appsettings). `ClockSkew`
  de 1 minuto; claims no se mapean automáticamente (`MapInboundClaims = false`).
- `app_users.status` controla habilitación de cuenta (se cambia en la base de datos; no hay pantalla).
- Todo el API exige autenticación por defecto (`FallbackPolicy`); solo el receptor, `refresh` y `logout` son anónimos.
- Autorización por **políticas dinámicas** resueltas desde `permissions.code` (ej. `assets.view`), nunca por rol
  hardcodeado.

## Datos

- `app_users` (user_id, username, email, first_name, last_name, role_id, status, `auth_source`='sso', auditoría +
  soft-delete). `password_hash` (NULL salvo en `admin:local`, con `auth_source`='password'), `welcome_seen` y `user_permission_grants` quedan sin uso.
- `refresh_tokens` (con sesión central), `user_external_logins` (solo `logincontrol`)
- `roles` (ADMIN, TECNICO, USUARIO_GENERAL) ↔ `permissions` vía `role_permissions`
- `audit_log` registra acciones relevantes (inmutable)

## Criterios de aceptación

- [ ] Solo `/auth/remote-login` abre sesión (salvo `admin:local`); no existen registro ni login directo Google/Microsoft
- [x] Contraseña de `admin:local`: rechazada con LoginControl en línea, bloqueo tras 5 fallos, 1 hora, sobrevive a `tecnm update`
- [ ] Rol por `Auth:AdminEmails` en cada login (sube y baja, auditado); TECNICO asignado por un ADMIN se respeta
- [ ] Dominio fuera de `Auth:AllowedEmailDomains` → `central_sin_acceso`
- [ ] Sesión central revocada → la siguiente petición da 401 y se revocan los refresh tokens
- [x] Endpoint protegido sin token → 401; con token sin permiso → 403
- [x] Token en cookie HttpOnly; nunca en localStorage ni en el cuerpo de la respuesta
- [x] Refresh rotativo con detección de reutilización
- [x] CSRF double-submit en escrituras con cookie
- [x] `GET /me` con permisos efectivos; la UI filtra por permiso
- [ ] LoginControl probado con el módulo registrado en una instancia real

## Implementación

- Feature: `backend/Modules/Auth/` (`AuthService`: CentralLogin, Refresh, Logout, GetMe; `AuthSessionIssuer`)
- Cross-cutting: `Common/Security/{AuthCookieWriter,AuthOptions,CentralSession,SessionPrincipalValidator}`,
  `Common/Middleware/CsrfMiddleware`, `Common/Security/JwtTokenGenerator`,
  `Common/Authorization/PermissionPolicyProvider`, `Common/Authorization/RolePermissionService`
