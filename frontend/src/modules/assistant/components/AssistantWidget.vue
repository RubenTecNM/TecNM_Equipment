<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, useId } from 'vue'
import { ApiError } from '../../../shared/api/http'
import { useAuth } from '../../../shared/hooks/useAuth'
import { assistantApi } from '../api'
import { assetsApi } from '../../assets'
import { ticketsApi, ticketNumber } from '../../tickets'
import type { TicketSummary } from '../../tickets'
import type { AssistantStatus, Briefing, ChatMessage, IncidentDraft, TicketDraft } from '../types'
import AdminBriefing from './AdminBriefing.vue'
import TecsitoIcon from './TecsitoIcon.vue'
import TicketWizard from './TicketWizard.vue'
import AnswerText from './AnswerText.vue'
import StepEvidence from './StepEvidence.vue'
import IncidentDraftCard from './IncidentDraftCard.vue'
import TicketDraftCard from './TicketDraftCard.vue'

// Botón flotante "Pregúntale a Tecsito" + panel de conversación. Solo aparece si el modelo responde
// (GET /api/assistant/status); el resto de la app no depende de él.
const MAX_QUESTION = 500

const status = ref<AssistantStatus | null>(null)
const open = ref(false)
const messages = ref<ChatMessage[]>([])
const conversationId = ref<string | null>(null)
const question = ref('')
const sending = ref(false)
let nextId = 1

const { hasPermission } = useAuth()
// Quien atiende tickets: Tecsito le saluda con el resumen y el botón muestra cuántos hay sin asignar.
const isManager = computed(() => hasPermission('tickets.manage'))
const briefing = ref<Briefing | null>(null)
const wizard = ref(false)
// shortcut: polling simple (sin WebSockets); si hace falta tiempo real, pasar a SignalR/SSE.
const BRIEFING_EVERY_MS = 60_000
let timer: ReturnType<typeof setInterval> | undefined

const panelId = useId()
const titleId = useId()
const inputId = useId()
const launcher = ref<HTMLButtonElement | null>(null)
const input = ref<HTMLTextAreaElement | null>(null)
const scroller = ref<HTMLElement | null>(null)

// Quien pide ayuda: sus tickets que esperan algo de él (responder al técnico o confirmar la solución).
const waiting = ref<TicketSummary[]>([])
async function refreshWaiting() {
  if (isManager.value) return
  const [reply, confirm] = await Promise.all([
    ticketsApi.list({ status: 'ESPERANDO_USUARIO' }, 1, 5),
    ticketsApi.list({ status: 'RESUELTO' }, 1, 5),
  ]).catch(() => [null, null])
  if (reply && confirm) waiting.value = [...reply.items, ...confirm.items]
}

async function refreshBriefing() {
  if (!isManager.value || document.visibilityState !== 'visible') return
  briefing.value = await assistantApi.briefing().catch(() => briefing.value)
}

onMounted(() => {
  assistantApi
    .status()
    .then((s) => {
      status.value = s
      // "¿Qué equipo tengo asignado?" solo cuando ya tiene alguno.
      if (s.tools.includes('mis_equipos')) assetsApi.mine().then((mine) => (hasAssets.value = mine.length > 0)).catch(() => {})
      if (s.enabled) refreshWaiting()
    })
    .catch(() => (status.value = null))
  if (isManager.value) {
    refreshBriefing()
    timer = setInterval(refreshBriefing, BRIEFING_EVERY_MS)
    document.addEventListener('visibilitychange', refreshBriefing)
  }
})

onBeforeUnmount(() => {
  clearInterval(timer)
  document.removeEventListener('visibilitychange', refreshBriefing)
})

// Modelo que contestó el último mensaje (lo informa el gateway); si aún no hay, el combo configurado.
const model = computed(() => messages.value.findLast((m) => m.model)?.model ?? status.value?.model ?? null)
const canGuideTicket = computed(() => status.value?.tools.includes('proponer_ticket') ?? false)
const hasAssets = ref(false)
// Sin el inventario completo (usuario general): Tecsito es la mesa de ayuda.
const isClient = computed(() => !!status.value && !status.value.tools.includes('buscar_activos'))

// Sugerencias según lo que el rol puede consultar (las herramientas que el servidor le permite).
const suggestions = computed(() => {
  const tools = new Set(status.value?.tools ?? [])
  const list: string[] = []
  if (tools.has('buscar_activos')) list.push('¿Qué equipos tienen falla?')
  else if (tools.has('mis_equipos') && hasAssets.value) list.push('¿Qué equipo tengo asignado?')
  if (tools.has('buscar_incidentes')) list.push('¿Qué hay de nuevo hoy?')
  if (tools.has('buscar_tickets')) list.push(tools.has('buscar_incidentes') ? '¿Cuántos tickets sin asignar hay?' : '¿Cómo van mis tickets?')
  if (tools.has('buscar_manual')) list.push(isClient.value ? '¿Qué hago si mi equipo no enciende?' : '¿Cómo doy de baja un equipo?')
  return list.slice(0, 4)
})

