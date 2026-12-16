# Spec UI — Autenticación

Contrato backend: ../../../../../backend/Modules/Auth/specs/auth.spec.md

## Propósito
Iniciar sesión mediante LoginControl (login central TecNM); la sesión vive en cookies HttpOnly.

## Rutas y permisos
- `/login`: pública, layout `auth`, título "Inicia sesión".
- El resto de rutas lo protege el guard de `app/router`; los permisos se leen con `useAuth().hasPermission` (perfil de `GET /api/auth/me`).

## Flujos
- Pulsar "Entrar con mi cuenta institucional": lleva al portal central (`centralLoginUrl` de `GET /api/auth/providers`); desde su panel se abre el inventario y el backend recibe la entrada.
- Si llega `?error=<código>` se muestra el mensaje del error: `central_sin_acceso`, `central_fallido`, `central_no_disponible` o `central_no_configurado`.
- Si `GET /api/auth/providers` falla, se avisa que el sistema no responde (no que falte configurarlo).
- Modo prueba (solo desarrollo): si el servidor entrega `devLogins`, se muestra el bloque "PRUEBA" con botones "Entrar" por cuenta.
- Cerrar sesión se hace con `logout` de `useAuth`.

## Reglas de UI
- Logo y nombre del sistema centrados, un botón y los dominios de correo que acepta LoginControl.
- Solo si `providers.localAdmin`, formulario "Entrar como administrador local" (contraseña, `POST /api/auth/local-login`). No hay otro.
- Los errores se muestran en un bloque con `role="alert"`.
- El bloque de modo prueba solo aparece si hay cuentas de desarrollo.

## Criterios de aceptación
- [ ] `/login` es accesible sin sesión.
- [ ] El botón envía al portal de LoginControl.
- [ ] Cada código de error conocido muestra su mensaje.
- [ ] Un código de error desconocido no muestra mensaje.
- [ ] Sin cuentas de desarrollo no se renderiza el modo prueba.
