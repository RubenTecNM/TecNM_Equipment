# Módulo auth

Inicio de sesión solo por LoginControl (login central TecNM), con sesión en cookies HttpOnly.

## Rutas (`routes.ts`)

| Ruta | Página | Meta |
| --- | --- | --- |
| `/login` | `views/LoginPage.vue` | `public`, `layout: 'auth'` |

`?error=<código>` muestra el error del login central (`central_sin_acceso`, `central_fallido`, `central_no_disponible`, `central_no_configurado`).

## Implementado

- `views/LoginPage.vue` — un solo botón «Entrar con mi cuenta institucional» (`GET /api/auth/providers` devuelve `centralLoginUrl`: el portal de
  LoginControl; desde su panel se abre el inventario y el backend recibe la entrada en `GET /auth/remote-login`). Formulario de contraseña solo para el administrador local y solo cuando el servidor lo ofrece (`localAdmin`).
- Sesión: `shared/hooks/useAuth.ts` (`logout`, `hasPermission`, perfil de `GET /api/auth/me`); guard de rutas en `app/router`.

Especificación: `specs/auth.spec.md`
