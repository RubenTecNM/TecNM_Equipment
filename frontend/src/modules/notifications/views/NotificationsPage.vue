<script setup lang="ts">
import { computed, onMounted, ref, watch } from 'vue'
import UiBasePage from '../../../shared/components/UiBasePage.vue'
import { notificationsApi } from '../../../shared/api/notifications'
import type { NotificationItem } from '../../../shared/api/notifications'
import { HISTORY_PAGE_SIZE, groupNotifications } from '../../../shared/realtime/notificationsLogic'

const items = ref<NotificationItem[]>([])
const groups = ref<{ type: string; unread: number }[]>([])
const filterType = ref('')
const pageNumber = ref(1)
const totalCount = ref(0)
const loading = ref(false)
const saving = ref(false)
const error = ref('')

const totalPages = computed(() => Math.max(1, Math.ceil(totalCount.value / HISTORY_PAGE_SIZE)))
const groupedItems = computed(() => groupNotifications(items.value))

const typeOptions = computed(() =>
  groups.value.map((group) => ({ value: group.type, label: globalTitle(group.type) })),
)

function globalTitle(type: string): string {
  return groupNotifications([{ type }])[0]?.title ?? 'Avisos'
}

async function load() {
  loading.value = true
  error.value = ''
  try {
    const page = await notificationsApi.list({
      type: filterType.value || undefined,
      pageNumber: pageNumber.value,
      pageSize: HISTORY_PAGE_SIZE,
    })
    items.value = page.items
    groups.value = page.groups
    totalCount.value = page.totalCount
  } catch (e) {
    error.value = e instanceof Error ? e.message : 'No se pudieron cargar los avisos.'
  } finally {
    loading.value = false
  }
}

async function markRead(item: NotificationItem) {
  if (saving.value || item.readAt) return
  saving.value = true
  try {
    await notificationsApi.markRead(item.id)
    item.readAt = new Date().toISOString()
    groups.value = groups.value
      .map((group) => (group.type === item.type ? { ...group, unread: Math.max(0, group.unread - 1) } : group))
      .filter((group) => group.unread > 0)
  } catch (e) {
    error.value = e instanceof Error ? e.message : 'No se pudo marcar el aviso.'
  } finally {
    saving.value = false
  }
}

async function markAllRead() {
  if (saving.value) return
  saving.value = true
  try {
    await notificationsApi.readAll(filterType.value || undefined)
    await load()
  } catch (e) {
    error.value = e instanceof Error ? e.message : 'No se pudieron marcar los avisos.'
  } finally {
    saving.value = false
  }
}

function goToPage(page: number) {
  pageNumber.value = Math.min(Math.max(1, page), totalPages.value)
  void load()
}

watch(filterType, () => {
  pageNumber.value = 1
  void load()
})

onMounted(load)
</script>

<template>
  <UiBasePage :fluid="false">
    <div class="mb-4 flex flex-wrap items-end justify-between gap-3">
      <div>
        <h1 class="font-display text-2xl font-semibold text-foreground">Notificaciones</h1>
        <p class="text-sm text-muted-foreground">Historial de tus avisos.</p>
      </div>
      <div class="flex flex-wrap items-center gap-2">
        <label class="text-sm text-muted-foreground" for="notifications-filter">Tipo</label>
        <select
          id="notifications-filter"
          v-model="filterType"
          class="min-h-[44px] rounded-lg border border-border bg-card px-3 text-sm text-foreground focus-visible:outline-2 focus-visible:outline-accent"
        >
          <option value="">Todos</option>
          <option v-for="option in typeOptions" :key="option.value" :value="option.value">
            {{ option.label }}
          </option>
        </select>
        <button
          type="button"
          class="min-h-[44px] cursor-pointer rounded-lg border border-border bg-card px-4 text-sm text-primary hover:bg-muted focus-visible:outline-2 focus-visible:outline-accent disabled:cursor-wait disabled:opacity-50"
          :disabled="saving || totalCount === 0"
          @click="markAllRead"
        >
          Marcar todo como leído
        </button>
      </div>
    </div>

    <div v-if="error" role="alert" class="mb-3 flex flex-wrap items-center justify-between gap-2 rounded-lg border border-destructive/40 bg-card p-3 text-sm text-destructive-ink">
      <span>{{ error }}</span>
      <button type="button" class="min-h-[44px] cursor-pointer font-medium underline" @click="load">Reintentar</button>
    </div>

    <div v-if="loading" class="py-8 text-center text-sm text-muted-foreground">Cargando…</div>
    <p v-else-if="items.length === 0" class="rounded-xl border border-border bg-card p-6 text-center text-sm text-muted-foreground">
      No tienes notificaciones.
    </p>
    <div v-else class="space-y-6">
      <section v-for="group in groupedItems" :key="group.type" :aria-label="group.title">
        <h2 class="mb-2 font-display text-lg font-semibold text-foreground">{{ group.title }}</h2>
        <ul class="space-y-2">
          <li
            v-for="item in group.items"
            :key="item.id"
            :class="[
              'flex flex-wrap items-start gap-3 rounded-xl border p-3',
              item.readAt ? 'border-border bg-card' : 'border-accent/50 bg-card',
            ]"
          >
            <div class="min-w-0 flex-1">
              <div class="flex flex-wrap items-center gap-2">
                <span v-if="!item.readAt" class="rounded-full bg-accent px-2 py-0.5 text-[11px] font-semibold text-on-accent">Nuevo</span>
                <RouterLink
                  v-if="item.link"
                  :to="item.link"
                  class="font-medium text-primary hover:underline focus-visible:outline-2 focus-visible:outline-accent"
                  @click="markRead(item)"
                >
                  {{ item.title }}
                </RouterLink>
                <span v-else class="font-medium text-foreground">{{ item.title }}</span>
              </div>
              <p v-if="item.body" class="mt-1 text-sm text-muted-foreground">{{ item.body }}</p>
              <p class="mt-1 text-xs text-muted-foreground">
                {{ new Date(item.createdAt).toLocaleString('es-MX') }}
              </p>
            </div>
            <button
              v-if="!item.readAt"
              type="button"
              class="min-h-[36px] cursor-pointer rounded-lg px-3 text-sm text-primary hover:bg-muted focus-visible:outline-2 focus-visible:outline-accent disabled:cursor-wait disabled:opacity-50"
              :disabled="saving"
              @click="markRead(item)"
            >
              Marcar leído
            </button>
          </li>
        </ul>
      </section>

      <nav v-if="totalPages > 1" class="flex items-center justify-between gap-2" aria-label="Paginación">
        <button
          type="button"
          class="min-h-[44px] cursor-pointer rounded-lg border border-border bg-card px-4 text-sm text-primary hover:bg-muted focus-visible:outline-2 focus-visible:outline-accent disabled:cursor-not-allowed disabled:opacity-50"
          :disabled="pageNumber <= 1"
          @click="goToPage(pageNumber - 1)"
        >
          Anterior
        </button>
        <span class="text-sm text-muted-foreground">Página {{ pageNumber }} de {{ totalPages }}</span>
        <button
          type="button"
          class="min-h-[44px] cursor-pointer rounded-lg border border-border bg-card px-4 text-sm text-primary hover:bg-muted focus-visible:outline-2 focus-visible:outline-accent disabled:cursor-not-allowed disabled:opacity-50"
          :disabled="pageNumber >= totalPages"
          @click="goToPage(pageNumber + 1)"
        >
          Siguiente
        </button>
      </nav>
    </div>
  </UiBasePage>
</template>