// El último borrador válido de proponer_ticket en esa respuesta (si el modelo corrigió, gana el más nuevo).
function draftOf(message: ChatMessage): TicketDraft | null {
  const step = message.steps.findLast((s) => s.tool === 'proponer_ticket' && !s.error && s.data?.borrador)
  return (step?.data?.borrador as TicketDraft | undefined) ?? null
}

// proponer_ticket encontró uno abierto sobre lo mismo (TicketGuard): se enlaza ese en vez de un borrador.
function existingTicketOf(message: ChatMessage): { ticket_id: number; titulo: string } | null {
  const step = message.steps.findLast((s) => s.tool === 'proponer_ticket' && !s.error && s.data?.ticket_existente)
  return (step?.data?.ticket_existente as { ticket_id: number; titulo: string } | undefined) ?? null
}

// Igual para proponer_incidente (etapa 4).
function incidentDraftOf(message: ChatMessage): IncidentDraft | null {
  const step = message.steps.findLast((s) => s.tool === 'proponer_incidente' && !s.error && s.data?.borrador)
  return (step?.data?.borrador as IncidentDraft | undefined) ?? null
}

async function scrollToEnd() {
  await nextTick()
  scroller.value?.scrollTo({ top: scroller.value.scrollHeight })
}

async function openPanel() {
  open.value = true
  refreshWaiting()
  await nextTick()
  input.value?.focus()
}

function closePanel() {
  open.value = false
  nextTick(() => launcher.value?.focus())
}

async function send(text = question.value) {
  const asked = text.trim()
  if (!asked || sending.value) return
  messages.value.push({ id: nextId++, role: 'user', text: asked, steps: [] })
  question.value = ''
  sending.value = true
  scrollToEnd()
  try {
    const reply = await assistantApi.ask(asked, conversationId.value)
    conversationId.value = reply.conversationId
    messages.value.push({ id: nextId++, role: 'assistant', text: reply.answer, steps: reply.steps, model: reply.model })
  } catch (e) {
    const detail = e instanceof ApiError ? e.message : 'No se pudo consultar a Tecsito. Intenta de nuevo.'
    messages.value.push({ id: nextId++, role: 'assistant', text: detail, steps: [], failed: true })
  } finally {
    sending.value = false
    scrollToEnd()
    nextTick(() => input.value?.focus())
  }
}

async function newConversation() {
  const id = conversationId.value
  messages.value = []
  wizard.value = false
  conversationId.value = null
  input.value?.focus()
  // Borra la memoria en el servidor; si ya expiró, no importa.
  if (id) await assistantApi.end(id).catch(() => undefined)
}

function startTicket() {
  wizard.value = true
  scrollToEnd()
}

function onKeydown(event: KeyboardEvent) {
  if (event.key === 'Enter' && !event.shiftKey) {
    event.preventDefault()
    send()
  }
}
</script>

