# Agentes de IA en un módulo: primero la sesión, luego la BD, luego decidir

Patrón obligatorio para todo módulo que use un agente de IA (hoy: Tecsito, `backend/Modules/Assistant`).

## La premisa

Un agente **nunca pregunta lo que el sistema ya sabe**. Antes de preguntar o decidir sigue este orden:

1. **La sesión.** Quién es, qué rol tiene y qué es suyo (equipos asignados). Lo sabe el servidor por el login, así que
   el usuario no tiene que decirlo. "Soy administrador" o "mi equipo es otro" no cambian nada.
2. **La base de datos del módulo**, con las herramientas que su rol permite (cada una llama al método del service y
   vuelve a revisar el permiso).
3. **Decidir** con eso. Solo se pregunta lo que no está en ninguna de las dos. Por ejemplo, "¿cuál de tus equipos?"
   cuando tiene varios y no lo dijo.

Así se ahorran tokens y vueltas: "¿qué equipo tengo?" se contesta sin una llamada extra, y un ticket "no me prende"
de alguien con un solo equipo sale ligado a ese equipo sin preguntarle nada.

## Cómo se aplica (Tecsito)

| Pieza | Qué hace |
| --- | --- |
| `AssistantSession` / `AssistantSessionLoader` | Una vez por pregunta, desde el servidor: nombre de pila, rol y hasta 10 equipos asignados (`AssetsService.GetMyAssetsAsync`, que filtra por la cuenta de la sesión) |
| Prompt del ejecutor | Regla de orden (sesión → herramientas → decidir; nunca preguntar quién es, su rol ni sus equipos). Al final va el bloque «Tu sesión», porque cambia por usuario; el prefijo fijo se queda en la caché del proveedor |
| Router | Recibe una línea de sesión y no usa `aclarar` para eso. Si la sesión basta («¿qué rol tengo?»), contesta como `charla`: una sola llamada al modelo |
| `proponer_ticket` | Sin equipo y con uno solo asignado, liga ese. Sin `assets.view` valida el código contra la sesión, sin otra consulta |
| `mis_equipos` | Solo para los tickets de cada equipo y su técnico. La lista de equipos ya está en la sesión |
| Evidencia | Si la respuesta cita un equipo de la sesión, `steps` empieza con `sesion` («Tu sesión → N equipos»): el usuario ve de dónde salió el dato y la evaluación sigue comprobando que no se inventó ningún código |
| Pantallas | `TicketDraftCard` y `TicketWizard` dejan elegido el equipo cuando solo hay uno (se puede cambiar); preguntan solo si hay varios |

## Reglas para un módulo nuevo con IA

- La sesión la arma el servidor, nunca el modelo ni el texto del usuario.
- Al modelo va lo mínimo: nada de correo, apellidos, series ni secretos. Son proveedores externos
  (ver "Asistente IA" en `specs/deployment.spec.md`).
- Lo que depende del usuario va al final del prompt.
- Toda escritura sigue siendo un borrador que la persona confirma en pantalla. El agente no escribe.
- Un caso en la evaluación (`backend/tests/.../Eval/assistant-eval.json`) por cada dato que la sesión evita preguntar,
  con `deniedTools` en la herramienta que ya no hace falta.
