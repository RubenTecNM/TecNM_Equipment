<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { ApiError } from '../../../shared/api/http'
import UiLoading from '../../../shared/components/UiLoading.vue'
import { formatDate, todayIso } from '../../../shared/utils/format'
import { maintenanceApi } from '../api'
import { SCHEDULE_WINDOWS, daysUntil, dueLabel, scheduleSections } from '../logic'
import type { ScheduleRow, ScheduleSection, ScheduleWindow } from '../logic'
import type { MaintenanceSchedule } from '../types'
import MaintenanceStatusChip from './MaintenanceStatusChip.vue'
import AssetTag from '../../../shared/components/AssetTag.vue'

// Calendario (GET /api/maintenance/schedule): solo lectura. La ventana vive en la URL.
const props = defineProps<{ days: ScheduleWindow }>()
const emit = defineEmits<{ 'update:days': [days: ScheduleWindow] }>()

const schedule = ref<MaintenanceSchedule | null>(null)
const error = ref('')
const today = todayIso()

// Solo cuenta la última petición (cambiar la ventana rápido no mezcla resultados).
let requestId = 0
function load(days = props.days) {
  const current = ++requestId
  schedule.value = null
  error.value = ''
  maintenanceApi
    .schedule(days)
    .then((result) => {
      if (current === requestId) schedule.value = result
    })
    .catch((err) => {
      if (current === requestId) error.value = err instanceof ApiError ? err.message : 'No se pudo cargar el calendario.'
    })
}
watch(() => props.days, (days) => load(days), { immediate: true })

const sections = computed(() => (schedule.value ? scheduleSections(schedule.value) : []))

// Se muestra por partes: con cientos de registros la página sería interminable.
const PAGE = 12
const shown = ref<Record<string, number>>({})
watch(() => props.days, () => (shown.value = {}))
function visibleItems(section: ScheduleSection): ScheduleRow[] {
  return section.items.slice(0, shown.value[section.key] ?? PAGE)
}
function remaining(section: ScheduleSection): number {
  return section.items.length - visibleItems(section).length
}
function showMore(key: string) {
  shown.value[key] = (shown.value[key] ?? PAGE) + PAGE
}

function dueClass(row: ScheduleRow): string {
  if (!row.dueAt) return 'chip-neutral'
  const days = daysUntil(row.dueAt, today)
  if (days < 0) return 'chip-danger'
  return days <= 7 ? 'chip-alert' : 'chip-neutral'
}
</script>

<template>
  <div class="space-y-5">
    <div class="flex flex-wrap items-center justify-between gap-3">
      <p class="text-sm text-muted-foreground">Programados vencidos y próximos, y preventivos cuya próxima fecha llega sin nada programado.</p>
      <label class="flex items-center gap-2 text-sm text-foreground">
        Próximos
        <select
          :value="days"
          class="min-h-[44px] cursor-pointer rounded-md border border-border bg-background px-2.5 text-sm"
          @change="emit('update:days', Number(($event.target as HTMLSelectElement).value) as ScheduleWindow)"
        >
          <option v-for="window in SCHEDULE_WINDOWS" :key="window" :value="window">{{ window }} días</option>
        </select>
      </label>
    </div>

    <div v-if="error" role="alert" class="flex flex-wrap items-center justify-between gap-2 rounded-md bg-destructive/10 px-3 py-2 text-sm text-destructive-ink">
      <span>{{ error }}</span>
      <button type="button" class="min-h-[44px] cursor-pointer font-medium underline" @click="load()">Reintentar</button>
    </div>
    <UiLoading v-else-if="!schedule">Cargando calendario…</UiLoading>

    <template v-else>
      <section
        v-for="section in sections"
        :key="section.key"
        :aria-labelledby="`cal-${section.key}`"
        class="rounded-lg border border-border bg-card p-5"
      >
        <h2 :id="`cal-${section.key}`" class="mb-3 flex items-center gap-2 font-display text-base font-semibold text-foreground">
          {{ section.title }}
          <span :class="['chip', section.key === 'overdue' && section.count > 0 ? 'chip-danger' : 'chip-neutral']">{{ section.count }}</span>
        </h2>
        <p v-if="section.items.length === 0" class="text-sm text-muted-foreground">{{ section.emptyText }}</p>
        <ul v-else class="divide-y divide-border">
          <li v-for="row in visibleItems(section)" :key="row.item.maintenanceRecordId" class="flex flex-wrap items-center gap-x-4 gap-y-1 py-2.5 text-sm">
            <AssetTag :code="row.item.assetInventoryCode" :to="`/maintenance/${row.item.maintenanceRecordId}`" />
            <span v-if="row.item.assetHostname" class="text-xs text-muted-foreground">{{ row.item.assetHostname }}</span>
            <span v-if="row.item.assetIsDeleted" class="chip chip-danger">Activo eliminado</span>
            <span class="text-secondary">{{ row.item.maintenanceTypeName }}</span>
            <span class="text-secondary">{{ formatDate(row.dueAt) }}</span>
            <span :class="['chip', dueClass(row)]">{{ dueLabel(row.dueAt, today) }}</span>
            <template v-if="section.key === 'dueWithoutSchedule'">
              <span class="text-muted-foreground">último: {{ formatDate(row.item.performedAt) }}</span>
            </template>
            <MaintenanceStatusChip v-else :status="row.item.status" />
            <span v-if="row.item.performedBy" class="text-xs text-muted-foreground">{{ row.item.performedBy.fullName }}</span>
          </li>
        </ul>
        <button
          v-if="remaining(section) > 0"
          type="button"
          class="mt-3 min-h-[44px] w-full cursor-pointer rounded-md border border-border bg-card px-3 text-sm font-medium text-primary transition-colors duration-150 hover:bg-muted"
          @click="showMore(section.key)"
        >
          Mostrar más (quedan {{ remaining(section) }})
        </button>
      </section>
    </template>
  </div>
</template>
