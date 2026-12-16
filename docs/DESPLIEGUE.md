# Despliegue (backend)

Guía operativa del Lote 5 (seguridad). Todo valor real (dominios, IPs, secretos)
se define en el servidor por variables de entorno o user-secrets; **nada de eso
va al repositorio** (regla 18). Los nombres de variable usan `__` donde la
configuración usa `:` (p. ej. `Auth:CookieSecure` → `Auth__CookieSecure`).

Plantilla de referencia: `backend/.env.example`.

## 1. Variables obligatorias fuera de Development

Si falta alguna de las de la primera tabla, **la API no arranca**
(`SecurityStartupValidator` y `Program.cs`). Es deliberado: una configuración
insegura debe fallar al arrancar, no en la primera petición.

| Variable | Condición | Motivo |
|---|---|---|
| `Jwt__Secret` | siempre | Firma de los JWT. Mínimo 32 bytes UTF-8 y sin valores de ejemplo (`changeme`, `<…>`, etc.). Genera uno con `openssl rand -base64 48`. |
| `Jwt__Issuer`, `Jwt__Audience` | siempre | `Program.cs` falla si faltan. |
| `Auth__CookieSecure` | por defecto `true` | Con `false` fuera de Development no arranca: las cookies de sesión no pueden viajar por HTTP. |
| `AllowedHosts` | siempre | No puede ser `*` ni estar vacío. Lista los nombres del servidor separados por `;`. Motivo: el inicio de sesión arma la `redirect_uri` con la cabecera Host. |
| `Auth__AllowedEmailDomains__0` (`__1`, …) | si `Auth__LoginControl__BaseUrl` está definido | Dominios de correo permitidos (igualdad exacta, sin `@`). Vacío = ninguna identidad de LoginControl entra. |

Además, para operar:

| Variable | Uso |
|---|---|
| `ConnectionStrings__DefaultConnection` | Conexión a PostgreSQL. Es un secreto: variable de entorno o user-secrets. No hay validación de arranque propia. |
| `Auth__LoginControl__BaseUrl` / `Auth__LoginControl__ModuleId` / `Auth__LoginControl__ApiKey` | Inicio de sesión central (LoginControl). Fuera de Development `BaseUrl` debe ser https; con `BaseUrl` definido se exigen `ModuleId` y `ApiKey` (secreto). `Auth__LoginControl__DevStub` solo en Development. |
| `Auth__AdminEmails__0` (`__1`, …) | Correos que reciben el rol ADMIN al entrar; cualquier otro es USUARIO_GENERAL. |
| `Auth__SpaBaseUrl` | Origen de la SPA, destino de las redirecciones tras el inicio de sesión. |
| `Storage__LocalPath` | Carpeta de documentos. Relativa se resuelve contra el directorio de la aplicación; fuera de cualquier carpeta servida públicamente. |

## 2. Proxy inverso e IP real

Sin configuración, la API solo confía en el proxy que esté en loopback. Detrás
de un proxy en otra dirección, la IP de cada petición sería la del proxy y el
**límite por IP afectaría a todos los usuarios a la vez**; además `created_ip` de
los refresh tokens guardaría la IP del proxy.

```
ForwardedHeaders__KnownProxies__0=<ip-del-proxy>
ForwardedHeaders__KnownNetworks__0=<red-del-proxy-en-CIDR>   # alternativa a la IP
```

- Se leen `X-Forwarded-For` y `X-Forwarded-Proto`, con un solo salto (`ForwardLimit = 1`).
- Una IP o red mal escrita impide arrancar.
- El proxy debe **sobrescribir** esas cabeceras, no concatenar las del cliente.
- Nunca se limpia la lista de proxies conocidos para "confiar en todo".

### Cambiar la dirección con la que se entra

En una instalación que ya existe (`install --host` solo aplica la primera vez):

1. Elige un nombre DNS o una IP fija, nunca una que el router pueda cambiar. El nombre también debe resolverse
   **desde el propio servidor**; si no, `tecnm update` termina en error aunque el sistema funcione.
