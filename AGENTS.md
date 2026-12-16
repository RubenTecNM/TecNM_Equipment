# AGENTS.md — Sistema de inventario de activos tecnológicos (TecNM)

## Proyecto
Sistema web para gestionar el ciclo de vida de activos tecnológicos (alta, ubicación, asignación,
movimientos, incidentes, mantenimiento, baja formal, auditoría). Idioma de trabajo: español.

## Stack
- Backend: C#, .NET 10, ASP.NET Core Web API, EF Core Database-First, FluentValidation (sin Mediator: Controller -> Service).
  Archivos: ClosedXML (Excel), QuestPDF (PDF, licencia Community: `QuestPDF.Settings.License` en Program.cs), QRCoder (QR).
- BD: PostgreSQL 18 en Docker (contenedor tecnm_inventario_db, puerto 5433, base tecnm_inventario,
  usuario tecnm_dev, esquema `inventario`). Credenciales en database/.env (no imprimir ni commitear).
- Frontend: Vue 3 (`<script setup lang="ts">`), TypeScript, Vite, Tailwind v4, vue-router. Gestor de paquetes: **npm**.
  Rutas descentralizadas (`modules/<modulo>/routes.ts`, menú en `meta.nav`) y spec por slice (`modules/<modulo>/README.md`).
- Seguridad: JWT (solo el rol va en el token) + permisos por rol resueltos en servidor.

