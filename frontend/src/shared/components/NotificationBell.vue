<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, useId } from 'vue'
import { notificationsApi } from '../api/notifications'
import type { NotificationItem } from '../api/notifications'
import { groupNotifications } from '../realtime/notificationsLogic'
import { toggleDesktop, useNotificationAlerts } from '../realtime/notificationAlerts'
import {
  acquireNotifications,
  releaseNotifications,
  useNotificationsState,
} from '../realtime/notificationsStore'

withDefaults(defineProps<{ onSidebar?: boolean }>(), { onSidebar: false })

const { unread, soundOn, setUnread, refreshCount, toggleSound } = useNotificationsState()

const { desktop } = useNotificationAlerts()

const open = ref(false)
const loading = ref(false)
const saving = ref(false)
const items = ref<NotificationItem[]>([])
const root = ref<HTMLElement | null>(null)
// Identificador único por campana: hay dos montadas (móvil y escritorio).
const panelId = useId()

const visibleGroups = computed(() => groupNotifications(items.value))

async function refreshPanel() {
  loading.value = true
  try {
    const page = await notificationsApi.list({ unread: true, pageSize: 10 })
    items.value = page.items
    setUnread(page.groups.reduce((sum, group) => sum + group.unread, 0) || page.totalCount)
  } catch {
    // Se conserva lo último que se mostró.
  } finally {
    loading.value = false
  }
}

async function togglePanel() {
  open.value = !open.value
  if (open.value) await refreshPanel()
}

async function markRead(item: NotificationItem) {
  if (saving.value || item.readAt) return
  saving.value = true
  try {
    await notificationsApi.markRead(item.id)
    items.value = items.value.filter((i) => i.id !== item.id)
    setUnread(Math.max(0, unread.value - 1))
  } catch {
    // Permanece en la lista para reintentar.
  } finally {
    saving.value = false
  }
}

// Abrir un aviso cuenta como leerlo.
function openItem(item: NotificationItem) {
  open.value = false
  void markRead(item)
}

async function markAllRead() {
  if (saving.value) return
  saving.value = true
  try {
    await notificationsApi.readAll()
    items.value = []
    setUnread(0)
  } catch {
    // Permanece en la lista para reintentar.
  } finally {
    saving.value = false
  }
}

function onDocumentClick(event: MouseEvent) {
  if (!open.value || !root.value) return
  if (!root.value.contains(event.target as Node)) open.value = false
}

function onKeydown(event: KeyboardEvent) {
  if (event.key === 'Escape' && open.value) open.value = false
}

onMounted(() => {
  acquireNotifications()
  void refreshCount()
  document.addEventListener('click', onDocumentClick)
  document.addEventListener('keydown', onKeydown)
})

onBeforeUnmount(() => {
  releaseNotifications()
  document.removeEventListener('click', onDocumentClick)
  document.removeEventListener('keydown', onKeydown)
})
</script>