2. Cambia `PUBLIC_HOST` en `database/.env.prod`.
3. `tecnm cert renew --yes` y después `tecnm update --yes`: la dirección va en el certificado y en las pantallas compiladas.
4. Instala la CA en cada equipo (`tecnm cert help`) y registra la URL nueva en LoginControl.

## 3. HTTPS y HSTS

- La API aplica `UseHttpsRedirection` siempre y `UseHsts()` solo fuera de Development
  (valores por defecto de ASP.NET Core; el navegador solo recibe la cabecera sobre HTTPS).
- Si el TLS termina en el proxy, el proxy debe enviar `X-Forwarded-Proto: https` y estar
  en `KnownProxies`/`KnownNetworks`; si no, la API cree que la petición es HTTP.
- Las cookies de sesión son `Secure`: el navegador debe llegar por HTTPS.
- En Development aparece el aviso "Failed to determine the https port for redirect" porque
  el perfil `http` no define puerto HTTPS; es inofensivo.

## 4. Puertos por variable de entorno

`Properties/launchSettings.json` solo aplica a `dotnet run` en desarrollo. En el
servidor el puerto se asigna por entorno, por ejemplo:

```
ASPNETCORE_URLS=http://127.0.0.1:<puerto>
```

(o `ASPNETCORE_HTTP_PORTS` / `ASPNETCORE_HTTPS_PORTS`). La API y la SPA deben verse bajo
el **mismo origen** (la SPA sirve `/api` por proxy): no hay CORS configurado y las
cookies son de primera parte.

**Notificaciones en vivo.** `/api/hubs/` necesita WebSocket en el proxy (`Upgrade`, `Connection` y espera larga); en la
instalación con Docker ya está en `frontend/nginx/default.conf.template`, en el puerto de la API. Sin WebSocket la
campana consulta cada 30 s. Solo funciona con una instancia de la API: con varias haría falta un backplane de SignalR.

## 5. Subida de documentos

- Máximo por archivo: **5 MB** (`Storage__MaxFileSizeBytes`, por defecto `5242880`).
  Solo se puede **bajar**: la BD tiene `CHECK (size_bytes <= 5242880)` en `documents`
  (`scripts/seed-documents.sql`) y el límite de la petición está fijado en código.
- Límite de la petición: 5 MB + 64 KB de margen para el formulario
  (`DocumentUploadLimits`). Superarlo da 413, con o sin `Content-Length`.
- Si hay un proxy con su propio límite de cuerpo, debe permitir al menos 5 MB + 64 KB;
  si no, el proxy responderá 413 antes que la API.
- Los archivos **nunca se borran físicamente** (regla 20): un documento "borrado" es un
  borrado lógico y su archivo se conserva. Los respaldos del CLI `tecnm` la incluyen (sección 11).
- Documentos subidos antes del Lote 5: se siguen descargando. Su tipo nunca se verificó
  por contenido y su nombre pudo guardarse crudo; la descarga sanitiza el nombre.

## 6. Scripts SQL

El orden completo y autoritativo está en `scripts/README.md` (el CLI `tecnm` lo lee de ahí al instalar y al
actualizar). Notas de los que piden cuidado:

```bash
psql "$DATABASE_URL" -v ON_ERROR_STOP=1 -f add-app-users-lower-indexes.sql   # unicidad sin mayúsculas
psql "$DATABASE_URL" -v ON_ERROR_STOP=1 -f add-notifications.sql             # avisos por usuario y permiso notifications.use
psql "$DATABASE_URL" -v ON_ERROR_STOP=1 -f add-tecnico-role.sql              # rol TECNICO, users.import, users.roles.assign
psql "$DATABASE_URL" -v ON_ERROR_STOP=1 -f solo-logincontrol.sql             # SIEMPRE el último: matriz fija de permisos
```

- `add-tecnico-role.sql` y `solo-logincontrol.sql` necesitan `roles` y `permissions` ya sembrados
  (`seed-permissions.sql` y los scripts de permisos anteriores). `solo-logincontrol.sql` no borra filas
  (bajas lógicas auditadas; excepciones documentadas en el propio script) y se puede repetir.
