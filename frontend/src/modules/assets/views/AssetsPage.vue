<script setup lang="ts">
import UiBasePage from '../../../shared/components/UiBasePage.vue'
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { useRoute } from 'vue-router'
import { ApiError } from '../../../shared/api/http'
import UiButton from '../../../shared/components/UiButton.vue'
import UiLoading from '../../../shared/components/UiLoading.vue'
import { useAuth } from '../../../shared/hooks/useAuth'
import { downloadFile } from '../../../shared/utils/download'
import { formatNumber } from '../../../shared/utils/format'
import { assetsApi } from '../api'
import { assetStatusView } from '../status'
import type { AssetFilters, AssetSummary, GetCatalogsResponse, LocationItem, PagedResult } from '../types'
import AssetTag from '../../../shared/components/AssetTag.vue'

const { hasPermission } = useAuth()
const result = ref<PagedResult<AssetSummary> | null>(null)
const catalogs = ref<GetCatalogsResponse | null>(null)
const locations = ref<LocationItem[]>([])
const page = ref(1)
const error = ref('')

const search = ref('')
const debouncedSearch = ref('')
// El panel enlaza con el estado ya elegido (/assets?status=CON_FALLA).
const status = ref(String(useRoute().query.status ?? ''))
const typeId = ref('')
const locationId = ref('')
const includeDisposed = ref(false)
// En pantallas chicas los filtros extra se pliegan; el buscador siempre queda visible.
const filtersOpen = ref(false)

onMounted(() => {
  assetsApi.catalogs().then((c) => (catalogs.value = c)).catch(() => (catalogs.value = null))
  assetsApi.locations().then((l) => (locations.value = l)).catch(() => (locations.value = []))
})

let timer: ReturnType<typeof setTimeout> | undefined
watch(search, (value) => {
  clearTimeout(timer)
  timer = setTimeout(() => (debouncedSearch.value = value.trim()), 250)
})
onBeforeUnmount(() => clearTimeout(timer))
watch([search, status, typeId, locationId, includeDisposed], () => (page.value = 1))

const filters = computed<AssetFilters>(() => ({
  search: debouncedSearch.value || undefined,
  status: status.value || undefined,
  assetTypeId: typeId.value ? Number(typeId.value) : undefined,
  locationId: locationId.value ? Number(locationId.value) : undefined,
  includeDisposed: includeDisposed.value || undefined,
}))
const hasFilters = computed(() => Object.values(filters.value).some((v) => v !== undefined))
const hasExtraFilters = computed(() => !!(typeId.value || locationId.value || includeDisposed.value))
const range = computed(() => {
  const r = result.value
  if (!r || r.totalCount === 0) return ''
  const from = (r.pageNumber - 1) * r.pageSize + 1
  const to = Math.min(r.pageNumber * r.pageSize, r.totalCount)
  return `Mostrando ${formatNumber(from)}–${formatNumber(to)} de ${formatNumber(r.totalCount)}`
})

let requestId = 0
function load() {
  const current = ++requestId
  error.value = ''
  assetsApi
    .list(page.value, 20, filters.value)
    .then((list) => {
      if (current !== requestId) return
      error.value = ''
      result.value = list
    })
    .catch(() => {
      if (current === requestId) error.value = 'No se pudieron cargar los activos.'
    })
}
watch([filters, page], load, { immediate: true })

function clearFilters() {
  search.value = ''
  debouncedSearch.value = ''
  status.value = ''
  typeId.value = ''
  locationId.value = ''
  includeDisposed.value = false
}

const selectClass = 'min-h-[44px] w-full cursor-pointer rounded-md border border-border bg-background px-2.5 text-sm text-foreground'

// Etiquetas con QR: se eligen equipos (se conservan al cambiar de página) y se imprime la hoja.
const MAX_LABELS = 90
const selected = ref<Set<number>>(new Set())
const labelError = ref('')
const printing = ref(false)
const pageSelected = computed(() => !!result.value?.items.length && result.value.items.every((a) => selected.value.has(a.assetId)))
const pagePartial = computed(() => {
  const items = result.value?.items ?? []
  return items.some((a) => selected.value.has(a.assetId)) && !pageSelected.value
})
function toggle(id: number) {
  const next = new Set(selected.value)
  if (!next.delete(id)) next.add(id)
  selected.value = next
}
function togglePage() {
  const next = new Set(selected.value)
  const items = result.value?.items ?? []
  if (pageSelected.value) items.forEach((a) => next.delete(a.assetId))
  else items.forEach((a) => next.add(a.assetId))
  selected.value = next
}
async function printLabels() {
  if (selected.value.size > MAX_LABELS) return void (labelError.value = `Elige a lo más ${MAX_LABELS} equipos (tres hojas).`)
  printing.value = true
  labelError.value = ''
  try {
    await downloadFile(`/api/assets/labels.pdf?${[...selected.value].map((id) => `ids=${id}`).join('&')}`)
  } catch (err) {
    labelError.value = err instanceof ApiError ? err.message : 'No se pudieron generar las etiquetas.'
  } finally {
    printing.value = false
  }
}
</script>

