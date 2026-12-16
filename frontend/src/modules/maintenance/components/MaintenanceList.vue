<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, useId, watch } from 'vue'
import { ApiError } from '../../../shared/api/http'
import UiButton from '../../../shared/components/UiButton.vue'
import UiLoading from '../../../shared/components/UiLoading.vue'
import { useAuth } from '../../../shared/hooks/useAuth'
import { formatDate, formatNumber } from '../../../shared/utils/format'
import { maintenanceApi } from '../api'
import {
  MAINTENANCE_STATUSES,
  MAINTENANCE_STATUS_LABELS,
  dateRangeError,
  filtersToQuery,
  hasActiveFilters,
  referenceDate,
  toApiFilters,
} from '../logic'
import type { MaintenanceFilters, MaintenanceListItem, MaintenanceStatus, MaintenanceTechnician, PagedResult } from '../types'
import MaintenanceStatusChip from './MaintenanceStatusChip.vue'
import AssetTag from '../../../shared/components/AssetTag.vue'

// Lista paginada (GET /api/maintenance). Los filtros vienen de la URL (prop) y
// cada cambio se emite para que la página haga router.push: así "atrás" y
// recargar conservan la vista. Solo lectura: las acciones van en el detalle.
const props = defineProps<{ filters: MaintenanceFilters }>()
const emit = defineEmits<{ change: [filters: MaintenanceFilters] }>()

const { hasPermission } = useAuth()
const canManage = computed(() => hasPermission('maintenance.manage'))
const ids = { search: useId(), type: useId(), tech: useId(), from: useId(), to: useId() }

const result = ref<PagedResult<MaintenanceListItem> | null>(null)
const loading = ref(false)
const error = ref('')
const types = ref<{ id: number; code: string; name: string }[]>([])
const technicians = ref<MaintenanceTechnician[]>([])

onMounted(() => {
  maintenanceApi.catalogs().then((c) => (types.value = c.maintenanceTypes)).catch(() => (types.value = []))
  // Los técnicos solo se piden con maintenance.manage (el endpoint lo exige).
  if (canManage.value) {
    maintenanceApi.technicians().then((t) => (technicians.value = t)).catch(() => (technicians.value = []))
  }
})

function change(patch: Partial<MaintenanceFilters>, keepPage = false) {
  emit('change', { ...props.filters, ...patch, pageNumber: keepPage ? (patch.pageNumber ?? props.filters.pageNumber) : 1 })
}

const rangeError = computed(() => dateRangeError(props.filters.from, props.filters.to))

// Solo cuenta la última petición (filtrar rápido no mezcla resultados).
let requestId = 0
const retryKey = ref(0)
watch(
  () => `${filtersToQuery(props.filters)}|${retryKey.value}`,
  () => {
    const current = ++requestId
    if (rangeError.value) {
      loading.value = false
      return
    }
    loading.value = true
    maintenanceApi
      .list(toApiFilters(props.filters))
      .then((page) => {
        if (current !== requestId) return
        error.value = ''
        result.value = page
      })
      .catch((err) => {
        if (current === requestId) error.value = err instanceof ApiError ? err.message : 'No se pudo cargar la lista.'
      })
      .finally(() => {
        if (current === requestId) loading.value = false
      })
  },
  { immediate: true },
)

// ---------- Búsqueda con debounce; el cuadro refleja la URL (también con "atrás") ----------
const searchText = ref(props.filters.search ?? '')
let searchTimer: ReturnType<typeof setTimeout> | undefined
watch(
  () => props.filters.search,
  (fromUrl) => {
    // Solo se pisa lo escrito si la URL dice otra cosa (no al llegar el propio cambio).
    if (searchText.value.trim() !== (fromUrl ?? '')) {
      clearTimeout(searchTimer)
      searchText.value = fromUrl ?? ''
    }
  },
)
function onSearchInput(value: string) {
  searchText.value = value
  clearTimeout(searchTimer)
  searchTimer = setTimeout(() => {
    const term = searchText.value.trim()
    if (term !== (props.filters.search ?? '')) change({ search: term || undefined })
  }, 300)
}
onBeforeUnmount(() => clearTimeout(searchTimer))