<template>
  <template v-if="status?.enabled">
    <button
      v-show="!open"
      ref="launcher"
      type="button"
      :aria-expanded="open"
      :aria-controls="panelId"
      :aria-label="`Pregúntale a Tecsito${briefing?.unassigned ? `. ${briefing.unassigned} tickets sin asignar` : ''}${waiting.length ? `. ${waiting.length} tickets esperan tu respuesta` : ''}`"
      class="tecsito-launcher fixed bottom-4 right-4 z-40 flex min-h-[52px] cursor-pointer items-center gap-2 rounded-full bg-primary px-4 font-semibold text-on-primary shadow-lg transition-colors duration-150 hover:bg-secondary sm:bottom-6 sm:right-6"
      @click="openPanel"
    >
      <TecsitoIcon class="h-8 w-8 text-on-primary" mode="idle" />
      <span class="hidden sm:inline">Pregúntale a Tecsito</span>
      <span
        v-if="briefing?.unassigned"
        :key="briefing.unassigned"
        class="tecsito-badge absolute -right-1 -top-1 flex h-6 min-w-6 items-center justify-center rounded-full bg-destructive px-1.5 text-xs font-bold text-on-destructive"
        aria-hidden="true"
      >
        {{ briefing.unassigned > 99 ? '99+' : briefing.unassigned }}
      </span>
      <span
        v-else-if="waiting.length"
        class="tecsito-badge absolute -right-1 -top-1 flex h-6 min-w-6 items-center justify-center rounded-full bg-destructive px-1.5 text-xs font-bold text-on-destructive"
        aria-hidden="true"
      >
        {{ waiting.length }}
      </span>
    </button>

    <Transition name="tecsito-panel">
      <section
        v-if="open"
        :id="panelId"
        role="dialog"
        :aria-labelledby="titleId"
        class="fixed inset-0 z-50 flex flex-col bg-card shadow-2xl sm:inset-auto sm:bottom-6 sm:right-6 sm:h-[min(640px,calc(100vh-3rem))] sm:w-[420px] sm:rounded-xl sm:border sm:border-border"
        @keydown.esc="closePanel"
      >
        <header class="flex items-center gap-2 border-b border-border px-4 py-3">
          <TecsitoIcon class="h-9 w-9 shrink-0 text-primary" :mode="sending ? 'typing' : 'idle'" />
          <div class="min-w-0 flex-1">
            <h2 :id="titleId" class="font-display text-base font-semibold text-foreground">Tecsito</h2>
            <p class="text-xs text-muted-foreground">
              Te ayudo con los datos del sistema.
              <span v-if="model" class="chip chip-neutral ml-1" title="Modelo que respondió">modelo: {{ model }}</span>
            </p>
          </div>
          <button
            v-if="messages.length || wizard"
            type="button"
            class="min-h-[40px] cursor-pointer rounded-md px-2.5 text-sm text-primary hover:bg-muted"
            @click="newConversation"
          >
            Nueva conversación
          </button>
          <button type="button" aria-label="Cerrar a Tecsito" class="flex h-10 w-10 cursor-pointer items-center justify-center rounded-md text-muted-foreground hover:bg-muted hover:text-foreground" @click="closePanel">
            <svg aria-hidden="true" viewBox="0 0 24 24" class="h-5 w-5" fill="none" stroke="currentColor" stroke-width="2"><path d="M6 6l12 12M18 6L6 18" /></svg>
          </button>
        </header>

        <div ref="scroller" class="flex-1 space-y-4 overflow-y-auto px-4 py-4" role="log" aria-live="polite" aria-relevant="additions" aria-label="Conversación con Tecsito">
          <div v-if="messages.length === 0 && !wizard" class="space-y-3">
            <AdminBriefing v-if="isManager && briefing" :briefing="briefing" @assigned="refreshBriefing" />
            <template v-else-if="isClient">
              <p class="text-sm text-foreground">
                ¡Hola! Soy Tecsito, de la mesa de ayuda. ¿Algo falla? Te ayudo a levantar un ticket o a ver cómo van los tuyos.
              </p>
              <div v-if="waiting.length" class="rounded-md border border-priority-high/40 bg-priority-high/5 p-3">
                <p class="text-sm font-semibold text-foreground">Esto espera algo de ti:</p>
                <ul class="mt-1.5 space-y-1">
                  <li v-for="t in waiting" :key="t.ticketId">
                    <RouterLink :to="`/tickets/${t.ticketId}`" class="text-sm text-primary underline-offset-2 hover:underline" @click="closePanel">
                      <span class="font-mono tabular-nums">{{ ticketNumber(t.ticketId) }}</span> {{ t.title }}:
                      {{ t.status === 'RESUELTO' ? 'confirma si quedó resuelto' : 'el técnico espera tu respuesta' }}
                    </RouterLink>
                  </li>
                </ul>
              </div>
            </template>
            <p v-else class="text-sm text-foreground">
              ¡Hola! Soy Tecsito. Pregúntame por equipos, tickets o cómo se hace algo en el sistema. Puedes seguir la plática: "¿y cuáles de esas…?".
            </p>
            <ul class="space-y-2">
              <li v-if="canGuideTicket">
                <button
                  type="button"
                  class="min-h-[44px] w-full cursor-pointer rounded-md border border-accent bg-background px-3 text-left text-sm font-semibold text-primary hover:bg-muted"
                  @click="startTicket"
                >
                  Quiero levantar un ticket
                </button>
              </li>
              <li v-for="suggestion in suggestions" :key="suggestion">
                <button
                  type="button"
                  class="min-h-[44px] w-full cursor-pointer rounded-md border border-border bg-background px-3 text-left text-sm text-primary hover:border-accent hover:bg-muted"
                  @click="send(suggestion)"
                >
                  {{ suggestion }}
                </button>
              </li>
            </ul>
          </div>

          <TicketWizard v-if="wizard" @close="wizard = false" />

          <TransitionGroup name="tecsito-msg" tag="div" class="space-y-4">
            <article v-for="message in messages" :key="message.id" :class="message.role === 'user' ? 'flex justify-end' : 'flex gap-2'">
              <p v-if="message.role === 'user'" class="max-w-[85%] whitespace-pre-wrap rounded-lg bg-primary px-3 py-2 text-sm text-on-primary">
                {{ message.text }}
              </p>
              <template v-else>
                <TecsitoIcon class="mt-0.5 h-7 w-7 shrink-0 text-primary" mode="still" />
                <div class="min-w-0 flex-1 text-sm text-foreground">
                  <div :class="message.failed ? 'rounded-md bg-destructive/10 px-3 py-2 text-destructive-ink' : ''">
                    <AnswerText :text="message.text" />
                  </div>
                  <TicketDraftCard v-if="draftOf(message)" :draft="draftOf(message)!" />
                  <p v-else-if="existingTicketOf(message)" role="status" class="mt-3 rounded-lg border border-border bg-background p-3 text-sm text-foreground">
                    Ya tienes abierto el ticket «{{ existingTicketOf(message)!.titulo }}».
                    <RouterLink :to="{ name: 'ticket-detail', params: { ticketId: existingTicketOf(message)!.ticket_id } }" class="font-semibold text-primary underline">
                      Ver {{ ticketNumber(existingTicketOf(message)!.ticket_id) }}
                    </RouterLink>
                  </p>
                  <IncidentDraftCard v-if="incidentDraftOf(message)" :draft="incidentDraftOf(message)!" />
                  <StepEvidence :steps="message.steps" />
                </div>
              </template>
            </article>
          </TransitionGroup>

          <p v-if="sending" class="flex items-center gap-2 text-sm text-muted-foreground">
            <TecsitoIcon class="h-7 w-7 shrink-0 text-primary" mode="typing" />
            <span class="flex gap-1" aria-hidden="true">
              <span v-for="n in 3" :key="n" class="assistant-dot size-2 rounded-full bg-accent" :style="{ animationDelay: `${n * 150}ms` }" />
            </span>
            Tecsito está escribiendo…
          </p>
        </div>
        <p class="sr-only" aria-live="polite">{{ sending ? 'Tecsito está escribiendo' : '' }}</p>

        <form class="border-t border-border p-3" @submit.prevent="send()">
          <div v-if="canGuideTicket && !wizard && messages.length" class="mb-2">
            <button type="button" class="min-h-[36px] cursor-pointer rounded-full border border-border bg-background px-3 text-xs text-primary hover:border-accent" @click="startTicket">
              Levantar un ticket
            </button>
          </div>
          <label :for="inputId" class="sr-only">Tu pregunta para Tecsito</label>
          <div class="flex items-end gap-2">
            <textarea
              :id="inputId"
              ref="input"
              v-model="question"
              rows="2"
              :maxlength="MAX_QUESTION"
              placeholder="Pregúntale a Tecsito"
              class="max-h-32 min-h-[44px] flex-1 resize-none rounded-md border border-border bg-background px-3 py-2 text-sm text-foreground"
              @keydown="onKeydown"
            />
            <button
              type="submit"
              :disabled="sending || !question.trim()"
              class="min-h-[44px] cursor-pointer rounded-md bg-accent px-4 text-sm font-semibold text-on-accent hover:bg-accent-hover disabled:cursor-not-allowed disabled:opacity-50"
            >
              Preguntar
            </button>
          </div>
          <p class="mt-1 text-xs text-muted-foreground">Enter para preguntar, Mayús + Enter para otra línea.</p>
        </form>
      </section>
    </Transition>
  </template>
</template>

<style scoped>
/* Todo el movimiento solo si la persona no pidió reducirlo (prefers-reduced-motion). */
@media (prefers-reduced-motion: no-preference) {
  .tecsito-badge {
    animation: tecsito-pop 220ms var(--ease-firm);
  }
  .tecsito-panel-enter-active,
  .tecsito-panel-leave-active {
    transition:
      opacity 180ms ease-out,
      transform 180ms ease-out;
  }
  .tecsito-panel-enter-from,
  .tecsito-panel-leave-to {
    opacity: 0;
    transform: translateY(16px);
  }
  .tecsito-msg-enter-active {
    transition:
      opacity 220ms ease-out,
      transform 220ms ease-out;
  }
  .tecsito-msg-enter-from {
    opacity: 0;
    transform: translateY(8px);
  }
  .assistant-dot {
    animation: assistant-pulse 1s ease-in-out infinite;
  }
}

@keyframes tecsito-pop {
  from {
    transform: scale(0.4);
  }
}

@keyframes assistant-pulse {
  50% {
    opacity: 0.3;
  }
}
</style>
