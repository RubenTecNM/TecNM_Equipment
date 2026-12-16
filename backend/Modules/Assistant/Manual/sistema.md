# El sistema, roles y Tecsito

## Roles y qué puede hacer cada uno
Hay tres roles. **ADMIN** (Administrador): control total; da de alta, mueve y asigna activos, atiende incidentes,
tickets y mantenimientos, hace levantamientos, bajas, carga masiva, historial y reportes, y decide quién es técnico
desde el menú Usuarios. Los ADMIN no se asignan en esa pantalla: se definen por configuración (ADMIN_EMAILS) y se
recalculan en cada inicio de sesión.
**TECNICO** (Técnico): ve y atiende todos los tickets, incidentes y mantenimientos; consulta activos, componentes,
software, historial y ubicaciones.
**USUARIO_GENERAL** (alumnos y maestros): ve sus equipos asignados y las ubicaciones, levanta y da seguimiento a sus
propios tickets y usa a Tecsito; no ve incidentes. Lo que ves en el menú depende de tu rol.

## Reportes
En el menú **Reportes** (solo ADMIN) se descargan reportes del inventario en Excel o PDF, hasta 10,000
filas.

## Historial y auditoría
Cada alta, cambio y borrado queda registrado con quién y cuándo. Un ADMIN ve la línea de tiempo en la ficha del
activo y la bitácora completa en el menú **Historial**. Nada se borra físicamente: los borrados son lógicos y quedan
auditados.

## Mi perfil e inicio de sesión
Se entra con el inicio de sesión central del TecNM (LoginControl); aquí no hay contraseña propia. Para cambiar tu contraseña o tus cuentas vinculadas, hazlo en LoginControl: este sistema no las cambia. En tu perfil (clic en tu nombre al pie del menú) ves tus datos de cuenta (usuario, correo, nombre y rol) en solo lectura.

## Qué puede hacer Tecsito
Tecsito, el asistente del sistema, responde preguntas con datos actuales del sistema: busca activos (por tipo, estado, marca, ubicación,
código, serie u hostname), muestra la ficha y el historial de un activo, incidentes, tickets, mantenimientos próximos
y el resumen del inventario, y explica cómo se hacen las cosas con este manual. Solo consulta: no crea, modifica ni
borra nada por su cuenta. Para pedir ayuda te guía paso a paso (qué pasa, qué equipo, dónde está, qué tan urgente)
y, solo cuando tú confirmas, levanta el ticket. Ve lo mismo que tu rol puede ver en pantalla. Recuerda la conversación para
preguntas de seguimiento durante 24 horas.