function toggleStatus(status: MaintenanceStatus, checked: boolean) {
  const current = props.filters.status ?? []
  const next = checked ? [...current, status] : current.filter((s) => s !== status)
  change({ status: next.length ? next : undefined })
}

function numberOrUndefined(value: string): number | undefined {
  return value ? Number(value) : undefined
}

function clearFilters() {
  clearTimeout(searchTimer)
  searchText.value = ''
  emit('change', { pageNumber: 1, pageSize: props.filters.pageSize })
}

const field = 'min-h-[44px] rounded-md border border-border bg-background px-2.5 text-sm text-foreground'
</script>

<template>
  <div class="space-y-4">
    <form class="space-y-3 rounded-lg border border-border bg-card p-4" aria-label="Filtros de mantenimientos" @submit.prevent>
      <div class="flex flex-wrap items-end gap-3">
        <div class="min-w-0 flex-1 sm:max-w-xs">
          <label :for="ids.search" class="mb-1 block text-xs font-medium text-muted-foreground">Buscar</label>
          <input
            :id="ids.search"
            :value="searchText"
            type="search"
            maxlength="200"
            placeholder="Código del activo o descripción"
            :class="[field, 'w-full px-3']"
            @input="onSearchInput(($event.target as HTMLInputElement).value)"
          />
        </div>
        <div>
          <label :for="ids.type" class="mb-1 block text-xs font-medium text-muted-foreground">Tipo</label>
          <select
            :id="ids.type"
            :value="filters.maintenanceTypeId === undefined ? '' : String(filters.maintenanceTypeId)"
            :class="[field, 'cursor-pointer']"
            @change="change({ maintenanceTypeId: numberOrUndefined(($event.target as HTMLSelectElement).value) })"
          >
            <option value="">Todos</option>
            <option v-for="type in types" :key="type.id" :value="String(type.id)">{{ type.name }}</option>
          </select>
        </div>
        <div v-if="canManage">
          <label :for="ids.tech" class="mb-1 block text-xs font-medium text-muted-foreground">Técnico</label>
          <select
            :id="ids.tech"
            :value="filters.performedBy === undefined ? '' : String(filters.performedBy)"
            :class="[field, 'cursor-pointer']"
            @change="change({ performedBy: numberOrUndefined(($event.target as HTMLSelectElement).value) })"
          >
            <option value="">Todos</option>
            <option v-for="tech in technicians" :key="tech.id" :value="String(tech.id)">{{ tech.fullName }}</option>
          </select>
        </div>
        <div>
          <label :for="ids.from" class="mb-1 block text-xs font-medium text-muted-foreground">Desde</label>
          <input :id="ids.from" type="date" :value="filters.from ?? ''" :class="field" @change="change({ from: ($event.target as HTMLInputElement).value || undefined })" />
        </div>
        <div>
          <label :for="ids.to" class="mb-1 block text-xs font-medium text-muted-foreground">Hasta</label>
          <input :id="ids.to" type="date" :value="filters.to ?? ''" :class="field" @change="change({ to: ($event.target as HTMLInputElement).value || undefined })" />
        </div>
      </div>

      <div class="flex flex-wrap items-center gap-x-4 gap-y-2">
        <fieldset class="flex flex-wrap items-center gap-x-4 gap-y-2">
          <legend class="sr-only">Estado</legend>
          <label v-for="status in MAINTENANCE_STATUSES" :key="status" class="flex min-h-[44px] cursor-pointer items-center gap-2 text-sm text-foreground">
            <input
              type="checkbox"
              class="size-4 accent-accent"
              :checked="filters.status?.includes(status) ?? false"
              @change="toggleStatus(status, ($event.target as HTMLInputElement).checked)"
            />
            {{ MAINTENANCE_STATUS_LABELS[status] }}
          </label>
        </fieldset>
        <label class="flex min-h-[44px] cursor-pointer items-center gap-2 text-sm text-foreground">
          <input
            type="checkbox"
            class="size-4 accent-accent"
            :checked="filters.onlyOpen === true"
            @change="change({ onlyOpen: ($event.target as HTMLInputElement).checked || undefined })"
          />
          Solo abiertos (programados y en curso)
        </label>
        <UiButton class="ml-auto" :disabled="!hasActiveFilters(filters) && !searchText" @click="clearFilters">Limpiar filtros</UiButton>
      </div>
    </form>

    <p v-if="rangeError" role="alert" class="rounded-md bg-destructive/10 px-3 py-2 text-sm text-destructive-ink">{{ rangeError }}</p>
    <div v-else-if="error" role="alert" class="flex flex-wrap items-center justify-between gap-2 rounded-md bg-destructive/10 px-3 py-2 text-sm text-destructive-ink">
      <span>{{ error }}</span>
      <UiButton @click="retryKey++">Reintentar</UiButton>
    </div>

    <UiLoading v-if="loading && !result">Cargando mantenimientos…</UiLoading>
    <p v-else-if="result && result.items.length === 0" class="rounded-lg border border-dashed border-border p-6 text-center text-sm text-muted-foreground">
      {{ hasActiveFilters(filters) ? 'Ningún mantenimiento coincide con los filtros.' : 'Aún no hay mantenimientos registrados.' }}
    </p>
    <div v-else-if="result" :class="['overflow-x-auto rounded-lg border border-border bg-card', loading ? 'opacity-60' : '']" :aria-busy="loading">
      <table class="w-full text-left text-sm">
        <thead>
          <tr class="border-b border-border bg-muted">
            <th scope="col" class="px-4 py-2.5 font-semibold text-foreground">Fecha</th>
            <th scope="col" class="px-4 py-2.5 font-semibold text-foreground">Estado</th>
            <th scope="col" class="px-4 py-2.5 font-semibold text-foreground">Activo</th>
            <th scope="col" class="px-4 py-2.5 font-semibold text-foreground">Tipo</th>
            <th scope="col" class="px-4 py-2.5 font-semibold text-foreground">Técnico</th>
            <th scope="col" class="px-4 py-2.5 font-semibold text-foreground"><span class="sr-only">Detalle</span></th>
          </tr>
        </thead>
        <tbody>
          <tr v-for="item in result.items" :key="item.maintenanceRecordId" class="border-b border-border last:border-0">
            <td class="whitespace-nowrap px-4 py-3 text-secondary">{{ formatDate(referenceDate(item)) }}</td>
            <td class="px-4 py-3"><MaintenanceStatusChip :status="item.status" /></td>
            <td class="px-4 py-3">
              <AssetTag :code="item.assetInventoryCode" />
              <span v-if="item.assetHostname" class="block text-xs text-muted-foreground">{{ item.assetHostname }}</span>
              <span v-if="item.assetIsDeleted" class="chip chip-danger mt-1">Activo eliminado</span>
            </td>
            <td class="px-4 py-3 text-secondary">{{ item.maintenanceTypeName }}</td>
            <td class="px-4 py-3 text-secondary">{{ item.performedBy?.fullName ?? '—' }}</td>
            <td class="px-4 py-3 text-right">
              <RouterLink :to="`/maintenance/${item.maintenanceRecordId}`" class="whitespace-nowrap text-primary underline-offset-2 hover:underline">
                Ver detalle<span class="sr-only"> del mantenimiento #{{ item.maintenanceRecordId }}</span>
              </RouterLink>
            </td>
          </tr>
        </tbody>
      </table>
    </div>

    <nav v-if="result && result.totalPages > 1" class="flex items-center justify-between" aria-label="Paginación de mantenimientos">
      <p class="text-sm text-muted-foreground">Página {{ result.pageNumber }} de {{ result.totalPages }} · {{ formatNumber(result.totalCount) }} registros</p>
      <div class="flex gap-2">
        <UiButton :disabled="filters.pageNumber <= 1" @click="change({ pageNumber: filters.pageNumber - 1 }, true)">Anterior</UiButton>
        <UiButton :disabled="filters.pageNumber >= result.totalPages" @click="change({ pageNumber: filters.pageNumber + 1 }, true)">Siguiente</UiButton>
      </div>
    </nav>
  </div>
</template>