## Estructura real del repo
- backend/Common (Audit, Authorization, Behaviors, Deletion, Domain, Errors, Middleware, Pagination, Security, Storage)
- backend/Core (Contracts, Entities, Entities/Extensions), backend/Data (DbContext)
- backend/Modules/<Modulo>/ -> <Modulo>Controller + <Modulo>Service + <Modulo>DTOs + <Modulo>Validators + specs/ (guía: backend/AGENTS.md)
- frontend/src/{app,modules,shared}; cada módulo en frontend/src/modules/<modulo>/
- scripts/ = SQL de seeds y permisos (idempotentes). database.sql (raíz) = esquema autoritativo.
- Leer BACKEND_ARCHITECTURE.md, FRONTEND_ARCHITECTURE.md, las specs (`backend/Modules/<Modulo>/specs/`, transversales en `specs/`) y plans/ antes de proponer cambios.
- Para `backend/`, leer también [backend/AGENTS.md](backend/AGENTS.md). Para `frontend/`, leer también [frontend/AGENTS.md](frontend/AGENTS.md).
- Al preparar specs, verificar si la skill `grilling` está disponible y priorizarla cuando falten decisiones de producto, reglas de negocio o contratos: investigar primero los hechos y preguntar solo lo pendiente. Omitirla si el cambio es simple y claro; si falta, informarlo, indicar la instalación de [CONTRIBUTING.md](CONTRIBUTING.md#skill-grilling) y aclarar igual las decisiones con el usuario.
- Flujo de trabajo (ODD + SDD, verificación por alcance): CONTRIBUTING.md. Trabajo extenso: odd/tasks/<trabajo>.md.
- Solución: backend/TecnmInventario.slnx. API: backend/TecnmInventario.Api.csproj. Tests: backend/tests/TecnmInventario.Api.Tests. Utilidad: backend/tools/PasswordHasher.

## Reglas obligatorias
1. Propón el diseño y espera mi aprobación antes de escribir código de negocio nuevo.
2. NO hagas `git commit` ni `git push` sin que yo lo autorice explícitamente.
3. Controllers delgados: solo traducen HTTP y llaman a services (el de su módulo y, si hace falta, el de otro módulo); sin lógica de negocio. Nunca expongas entidades EF; usa DTOs de Response.
4. Toda escritura de negocio + IAuditLogService.LogAsync va en UNA transacción explícita
   (BeginTransactionAsync/CommitAsync). audit_log solo acepta action INSERT, UPDATE o DELETE.
5. Reglas de negocio violadas -> BusinessRuleViolationException (400). Sin textos mágicos:
   usa AssetStatusCodes / IncidentStatusCodes (Common/Domain).
6. Concurrencia optimista con `Version` (409 en conflicto). Borrados con ISoftDeleteAuditor.
7. Permisos nuevos: script idempotente en scripts/ (ON CONFLICT DO NOTHING) y registrarlo en scripts/README.md.
8. No toques archivos generados del DbContext sin un script que verifique que el marcador aparece exactamente una vez.
9. Nombres de tablas, columnas, entidades y DbSet se leen del código o de database.sql; no se adivinan.
10. No agregues librerías nuevas (frontend o backend) sin proponerlo y que yo apruebe.
11. Tras cada cambio de backend: borrar bin/obj, `dotnet restore`, `dotnet build`, reiniciar la API
    (`pkill -f TecnmInventario.Api` y `dotnet run`; puerto 5112). Frontend: `npm run build` y `npm run lint`.
12. Verifica con evidencia (curl/psql, estado final del activo y filas de audit_log), no con resúmenes.
13. **Toda escritura de negocio nueva va dentro de `ITransactionRunner.RunAsync` y llama
    `IAuditLogService.LogAsync` con snapshot antes/después; `action` solo INSERT/UPDATE/DELETE.**
    El `TransactionRunner` abre y confirma/revierte la transacción; el service no la abre. Cada método público
    del service empieza con `IValidationRunner.ValidateAsync`.
14. **Los hooks de `ITransactionHooks` solo funcionan cuando `TransactionRunner` es el dueño de la
    transacción: un método de service que abre su propia transacción NO puede usar hooks** (no se ejecutarán).
15. **Un UPDATE sin cambios reales (con `ExpectedVersion` correcta) no escribe en `audit_log`;
    con `ExpectedVersion` vieja devuelve 409**, aunque los datos enviados sean idénticos.
16. **Los snapshots de auditoría son proyecciones explícitas; nunca incluyen secretos**
    (`password_hash`, tokens, claves de licencia).
17. **Build y test siempre con `backend/TecnmInventario.slnx`.**
19. **Todo método de service que cambie el estado de un activo en función de otras filas (incidentes, asignaciones)
    debe abrir su transacción, tomar `AssetRowLock.LockAsync` sobre el activo PRIMERO, recargar el activo,
    comparar `ExpectedVersion` con la versión fresca y solo entonces contar, decidir y mutar.
    El activo es siempre el primer lock. Es una excepción deliberada a la regla 13: estos métodos
    gestionan su propia transacción y no usan `ITransactionRunner`.**

## Seguridad del repositorio
18. **Nunca commitear secretos, archivos `.env`, rutas absolutas ni datos personales.**
    - Los secretos van por user-secrets (desarrollo) o variables de entorno (CI/producción);
      jamás en `appsettings*.json`, código, tests, documentación ni scripts.
    - La configuración de almacenamiento usa rutas relativas al ContentRoot (nunca `/home/<usuario>/...`).
    - Los datos de prueba deben ser ficticios (`@test.local`, `@example.com`); nada de correos,
      nombres, RFC/CURP o datos institucionales reales.
    - gitleaks corre en el hook `pre-commit` (`.githooks/pre-commit`, activarlo con
      `git config core.hooksPath .githooks`) y en CI (`.github/workflows/security.yml`).
      Si gitleaks local no está instalado, el CI es el control que bloquea.
    - Antes de publicar cambios: `git ls-files` no debe contener `.env` ni rutas absolutas.
20. **Borrado lógico (soft delete):**
    - Nada se borra físicamente. `is_deleted` significa "registro creado por error" y es reversible. La baja de un equipo es el estado `DADO_DE_BAJA`, nunca `is_deleted`.
    - Toda entidad con `IsDeleted` recibe por convención el filtro con nombre `"SoftDelete"` (`TecnmInventarioDbContext.Custom.cs`). Las únicas excepciones están en `SoftDeleteExemptCatalogs` (catálogos) y `SoftDeleteExemptSecurity` (`Role`), cada una justificada en el código. `SoftDeletePendingPhase` debe permanecer vacía.
    - El historial siempre se ve: sus consultas usan `IgnoreQueryFilters(["SoftDelete"])` y, si la raíz tiene `is_deleted`, un `Where(!raiz.IsDeleted)` explícito. Única excepción deliberada (y comentada): comprobar la existencia de un activo para consultar su historial.
    - Los listados operativos y los combos ocultan lo borrado; los validadores rechazan elegir un registro borrado.
    - Toda FK requerida hacia un principal con filtro debe estar en la lista aprobada de `Guardian_RelacionesRequeridasHaciaPrincipalesConSoftDelete`. Añadir una exige revisar sus consultas: con filtro, el INNER JOIN oculta filas completas.
    - Borrar algo referenciado por cualquier fila, en cualquier estado → `ReferenceInUseException` (409). Operar sobre algo cuyo activo está borrado → `BusinessRuleViolationException` (400). Ningún service responde 404 ni 500 por una navegación filtrada.
    - El código de seguridad (roles, permisos, sesiones) filtra `IsDeleted` de forma explícita además del filtro global.
    - Excepciones documentadas (únicas): `refresh_tokens` (regla 21, sesiones); en `scripts/solo-logincontrol.sql`, vaciar `password_hash` (credenciales, no historial; auditado sin el hash) y quitar de `role_permissions` (tabla puente sin `is_deleted`) las filas de TECNICO/USUARIO_GENERAL fuera de la matriz fija, cada una con su fila DELETE en `audit_log`. Todo lo demás de ese script son bajas lógicas auditadas (firma la cuenta `system`).
    - Deuda conocida: ventana de carrera entre la comprobación "en uso" y el borrado; la reactivación de bajas se diseñará con el módulo AssetDisposal.
21. **Seguridad (Lote 5):**
    - Acceso: solo por LoginControl (excepción: `admin:local` desde `tecnm` → Admin, solo desde el servidor con un enlace de un solo uso de 1 minuto; la API la bloquea —enlace, sesiones y refresh— en cuanto LoginControl está configurado y responde; con contraseña, abajo) (`GET /auth/remote-login`, backend/Modules/Auth/specs/auth.spec.md); no hay registro, Microsoft ni Google. La única contraseña es la de `admin:local` (`tecnm admin password`, `POST /api/auth/local-login`): solo entra sin LoginControl configurado o mientras no responde (red, timeout, 5xx; se recuerda 30 s), 5 fallos por IP o 20 en total bloquean 15 min (contados en `audit_log`), sesión de 1 hora como máximo; `solo-logincontrol.sql` la conserva. Límite por IP (`auth-login`, `auth-refresh`) en `Security:RateLimiting`. En cada login (`SyncRoleAsync`): correo de un dominio de `Auth:AllowedEmailDomains` en `Auth:AdminEmails` (variable `ADMIN_EMAILS`, lista separada por comas) → ADMIN; era ADMIN y ya no está → USUARIO_GENERAL; TECNICO o USUARIO_GENERAL se respetan. La sesión central se valida en cada petición (caché 60 s): solo un 401/403/404 de LoginControl la revoca; si no responde (red, timeout, 5xx, 429) la sesión sigue hasta su vencimiento central, con aviso en el log. La cuenta de emergencia es `admin:local` con contraseña.
    - Sesión: las cookies se escriben DESPUÉS de `SaveChanges`/`Commit` (`IAuthSessionIssuer.WriteCookies`). El CSRF solo se omite con `Bearer` y sin cookies de sesión. `OnTokenValidated` revalida estado, borrado y rol en cada petición (caché `Security:SessionValidation:CacheSeconds`, 30 s). Gracia de reúso del refresh: `Auth:RefreshReuseGraceSeconds` (5 s).
    - Permisos: toda ruta usa `[Authorize(Policy = "<permiso>")]`, nunca `Roles = "..."`. Tres roles con permisos FIJOS en BD, sin pantalla para editarlos (`scripts/add-tecnico-role.sql` y `scripts/solo-logincontrol.sql`, matriz en backend/Modules/Users/specs/users.spec.md): ADMIN (todos), TECNICO (tickets, incidentes y mantenimientos sin borrar; asignar/devolver equipos y vales de resguardo; consulta de activos, componentes, software, historial y ubicaciones) y USUARIO_GENERAL (tickets.create, locations.view, assistant.use, assistant.tickets.propose, notifications.use). El ADMIN asigna TECNICO o USUARIO_GENERAL (`PUT /api/users/{id}/role`, `users.roles.assign`), nunca ADMIN, ni a una cuenta ADMIN ni a sí mismo. Todo endpoint nuevo de escritura necesita su permiso (script idempotente, regla 7) y un test de 403. La caché de permisos por rol dura 5 min: un cambio por SQL exige reiniciar la API.
    - Storage: la ruta se resuelve con raíz + separador y sin enlaces simbólicos (`LocalDiskFileStorageService.ResolveSafePath`). El tipo sale de los magic bytes (PDF, JPEG, PNG), nunca de la extensión ni del Content-Type. En disco el nombre es GUID + extensión detectada; el nombre del cliente se sanitiza (`DocumentFileNames`), también al descargar. Nada se borra físicamente (solo se compensa un Upload cuya transacción falló). Archivo ausente → 404; subida mayor que 5 MB + 64 KB → 413.
    - Errores: todo 403 lleva el texto fijo "No tienes permiso para realizar esta acción." (el detalle va solo al log). Un P0001 solo sale tal cual si su texto exacto está en `FunctionalRaiseMessages`; si no, "La operación no cumple las reglas del sistema." y el original va al log.
    - La autorización de documentos es por `OwnerType`, no por objeto, y es INTENCIONAL (`DocumentAuthorizationMap`): quien tiene el permiso de un tipo accede a cualquier documento de ese tipo.
    - Despliegue: `docs/DESPLIEGUE.md`. Pendientes de la SPA: `docs/FRONTEND-PENDIENTES-SEGURIDAD.md`.
    - `refresh_tokens` se borra físicamente (`RefreshTokenCleanupService`, familias vencidas hace más de 30 días); es una de las excepciones documentadas de la regla 20 y es intencional (sesiones, no datos de negocio).

## Máquina de estados del activo
DISPONIBLE, ASIGNADO, EN_MANTENIMIENTO, CON_FALLA, DADO_DE_BAJA (terminal).
- Mover: solo DISPONIBLE o ASIGNADO. Asignar: solo DISPONIBLE y sin asignación activa.
- Devolver asignación: activo -> DISPONIBLE, salvo que tenga incidentes abiertos.
- Incidente nuevo -> CON_FALLA; EN_REPARACION -> EN_MANTENIMIENTO; al resolver el último abierto -> DISPONIBLE
  (o ASIGNADO si hay asignación vigente). Respetar AssetStatusTransitions.

## Skills
- Disponibles (globales, en ~/.claude/skills): frontend-design, ponytail, ui-ux-pro-max.
- Para pantallas del frontend usa frontend-design y ui-ux-pro-max.
- Antes de usar una skill, lee su SKILL.md y dime en una línea qué hace.

## Cómo reportar
Al terminar cada bloque entrega un informe: qué se hizo, archivos modificados, salida de build/tests,
evidencia SQL, y "Hecho / Pendiente / Riesgos".

## Estructura objetivo (obligatoria, no reorganizar por cuenta propia)
- Backend plano en backend/: Common/, Core/{Contracts,Entities}, Data/, Modules/<Modulo>/, Properties/, tests/, tools/, Program.cs.
- Cada controller vive dentro de su módulo (Modules/<Modulo>/<Modulo>Controller.cs); no existe carpeta Controllers/ global.
- Cada módulo: Modules/<Modulo>/{<Modulo>Controller, <Modulo>Service, <Modulo>DTOs, <Modulo>Validators, specs/}; los records Command/Query/Response viven en `<Modulo>DTOs.cs`. No usar Services genéricos ni Mediator.
- Frontend: frontend/src/app (layouts, router, App.vue, main.ts), frontend/src/modules/<modulo>/ (routes.ts, pages, components, api, types, README.md),
  frontend/src/shared (api, assets, components, hooks, styles, utils). Tailwind v4 sin tailwind.config.js.
- Raíz del repo: backend/, frontend/, database/ (docker-compose), scripts/ (SQL), specs/ (transversales; las de módulo van en backend/Modules/<Modulo>/specs/), plans/, database.sql,
  DIAGRAMA_ER.md, BACKEND_ARCHITECTURE.md, FRONTEND_ARCHITECTURE.md, README.md, AGENTS.md, CONTRIBUTING.md,
  odd/ (seguimiento ODD del template TecNM), .obsidian/.
- No crear carpetas de herramientas de agentes en la raíz ni versionarlas.

## Deuda técnica

- Despliegue (specs/deployment.spec.md): `database/docker-compose.prod.yml`, nginx HTTPS en 6010 (pantallas) y 6011 (proxy a la API); api y db sin puertos. CLI `tecnm` en backend/tools/TecnmCli (instalar con `--admin-emails` y `--domains`, actualizar, respaldos programados por plan en `backend/tools/TecnmCli/Backups/` — puntos verificables con almacén por SHA-256, segundo destino, retención, verificación y prueba de restauración; tarea horaria `backup run --scheduled`, plan en `database/respaldos.json` (no se versiona), panel en el menú P y `tecnm backup plan|init|sync|verify|test-restore|pin` (specs/respaldos-programados.design.md); respaldo continuo, apagado por omisión: `tecnm backup continuo on|off|run`, `tecnm restore --hasta "AAAA-MM-DD HH:MM" --yes`, `backup reconstruir`, WAL por `database/archivar-wal.sh` (specs/respaldos-continuos.design.md), `tecnm admin` = correos ADMIN y dominios, certificado con CA propia, sandbox con el simulador de LoginControl): menú (`tecnm`/`tecnm menu`) y modo directo con `--json`, `--yes` y códigos de salida 0-4 sobre la misma lógica; las acciones de administrador (`ai keys …`) piden un código de un solo uso (`POST /api/cli/codes`, Perfil → Generar código para la CLI, `--code-stdin`); instaladores `database/instalar.ps1` (Windows) y `database/instalar.sh` (Linux) que lo compilan en contenedor y lo dejan en el PATH. instalar.sh probado en Ubuntu 24.04 en contenedor aislado (2026-12-15); falta un servidor físico. `database/.env.prod`, `database/respaldos.json`, `database/certs/` y `database/backups/` de prueba (localhost) no se versionan. `database.sql` ya se puede re-ejecutar (los triggers dinámicos ignoran vistas).
- Tests de integración con PostgreSQL real vía Testcontainers (`Category=Integration`); la suite rápida
  sigue en InMemory (`--filter "Category!=Integration"`). Sin Docker se omiten salvo
  `REQUIRE_DOCKER_TESTS=1`, que los convierte en fallo.
  Los tests `Eval`/`EvalEngine` requieren API viva, modelo IA y variables `TECNM_EVAL_*` (sin ellos se omiten); la regla
  "0 omitidos" se mide con `--filter "Category!=Eval&Category!=EvalEngine"`.
- Cuenta técnica `system`: inactiva (scripts/deactivate-system-account.sql); firma el cierre automático de tickets, nadie inicia sesión con ella.
- Datos de prueba en la BD de desarrollo: ubicación PRUEBA-LAB id 4 y activos 3 a 7 (desactivar, no borrar: audit_log los referencia). Las cuentas se crean solas al entrar por LoginControl (en desarrollo, con el simulador: `tecnm sandbox urls`); no hay usuarios con contraseña ni seeds de usuarios.
- Sesión: límites de login y refresh por IP (`Security:RateLimiting`; 429; detrás de nginx usa la IP real vía `ForwardedHeaders:KnownNetworks`). Limpieza diaria de familias de `refresh_tokens` vencidas hace más de 30 días (`RefreshTokenCleanupService`). Perfil propio en `/profile` (`/api/auth/profile`, solo lectura; el ADMIN genera ahí el código de la CLI).
- USUARIO_GENERAL solo ve lo suyo: sin `assets.view` ni `incidents.create`; ve sus equipos asignados en "Mis equipos" (`GET /api/assets/mine`, `/my-assets`) y sus tickets; un ticket solo puede ligar un equipo suyo. ADMIN y TECNICO (`tickets.manage`) ven y gestionan todos los tickets.
- Bajas, mantenimiento, búsqueda de activos y levantamiento físico implementados (`backend/Modules/{Disposals,Maintenance,InventorySessions}/specs/`). Cancelar conteo y mantenimientos programados: hechos (mantenimiento = flujo M.1-M.5 desde el merge con profe/main). Correctivo que resuelve su incidente en un paso: opción `resolveIncident` + `incidentSolution` de `POST /api/maintenance/{id}/complete` (misma transacción, regla 19; tests en Integration/MaintenanceResolveIncidentTests.cs). Acta de baja en PDF (`GET /api/disposals/{id}/act.pdf`) y etiquetas QR en hoja carta (`GET /api/assets/labels.pdf?ids=`, máx. 90; el QR lleva el código de inventario): hechos. En Linux/Docker QuestPDF necesita fuentes instaladas. Datos de prueba: activos TEC-PRUEBA-TK-01..06 (01 y 02 dados de baja), incidentes, mantenimientos y conteos 1-2.
- Tickets (mesa de ayuda): backend y frontend listos (backend/Modules/Tickets/specs/tickets.spec.md, frontend/src/modules/tickets). Contador de "sin asignar" en el menú (`meta.nav.badge`) y ubicación en el formulario: hechos. Datos de prueba: activo TEC-PRUEBA-TK-01 (id 1, queda CON_FALLA por el incidente de prueba) y tickets 5-13 son datos de prueba. Tickets 1-4 son datos de prueba (el 4 se cerró con resolved_at adelantado a mano para probar el cierre automático).
- GET /api/users (selector, `users.view`: ADMIN y TECNICO) devuelve como máximo 50 activos; acepta `roles=` y `permission=` (selectores de técnico: ADMIN y TECNICO activos). Pantalla Usuarios (`/users`, `users.roles.assign`) para asignar TECNICO o USUARIO_GENERAL; alta previa desde el directorio de LoginControl con `users.import` (backend/Modules/Users/specs/users.spec.md). No hay edición de cuentas ni de roles.
- Componentes internos en la ficha del activo (backend/Modules/Components/specs/components.spec.md, `components.manage`). Editar (`PUT`) y buscar por serie de componente desde Activos: hechos. Datos de prueba: componentes 1-2 (RAM, retirados) sobre el activo 5.
- Documentos (backend/Modules/Documents/specs/documents.spec.md): sin página global; adjuntos en incidentes, tickets, baja, mantenimientos y compras, eliminar desde `DocumentList` y consolidado en la ficha (`GET /api/assets/{id}/documents`). Datos de prueba: documento 6 (MAINTENANCE 1) y 7 (ACQUISITION 1, borrado) sobre el activo 3.
- Carga masiva de activos desde Excel/CSV (backend/Modules/BulkImport/specs/bulk-import.spec.md, `/bulk-import`, `assets.create`): revisar y luego confirmar, todo o nada. Datos de prueba: activos ZZ-CARGA-01 y ZZ-CARGA-02 (ids 7 y 8) y mantenimiento programado-realizado id 5 sobre el activo 5.
- Reportes en Excel y PDF (backend/Modules/Reports/specs/reports.spec.md, `/reports`, `reports.view`: solo ADMIN). Hasta 10,000 filas.
- Dashboard con métricas (backend/Modules/Dashboard/specs/dashboard.spec.md): `GET /api/dashboard/summary` cacheado 60 s. Gráficas históricas: `GET /api/dashboard/history` (hechas).
- Software y licencias con pantalla (backend/Modules/Software/specs/software.spec.md): licencias por equipo o por persona (scripts/add-license-user-assignments.sql), permiso único `software.manage`. Sistema operativo e historial (`/api/assets/{id}/os`): hecho. Pendiente: selectores de programas con tope de 100. Datos de prueba: programa `ZZ Office Prueba` (id 1), licencia id 1, asignaciones 1-2, instalaciones 1-2 sobre el activo 5.
- Historial y Adquisiciones con pantalla (`backend/Modules/{History,Acquisitions}/specs/`). Permiso `history.view` en scripts/add-admin-permissions.sql. La línea de tiempo del activo incluye sus compras vía `acquisition_assets`. Datos de prueba: proveedor `ZZ Proveedor Prueba` (id 1), compra ZZ-OC-1 (id 1) y garantía ZZ-G-1 (id 1) sobre el activo 3.
- Asistente IA por OmniRoute (specs/deployment.spec.md, "Asistente IA"; odd/tasks/ia-omniroute.md): sin modelo local desde 2026-11-29. Servicio `omniroute` (perfil `ia`, redes `back` + `egress`, panel solo en 127.0.0.1:20128 por túnel SSH), `tecnm ai install|status|test|disable`; combo `tecnm-asistente` (Nemotron 3.5 Super-VL → Gemini 3.1 Flash-Lite → Nemotron Lightning), clave de la API con caché `bypass`. API: `IAiClient` (`Ia:BaseUrl`, `Ia:ApiKey` en user-secrets / `IA_API_KEY`, `Ia:Model`). Backend de conversión hecho (backend/Modules/BulkImport/specs/bulk-import-ai.spec.md). Asistente con pantalla: botón flotante "Pregúntale" (frontend/src/modules/assistant), evaluación versionada en backend/tests/.../Eval (40 casos con ataques, `Category=Eval`). Pendiente: tarjeta "Conviértelo con IA" en /bulk-import; modo guiado sin IA (F2); revisar privacidad y retención de NVIDIA y Google antes de datos reales.
- Datos de prueba del asistente IA (por la API, auditados): activos ZZ-IA-01..12 (ids 9-20, fabricantes y modelos de scripts/seed-assistant-demo.sql), incidentes 7-9 (ZZ-IA-01, 06, 09), tickets 15-17 (el 17 creado como lo hace la tarjeta de `proponer_ticket`), asignaciones ZZ-IA-07 y ZZ-IA-08 a las cuentas de prueba (entradas por LoginControl con el simulador: zz_ia_admin@test.local es ADMIN y zz_ia_usuario@test.local, USUARIO_GENERAL).
- Asistente, etapas 2-3 (backend/Modules/Assistant/specs/assistant.spec.md): registro de capacidades (`IAssistantTool.Summary/Kind/Source`, `GET /api/assistant/capabilities`), enrutamiento `Ia:AssistantRouting` = `llm` (router JSON `anyOf`, por omisión) | `prefiltro` (trigramas, sin llamada extra) | `ninguno`; sin regex de precarga. Capacidades nuevas: tickets por prioridad / asignados a mí / técnico / `dias_abierto`, incidentes asignados a mí, `carga_tecnicos` (`Tickets/GetTicketWorkload`, `tickets.manage`), `estadisticas_tickets` (`Tickets/GetTicketStats`), `por_estado` en `buscar_activos`. Sin fecha estimada ni SLA: el asistente dice "aún no hay fecha confirmada" y da antigüedad. Etapa 4: `proponer_incidente` (`incidents.create`), borrador que la tarjeta crea con `POST /api/incidents` al confirmar; casos en la evaluación. Pendiente: elegir modo de enrutamiento con datos; más acciones de escritura con el mismo patrón.
- Evaluation Engine (backend/tests/.../Eval/Engine, `Category=EvalEngine`, README ahí): 30 escenarios por capacidad con splits dev/val/test, verdad calculada con la API, proxy de tokens y tiempos, métricas de un turno y de tarea completa. Línea base 2026-11-21 (código anterior, CPU): 46 % pasa, 70 % interpretación, 0 fugas, p50/p95 7.1/31.5 s. Entra con los correos `TECNM_EVAL_ADMIN` y `TECNM_EVAL_USUARIO` por el simulador de LoginControl (sin contraseñas).
- Mapa de ubicaciones (`/locations`, conteos solo con `assets.view`), línea de tiempo y tiempos en el detalle de incidentes y tickets (`/timeline` desde `audit_log`). Los permisos por persona (`user_permission_grants`) ya no se conceden ni se leen: `solo-logincontrol.sql` da de baja lógica las vigentes. Selector de técnicos por permiso del rol (`GET /api/users?permission=`).
- LoginControl (login central TecNM) es el ÚNICO acceso: módulo receptor `GET /auth/remote-login`, vínculo `user_external_logins.provider = 'logincontrol'`, alta automática de cuentas de un dominio de `Auth:AllowedEmailDomains` (`ALLOWED_EMAIL_DOMAINS`), ADMIN por `Auth:AdminEmails` en cada login (TECNICO lo asigna un ADMIN y se respeta), validación de la sesión central (scripts/add-central-session.sql; LoginControl caído no revoca). En desarrollo, simulador `DevStub` (solo Development, `Auth:LoginControl:DevStub=true`; `GET /api/modules/dev-launch?email=`). Pendiente: registrar el módulo y probar contra una instancia real.
- Notificaciones por usuario (backend/Modules/Notifications/specs/notifications.spec.md, `notifications.use` para los tres roles): tabla `notifications` como fuente de verdad y SignalR (`/api/hubs/notifications`) solo con `{ unread }` después del commit. Todo aviso nuevo pasa por `INotifier` dentro de la transacción y su destinatario se define en `NotificationRecipients`. Una sola instancia de la API (sin backplane). Pendiente: verificación en sandbox.
- Convenciones del template TecNM: CONTRIBUTING.md (ODD + SDD), odd/, specs/health.spec.md, 404 en rutas de API inexistentes.
- OmniRoute de desarrollo: contenedor `tecnm_inventario_omniroute` (volumen `database_tecnm_omniroute`, migrado del de F0), secretos en database/.env, clave de la API en user-secrets. Claves de Gemini, Mistral y NVIDIA compartidas en el chat de F0: revocarlas y capturar nuevas.
- Instalación desde un clon documentada en README.md (producción y desarrollo con el mismo `database/instalar.ps1`/`.sh` y el CLI `tecnm`; `tecnm sandbox` para recarga en caliente; el simulador de LoginControl de la API da la entrada en desarrollo, sin usuarios con contraseña). Puertos con `tecnm ports` (WEB_PORT/API_PORT/DB_PORT en .env.prod); API keys de la IA con `tecnm ai keys`, con un código de un solo uso que un ADMIN genera en su perfil.
- Revisión de la rama de Ero-2 (9 dic): decisiones D1-D8 y pendientes (retención de `mail_outbox`, columna de origen de Tecsito, `CreateAssetAssignmentAsync` sin AssetRowLock, deuda BAJO) en `plans/pendientes-dic9.md`. Consulta de solo lectura para BDs existentes: `scripts/check-migracion-logincontrol.sql`. Correo SMTP apagado por defecto (`Mail:Enabled=false`).