- `add-app-users-lower-indexes.sql` falla, sin cambiar nada, si ya hay usuarios o correos
  que solo difieren en mayúsculas. Antes, comprueba:
  ```sql
  SELECT lower(username), count(*) FROM inventario.app_users GROUP BY 1 HAVING count(*) > 1;
  SELECT lower(email),    count(*) FROM inventario.app_users GROUP BY 1 HAVING count(*) > 1;
  ```
  Ambas deben devolver 0 filas. Son idempotentes: se pueden repetir.

## 7. Cachés: cuándo reiniciar la API

- **Permisos por rol: 5 minutos.** Los permisos son fijos (no hay pantalla para cambiarlos). Tras
  aplicar un script que cambia permisos (como `add-tecnico-role.sql` o `solo-logincontrol.sql`) o cualquier
  cambio de permisos por SQL, **reinicia la API** o espera 5 minutos.
- **Estado del usuario por petición: 30 segundos** (`Security__SessionValidation__CacheSeconds`).
  Es lo máximo que un JWT vigente sigue funcionando tras desactivar, borrar o cambiar el rol
  de un usuario. Con `0` se consulta en cada petición.
- Los contadores de intentos de login y las cachés están **en memoria del proceso**: se
  pierden al reiniciar y no se comparten entre instancias. Con varias instancias, los límites
  se aplican por instancia.

## 8. Configuración nueva del Lote 5 (valores por defecto)

| Clave | Por defecto |
|---|---|
| `Security__RateLimiting__LoginPermitLimit` / `LoginWindowSeconds` | 300 / 60 (por IP; cada entrada gasta 2 y una escuela entera puede salir por la misma IP) |
| `Security__RateLimiting__RefreshPermitLimit` / `RefreshWindowSeconds` | 300 / 60 |
| `Security__RateLimiting__AccountMaxFailures` | 5 |
| `Security__RateLimiting__AccountFailureWindowMinutes` / `AccountLockoutMinutes` | 15 / 15 |
| `Security__SessionValidation__CacheSeconds` | 30 |
| `Auth__RefreshReuseGraceSeconds` | 5 |
| `Storage__MaxFileSizeBytes` | 5242880 |
| `ForwardedHeaders__KnownProxies__N`, `ForwardedHeaders__KnownNetworks__N` | vacío (solo loopback) |
| `Auth__AllowedEmailDomains__N` | vacío |

## 9. Problemas conocidos de compilación

**`error MSB3030: No se pudo copiar el archivo ".../MvcTestingAppManifest.json"`**
en `dotnet build` o `dotnet test` **incrementales** del proyecto de tests
(`Microsoft.AspNetCore.Mvc.Testing`). No es un fallo del código. Solución: limpiar y
restaurar, y volver a ejecutar:

```bash
find backend -type d \( -name bin -o -name obj \) -prune -exec rm -rf {} +
dotnet restore backend/TecnmInventario.slnx
```

## 10. Comprobación tras desplegar

```bash
curl -sI https://<servidor>/api/auth/providers
```

Debe incluir `X-Content-Type-Options: nosniff`, `X-Frame-Options: DENY`,
`Referrer-Policy: no-referrer`, `Cache-Control: no-store` y, por HTTPS,
`Strict-Transport-Security`.

## 11. Respaldos

El CLI `tecnm` toma **puntos de recuperación** (base completa + documentos, verificados por SHA-256). Detalle en
`specs/deployment.spec.md` (sección "Respaldos") y el diseño en `specs/respaldos-programados.design.md`.

- **Tarea horaria:** el instalador crea una tarea que despierta cada hora `tecnm backup run --scheduled`; el plan
  decide qué toca (punto si hubo cambios, copia al segundo destino, verificación, prueba de restauración). Si falta:
  `tecnm schedule-backup` o el panel (menú **P**). Docker debe estar encendido.
- **Plan por omisión** (`database/respaldos.json`, no se versiona): punto nocturno a las 02:00 todos los días; se
  conservan todo lo de 48 h, 7 diarios, 4 semanales y 6 mensuales; verificación completa el domingo 04:00 y prueba de
  restauración el domingo 04:30; prioridad baja, pospone si la CPU pasa de 70 % (hasta 60 min).
