# Módulo users

Ruta `/users` (permiso `users.roles.assign`: solo ADMIN). Menú "Usuarios", grupo Sistema, orden 80.

Asignar el rol **TECNICO** o **USUARIO_GENERAL** a una cuenta. No hay altas ni edición: las cuentas nacen al entrar por
LoginControl (o con el alta previa de la ficha del activo, `users.import`). ADMIN no se asigna aquí: sale de
`ADMIN_EMAILS` en cada login.

- Lista paginada (20) y buscable por nombre, usuario o correo (`GET /api/users/accounts`). Muestra el total de usuarios y el rango ("Mostrando X–Y de N") al paginar; sin resultados ofrece "Limpiar búsqueda".
- Cada fila: persona, estado y rol (columna de ancho fijo; el selector ocupa el ancho disponible en móvil). Con `canAssignRole` un selector Técnico / Usuario general; las cuentas ADMIN
  muestran "Administrador por configuración" y la propia "(tu cuenta)", sin selector.
- Cambiar el rol pide confirmación (`confirmDialog`) con lo que cambia; el selector no se mueve hasta que el servidor
  confirma (`PUT /api/users/{id}/role` con `expectedVersion`).
- 409: aviso "Otra persona modificó la cuenta…" con el botón "Recargar" (nunca reintenta solo).
- La sesión abierta de esa persona se renueva sola con el rol nuevo (el backend invalida su caché de sesión).

- Clic en el nombre → `/users/:userId` (`UserCustodyPage.vue`, permiso `assets.view`): sus equipos asignados con el
  estado del vale de resguardo y "Ver vale (PDF)", cuántos vales faltan por firmar y los equipos que ya devolvió
  (`GET /api/users/{id}/custody`). En móvil los equipos se muestran como tarjetas; desde `md` como tabla. Error de carga con "Reintentar".

Lógica pura en `roles.ts` (`roles.spec.ts`). API: `backend/Modules/Users/specs/users.spec.md`.