<template>
  <UiBasePage class="space-y-4">
    <header class="flex flex-wrap items-end justify-between gap-3">
      <div>
        <h1 class="font-display text-2xl font-semibold text-foreground">Activos</h1>
        <p class="mt-1 text-sm text-muted-foreground">Todos los equipos del instituto: en qué estado están y dónde.</p>
      </div>
      <span v-if="result" role="status" class="text-sm text-muted-foreground">
        {{ formatNumber(result.totalCount) }} activo{{ result.totalCount === 1 ? '' : 's' }}
      </span>
    </header>

    <div v-if="selected.size" class="flex flex-wrap items-center gap-3 rounded-lg border border-accent/40 bg-muted px-4 py-2.5 text-sm">
      <span class="font-medium text-foreground">{{ selected.size }} {{ selected.size === 1 ? 'equipo elegido' : 'equipos elegidos' }}</span>
      <UiButton variant="primary" :disabled="printing" @click="printLabels">{{ printing ? 'Generando…' : 'Imprimir etiquetas (PDF)' }}</UiButton>
      <UiButton @click="selected = new Set()">Quitar selección</UiButton>
      <p v-if="labelError" role="alert" class="w-full text-destructive-ink">{{ labelError }}</p>
    </div>

    <div role="group" aria-label="Filtrar por estado" class="flex flex-wrap gap-2">
      <button
        v-for="s in [{ code: '', name: 'Todos' }, ...(catalogs?.assetStatuses ?? [])]"
        :key="s.code"
        type="button"
        :aria-pressed="status === s.code"
        :title="s.code ? assetStatusView(s.code).help : undefined"
        :class="[
          'flex min-h-[44px] cursor-pointer items-center gap-2 rounded-lg border px-3.5 text-sm transition-colors duration-150',
          status === s.code ? 'border-primary bg-primary font-semibold text-on-primary' : 'border-border bg-card text-secondary hover:border-accent hover:text-foreground',
        ]"
        @click="status = s.code"
      >
        <span v-if="s.code" :class="['size-2.5 rounded-full ring-2 ring-card', assetStatusView(s.code).fill]" aria-hidden="true" />
        {{ s.name }}
      </button>
    </div>

    <form role="search" aria-label="Filtros de activos" class="rounded-lg border border-border bg-card p-4" @submit.prevent>
      <div class="grid gap-3 sm:grid-cols-2 lg:grid-cols-3">
        <div class="sm:col-span-2 lg:col-span-1">
          <label for="asset-search" class="mb-1 block text-sm font-medium text-foreground">Buscar</label>
          <input
            id="asset-search"
            v-model="search"
            type="search"
            placeholder="Código, serie u hostname"
            title="También busca por la serie de un componente"
            class="min-h-[44px] w-full rounded-md border border-border bg-background px-3 text-sm text-foreground"
          />
        </div>
        <div :class="filtersOpen ? 'block' : 'hidden lg:block'">
          <label for="asset-type" class="mb-1 block text-sm font-medium text-foreground">Tipo</label>
          <select id="asset-type" v-model="typeId" :class="selectClass">
            <option value="">Todos</option>
            <option v-for="t in catalogs?.assetTypes ?? []" :key="t.id" :value="String(t.id)">{{ t.name }}</option>
          </select>
        </div>
        <div :class="filtersOpen ? 'block' : 'hidden lg:block'">
          <label for="asset-location" class="mb-1 block text-sm font-medium text-foreground">Ubicación</label>
          <select id="asset-location" v-model="locationId" :class="selectClass">
            <option value="">Todas</option>
            <option v-for="l in locations" :key="l.locationId" :value="String(l.locationId)">{{ l.name }} ({{ l.code }})</option>
          </select>
        </div>
      </div>
      <div class="mt-3 flex flex-wrap items-center gap-3">
        <button
          type="button"
          :aria-expanded="filtersOpen"
          aria-controls="asset-extra-filters"
          class="inline-flex min-h-[44px] cursor-pointer items-center gap-2 rounded-md border border-border px-3 text-sm text-foreground transition-colors duration-150 hover:bg-muted lg:hidden"
          @click="filtersOpen = !filtersOpen"
        >
          {{ filtersOpen ? 'Ocultar filtros' : 'Más filtros' }}
          <span v-if="!filtersOpen && hasExtraFilters" class="chip chip-info">Activos</span>
        </button>
        <div id="asset-extra-filters" :class="filtersOpen ? 'contents' : 'hidden lg:contents'">
          <label class="flex min-h-[44px] cursor-pointer items-center gap-2 text-sm text-foreground">
            <input v-model="includeDisposed" type="checkbox" class="h-4 w-4 cursor-pointer" :disabled="status !== ''" />
            Incluir dados de baja
          </label>
          <p v-if="status !== ''" class="text-xs text-muted-foreground">Para incluir dados de baja, elige «Todos» en el estado.</p>
        </div>
        <UiButton v-if="hasFilters" @click="clearFilters">Limpiar filtros</UiButton>
      </div>
    </form>

    <div v-if="error" role="alert" class="flex flex-wrap items-center justify-between gap-2 rounded-md bg-destructive/10 px-3 py-2 text-sm text-destructive-ink">
      <span>{{ error }}</span>
      <UiButton @click="load">Reintentar</UiButton>
    </div>

    <UiLoading v-if="!result && !error">Cargando activos…</UiLoading>

    <div v-if="result && result.items.length === 0" class="rounded-lg border border-dashed border-border p-8 text-center">
      <p class="font-medium text-foreground">{{ hasFilters ? 'Sin resultados' : 'Sin activos' }}</p>
      <p class="mt-1 text-sm text-muted-foreground">
        {{ hasFilters ? 'Prueba con otros filtros.' : 'Registra el primer activo del inventario.' }}
      </p>
      <UiButton v-if="hasFilters" class="mt-4" @click="clearFilters">Limpiar filtros</UiButton>
      <RouterLink
        v-else-if="hasPermission('assets.create')"
        to="/bulk-import"
        class="mt-4 inline-flex min-h-[44px] items-center rounded-md bg-accent px-4 text-sm font-medium text-on-accent transition-colors duration-150 hover:bg-accent-hover"
      >
        Cargar activos
      </RouterLink>
    </div>

    <div v-if="result && result.items.length > 0" class="overflow-x-auto rounded-lg border border-border bg-card">
      <table class="w-full text-left text-sm">
        <thead>
          <tr class="border-b border-border bg-muted">
            <th scope="col" class="w-10 px-4 py-2.5">
              <input
                type="checkbox"
                class="h-4 w-4 cursor-pointer accent-accent"
                :checked="pageSelected"
                :indeterminate.prop="pagePartial"
                aria-label="Elegir todos los equipos de esta página para etiquetas"
                @change="togglePage"
              />
            </th>
            <th scope="col" class="px-4 py-2.5 font-semibold text-foreground">Código de inventario</th>
            <th scope="col" class="hidden px-4 py-2.5 font-semibold text-foreground md:table-cell">Tipo</th>
            <th scope="col" class="px-4 py-2.5 font-semibold text-foreground">Estado</th>
            <th scope="col" class="hidden px-4 py-2.5 font-semibold text-foreground lg:table-cell">Ubicación</th>
            <th scope="col" class="hidden px-4 py-2.5 font-semibold text-foreground lg:table-cell">Serie</th>
            <th scope="col" class="hidden px-4 py-2.5 font-semibold text-foreground lg:table-cell">Hostname</th>
          </tr>
        </thead>
        <tbody>
          <tr v-for="asset in result.items" :key="asset.assetId" class="border-b border-border last:border-0">
            <td class="px-4 py-3">
              <input type="checkbox" class="h-4 w-4 cursor-pointer accent-accent" :checked="selected.has(asset.assetId)" :aria-label="`Elegir ${asset.inventoryCode} para etiquetas`" @change="toggle(asset.assetId)" />
            </td>
            <td class="px-4 py-3">
              <AssetTag :code="asset.inventoryCode" :to="`/assets/${asset.assetId}`" />
              <!-- En móvil, tipo y ubicación van bajo el código; en tablet, solo la ubicación (el tipo ya es columna). -->
              <p v-if="asset.assetTypeName || asset.locationName" class="mt-1 text-xs text-muted-foreground lg:hidden">
                <span class="md:hidden">{{ asset.assetTypeName }}<template v-if="asset.locationName"> · </template></span>{{ asset.locationName }}
              </p>
            </td>
            <td class="hidden px-4 py-3 text-secondary md:table-cell">{{ asset.assetTypeName }}</td>
            <td class="px-4 py-3">
              <span :class="['chip', assetStatusView(asset.statusCode).chip]">
                {{ asset.statusName }}
              </span>
            </td>
            <td class="hidden px-4 py-3 text-secondary lg:table-cell">{{ asset.locationName ?? '—' }}</td>
            <td class="hidden px-4 py-3 text-secondary lg:table-cell">{{ asset.serialNumber ?? '—' }}</td>
            <td class="hidden px-4 py-3 text-secondary lg:table-cell">{{ asset.hostname ?? '—' }}</td>
          </tr>
        </tbody>
      </table>
    </div>

    <nav v-if="result && result.totalPages > 1" class="flex flex-wrap items-center justify-between gap-2" aria-label="Paginación de activos">
      <p class="text-sm text-muted-foreground">
        {{ range }} · Página {{ result.pageNumber }} de {{ result.totalPages }}
      </p>
      <div class="flex gap-2">
        <UiButton :disabled="page <= 1" @click="page--">Anterior</UiButton>
        <UiButton :disabled="page >= result.totalPages" @click="page++">Siguiente</UiButton>
      </div>
    </nav>
  </UiBasePage>
</template>
