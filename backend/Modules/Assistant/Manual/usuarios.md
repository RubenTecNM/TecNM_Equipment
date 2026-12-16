# Usuarios y roles

## Crear un usuario, dar de alta o asignar su rol (técnico o usuario general)
No hay formulario de registro ni contraseña que capturar: la cuenta institucional nace sola la primera vez que la
persona entra con el inicio de sesión central del TecNM (LoginControl), si su correo es de un dominio permitido, y
queda como usuario general. Para crear o dar de alta a alguien antes de su primer login (por ejemplo, para
asignarle un equipo), en la ficha del activo, sección de asignaciones, se usa "¿No aparece? Buscar en LoginControl":
se busca por nombre completo, correo o matrícula (mínimo 3 caracteres), se elige a la persona y queda dada de alta y
seleccionada en un paso (permiso de alta de usuarios, solo ADMIN). Para hacer técnico a un usuario o cambiarle el
rol, el menú **Usuarios** (grupo Sistema, solo ADMIN) lista las cuentas, buscables por nombre, usuario o correo: con
el selector se elige TECNICO o USUARIO_GENERAL, la pantalla pide confirmación y el cambio aplica cuando la sesión de
esa persona se renueva. El rol técnico atiende todos los tickets, incidentes y mantenimientos y consulta activos; el
usuario general solo ve sus equipos, sus tickets y usa a Tecsito. Los equipos asignados a una persona y sus vales de
resguardo se ven al hacer clic en su nombre en **Usuarios**: ahí aparecen sus equipos con el estado del vale, cuántos
faltan por firmar, los que ya devolvió y el vale en PDF. Las cuentas ADMIN no tienen selector y tu propia cuenta
tampoco: ADMIN no se asigna aquí, sale de la configuración del sistema (ADMIN_EMAILS). No hay pantalla de roles ni
de permisos (la matriz es fija), ni se editan nombre, correo, estado o contraseña desde el sistema (eso es en
LoginControl), ni se borran cuentas.