- **Cambiarlo:** menú **P** (listas de selección; nada se teclea salvo las rutas) o
  `tecnm backup plan set --hora 03:00 --dias L,M,X,J,V --segundo \\nas\tecnm`; `tecnm backup plan show --json` lo
  muestra. Se valida antes de guardar: un valor o destino inválido no se guarda.
- **Segundo destino (recomendado):** un disco externo o una carpeta de red recibe una copia de todos los puntos. Usa
  la ruta UNC (`\\servidor\recurso\carpeta`), no una unidad mapeada (`Z:`), que la tarea programada puede no ver; si
  el recurso pide usuario, el panel lo guarda con `cmdkey` (la contraseña nunca queda en el plan). Si cambias el disco
  principal por uno nuevo: `tecnm backup init`.
- **Revisar:** `tecnm status` y el panel avisan si no hay punto en más de 26 h, si la copia al segundo destino está
  atrasada (al agregar un segundo destino, hasta la primera copia), si la prueba de restauración falló o tiene más de
  14 días, si la última verificación halló puntos dañados o si la limpieza no terminó. `tecnm status` solo mira el
  destino principal (no espera a una carpeta de red caída). `tecnm backup list` muestra los puntos; `tecnm backup verify --full` relee los dos destinos y repara cada uno desde el otro
  destino; `tecnm backup test-restore` prueba el último punto en un contenedor temporal.
- **Restaurar:** `tecnm restore --backup <punto> --yes` (antes toma un punto de seguridad). Sin el CLI, cada punto
  trae un `LEEME.txt` con el procedimiento manual.

### Actualizar con gente trabajando

`tecnm update` enseña el último archivo subido y cuántas personas guardaron algo en los últimos 5 minutos. Después respalda,
construye y detiene la API, que tiene 40 s para terminar las subidas en curso. Quien trabaja ve un corte de unos 15 a 20
segundos, más si hay subidas lentas. Al final comprueba que cada documento siga en la base y tenga su archivo completo; si
falta alguno dice cuál y termina con error. Aun así, conviene hacerlo cuando haya poca gente.

### Respaldo continuo (volver a un minuto exacto)

Viene apagado. Encendido, guarda los cambios cada 5 minutos y permite volver a cualquier minuto de los últimos 7 días (ambos se pueden cambiar).
Diseño: `specs/respaldos-continuos.design.md`; diagrama: `docs/presentacion/06-respaldos.html`.

1. `tecnm update --yes`, una sola vez: la base se reinicia unos segundos con la configuración nueva.
2. `tecnm backup continuo on` (o menú **P**, opción **C**): toma un completo y crea la tarea programada.
3. `tecnm backup continuo` muestra desde y hasta cuándo se puede volver. `tecnm status` avisa si pasan 15 minutos sin
   guardar.

- **Volver a una hora:** `tecnm restore --hasta "2026-12-21 11:31" --yes` (menú **P**, opción **U**), en la hora de ese
  equipo. Antes toma un punto de seguridad. `tecnm backup reconstruir --hasta "…"` solo arma el punto, sin tocar
  producción.
- **Si el destino no está,** los cambios esperan junto a la base, hasta 5 GB (`--tope MB`). Al llegar al tope queda un
  hueco y se empieza otra cadena; la base nunca se detiene por esto.
- **Sin segundo destino** protege de errores de personas, no de perder el disco.
- La copia es de todo PostgreSQL, incluidos los hashes de sus contraseñas, y no va cifrada: cuida el acceso al destino.
- **Cambiar las opciones:** `tecnm backup continuo set` (o menú **P**, opción **C**). Solo cambia lo que indiques:

  | Opción | Qué es | Por omisión |
  |---|---|---|
  | `--cada MIN` | Cada cuántos minutos se guarda: 1, 2, 5, 10, 15, 30 o 60. Es lo máximo que se puede perder | 5 |
  | `--dias N` | Cuántos días atrás se puede volver | 7 |
  | `--completo D` | Día del completo semanal (L, M, X, J, V, S o D) | D |
  | `--diferencial L,M,X` | Noches con diferencial; `off` = ninguna (volver a una hora tarda más) | todas |
  | `--tope MB` | Máximo de cambios en espera si el respaldo no puede guardar | 5120 |
- **Apagarlo:** `tecnm backup continuo off`. Lo ya guardado se conserva.
