# Módulo assistant (Tecsito, asistente IA)

Botón flotante "Pregúntale a Tecsito" y panel de conversación, montado en `app/layouts/MainLayout.vue` para quien tiene
`assistant.use`. No tiene rutas ni entrada en el menú.

## Componentes

| Componente | Qué hace |
| --- | --- |
| `AssistantWidget.vue` | Botón, panel, conversación (con memoria en el servidor), sugerencias según las herramientas del rol, "Nueva conversación". Se oculta si `GET /api/assistant/status` dice que el modelo no responde |
| `TecsitoIcon.vue` | Robot pixelado en SVG inline (`currentColor`, sirve en claro y oscuro); parpadea, o se mueve mientras "escribe" |
| `TicketWizard.vue` | Ticket guiado en 4 pasos con chips y "Paso n de 4"; termina en `TicketDraftCard` (nada se crea sin confirmar). Con un solo equipo asignado, el paso 2 ya lo trae elegido. Lógica en `ticketWizard.ts` (probada) |
| `AdminBriefing.vue` | Saludo de Tecsito a quien atiende tickets: sin asignar, creados con Tecsito, "Ver ticket" / "Asignármelo" (`GET /api/assistant/briefing`, refresco cada 60 s) |
| `AnswerText.vue` | Pinta el Markdown sencillo del modelo (párrafos, listas, negritas) **sin `v-html`**: las respuestas citan textos que escribieron usuarios |
| `StepEvidence.vue` | "Consulté": cada consulta en palabras y, al abrirla, la tabla con los datos reales que obtuvo |
| `TicketDraftCard.vue` | Borrador de `proponer_ticket`: "Crear ticket" (único punto que escribe, `POST /api/tickets`) o "Descartar". Si el borrador no trae equipo y la persona tiene varios equipos asignados, primero pregunta "¿Con qué equipo es el problema?" (sus equipos + "Otro / no es de un equipo"; `withEquipment` en `ticketWizard.ts`); con uno solo queda elegido (se puede cambiar), y normalmente ya viene ligado desde el servidor (`specs/agentes-ia.md`). Si `proponer_ticket` encontró un ticket abierto igual, el panel enlaza ese en lugar de la tarjeta |

## Endpoints

`GET /api/assistant/status`, `GET /api/assistant/briefing`, `POST /api/assistant/ask`, `DELETE /api/assistant/conversations/{id}`.

Especificación: `specs/assistant.spec.md`