<template>
  <div ref="root" class="relative">
    <button
      type="button"
      :aria-expanded="open"
      :aria-controls="panelId"
      :aria-label="unread > 0 ? `Notificaciones, ${unread} sin leer` : 'Notificaciones'"
      :class="[
        'relative flex min-h-[44px] min-w-[44px] cursor-pointer items-center justify-center rounded-lg transition-colors duration-150 focus-visible:outline-2',
        onSidebar
          ? 'text-sidebar-foreground hover:bg-sidebar-hover focus-visible:outline-sidebar-foreground'
          : 'text-foreground hover:bg-muted focus-visible:outline-accent',
      ]"
      @click="togglePanel"
    >
      <svg viewBox="0 0 24 24" class="h-5 w-5" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">
        <path d="M18 8a6 6 0 10-12 0c0 7-3 8-3 8h18s-3-1-3-8" />
        <path d="M13.73 21a2 2 0 01-3.46 0" />
      </svg>
      <span
        v-if="unread > 0"
        class="absolute right-1 top-1 flex min-w-[18px] items-center justify-center rounded-full bg-destructive px-1 text-[11px] font-semibold leading-[18px] text-on-destructive tabular-nums"
        aria-live="polite"
      >
        {{ unread > 99 ? '99+' : unread }}
      </span>
    </button>

    <div
      v-if="open"
      :id="panelId"
      :class="[
        'z-40 rounded-xl border border-border bg-card p-3 text-foreground shadow-lg',
        onSidebar
          ? 'fixed left-4 right-4 top-14'
          : 'absolute right-0 z-30 mt-1 w-[min(22rem,calc(100vw-2rem))]',
      ]"
      role="region"
      aria-label="Notificaciones"
    >
      <div class="mb-2 flex items-center justify-between gap-2">
        <h2 class="text-sm font-semibold">Notificaciones</h2>
        <button
          type="button"
          class="cursor-pointer rounded-md px-2 py-1 text-xs text-muted-foreground hover:bg-muted hover:text-foreground focus-visible:outline-2 focus-visible:outline-accent"
          :aria-pressed="soundOn"
          @click="toggleSound"
        >
          Sonido: {{ soundOn ? 'sí' : 'no' }}
        </button>
      </div>

      <div v-if="desktop !== 'unsupported'" class="mb-2 rounded-lg bg-muted px-2 py-1.5 text-xs">
        <p v-if="desktop === 'blocked'" class="text-muted-foreground">
          Los avisos de Windows están bloqueados en este navegador. Permítelos en el candado de la barra de direcciones.
        </p>
        <button
          v-else
          type="button"
          class="min-h-[36px] w-full cursor-pointer rounded-md text-left text-primary hover:underline focus-visible:outline-2 focus-visible:outline-accent"
          :aria-pressed="desktop === 'on'"
          @click="toggleDesktop"
        >
          {{ desktop === 'on' ? 'Avisos de Windows activados. Desactivar' : 'Activar avisos de Windows en este equipo' }}
        </button>
      </div>

      <p v-if="loading" class="py-4 text-center text-sm text-muted-foreground">Cargando…</p>
      <p v-else-if="items.length === 0" class="py-4 text-center text-sm text-muted-foreground">
        No tienes avisos sin leer.
      </p>
      <div v-else class="max-h-80 space-y-3 overflow-y-auto">
        <section v-for="group in visibleGroups" :key="group.type" :aria-label="group.title">
          <h3 class="mb-1 text-xs font-semibold uppercase tracking-wide text-muted-foreground">
            {{ group.title }} ({{ group.unread }})
          </h3>
          <ul class="space-y-1">
            <li v-for="item in group.items" :key="item.id">
              <div class="flex items-start gap-2 rounded-lg border border-border p-2">
                <div class="min-w-0 flex-1">
                  <RouterLink
                    v-if="item.link"
                    :to="item.link"
                    class="block truncate text-sm font-medium text-primary hover:underline focus-visible:outline-2 focus-visible:outline-accent"
                    @click="openItem(item)"
                  >
                    {{ item.title }}
                  </RouterLink>
                  <p v-else class="truncate text-sm font-medium">{{ item.title }}</p>
                  <p v-if="item.body" class="line-clamp-2 text-xs text-muted-foreground">{{ item.body }}</p>
                </div>
                <button
                  type="button"
                  class="shrink-0 cursor-pointer rounded-md px-2 py-1 text-xs text-primary hover:bg-muted focus-visible:outline-2 focus-visible:outline-accent disabled:cursor-wait disabled:opacity-50"
                  :disabled="saving"
                  @click="markRead(item)"
                >
                  Marcar leído
                </button>
              </div>
            </li>
          </ul>
        </section>
      </div>

      <div class="mt-2 flex items-center justify-between gap-2 border-t border-border pt-2">
        <button
          type="button"
          class="cursor-pointer rounded-md px-2 py-1 text-xs text-primary hover:bg-muted focus-visible:outline-2 focus-visible:outline-accent disabled:cursor-not-allowed disabled:opacity-50"
          :disabled="saving || items.length === 0"
          @click="markAllRead"
        >
          Marcar todo como leído
        </button>
        <RouterLink
          to="/notificaciones"
          class="rounded-md px-2 py-1 text-xs font-medium text-primary hover:bg-muted focus-visible:outline-2 focus-visible:outline-accent"
          @click="open = false"
        >
          Ver historial
        </RouterLink>
      </div>
    </div>
  </div>
</template>

<style scoped>
@media (prefers-reduced-motion: reduce) {
  * {
    transition-duration: 0.01ms !important;
  }
}
</style>
