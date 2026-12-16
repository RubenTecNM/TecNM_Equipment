<script setup lang="ts">
import { onBeforeUnmount, watch } from 'vue'
import { useRouter } from 'vue-router'
import { notificationsApi } from '../api/notifications'
import { dismissAlert, onAlertOpen, useNotificationAlerts } from '../realtime/notificationAlerts'
import type { AlertView } from '../realtime/notificationsLogic'
import { useNotificationsState } from '../realtime/notificationsStore'

const VISIBLE_MS = 8000

const router = useRouter()
const { alerts } = useNotificationAlerts()
const { refreshCount } = useNotificationsState()
const timers = new Map<string, ReturnType<typeof setTimeout>>()

function open(alert: AlertView) {
  dismissAlert(alert.key)
  if (alert.id !== null) {
    void notificationsApi.markRead(alert.id).then(refreshCount).catch(() => {
      // Sigue como no leído en la campana.
    })
  }
  if (alert.link) void router.push(alert.link)
}

function hold(key: string) {
  clearTimeout(timers.get(key))
  timers.delete(key)
}

// Se quita solo, pero nunca mientras la pantalla está oculta: la persona no lo habría visto.
function startTimer(key: string) {
  hold(key)
  timers.set(key, setTimeout(() => {
    timers.delete(key)
    if (document.visibilityState === 'visible') dismissAlert(key)
    else startTimer(key)
  }, VISIBLE_MS))
}

watch(alerts, (now) => {
  const keys = new Set(now.map((a) => a.key))
  for (const key of [...timers.keys()]) if (!keys.has(key)) hold(key)
  for (const key of keys) if (!timers.has(key)) startTimer(key)
}, { immediate: true })

onAlertOpen(open)
onBeforeUnmount(() => [...timers.keys()].forEach(hold))
</script>

<template>
  <!-- Abajo a la izquierda del contenido: arriba tapaba los botones de la página y abajo a la derecha está el asistente. -->
  <div class="pointer-events-none fixed bottom-20 left-4 right-4 z-50 flex flex-col items-start gap-2 md:bottom-4 md:left-68 md:right-auto md:w-96" role="status" aria-live="polite">
    <TransitionGroup name="alert">
      <div
        v-for="alert in alerts"
        :key="alert.key"
        class="pointer-events-auto flex w-full max-w-sm items-start gap-1 rounded-xl border border-border bg-card p-2 text-foreground shadow-lg"
        @mouseenter="hold(alert.key)"
        @mouseleave="startTimer(alert.key)"
        @focusin="hold(alert.key)"
        @focusout="startTimer(alert.key)"
      >
        <button
          type="button"
          class="min-h-[44px] min-w-0 flex-1 cursor-pointer rounded-lg px-2 py-1 text-left hover:bg-muted focus-visible:outline-2 focus-visible:outline-accent"
          @click="open(alert)"
        >
          <span class="block text-sm font-semibold">{{ alert.title }}</span>
          <span v-if="alert.body" class="line-clamp-2 text-sm text-muted-foreground">{{ alert.body }}</span>
        </button>
        <button
          type="button"
          :aria-label="`Cerrar aviso: ${alert.title}`"
          class="flex size-11 shrink-0 cursor-pointer items-center justify-center rounded-lg text-muted-foreground hover:bg-muted hover:text-foreground focus-visible:outline-2 focus-visible:outline-accent"
          @click="dismissAlert(alert.key)"
        >
          <svg viewBox="0 0 24 24" class="h-4 w-4" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" aria-hidden="true">
            <path d="M6 6l12 12M18 6L6 18" />
          </svg>
        </button>
      </div>
    </TransitionGroup>
  </div>
</template>

<style scoped>
.alert-enter-active,
.alert-leave-active {
  transition: opacity 180ms ease-out, transform 180ms ease-out;
}

.alert-enter-from,
.alert-leave-to {
  opacity: 0;
  transform: translateX(-16px);
}

@media (prefers-reduced-motion: reduce) {
  .alert-enter-active,
  .alert-leave-active {
    transition: none;
  }
}
</style>
