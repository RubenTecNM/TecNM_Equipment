<script setup lang="ts">
import UiBasePage from '../../../shared/components/UiBasePage.vue'
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import UiButton from '../../../shared/components/UiButton.vue'
import { useAuth } from '../../../shared/hooks/useAuth'
import LocationFormModal from '../components/LocationFormModal.vue'
import LocationMap from '../components/LocationMap.vue'
import LocationTreeNode from '../components/LocationTreeNode.vue'
import UiLoading from '../../../shared/components/UiLoading.vue'
import { fetchLocationTypes, locationsApi } from '../api'
import type { LocationItem, LocationTypeItem } from '../types'

type LoadState = 'loading' | 'error' | 'ready'

const state = ref<LoadState>('loading')
const locations = ref<LocationItem[]>([])
const locationTypes = ref<LocationTypeItem[]>([])
const search = ref('')
const debouncedSearch = ref('')
// Se reemplaza el Set completo al cambiar, para que Vue detecte el cambio.
const expanded = ref<Set<number>>(new Set())
// Avisos no fatales (p. ej. fallo al recargar la lista tras guardar).
const error = ref('')
const createForm = ref<{ open: boolean; parentLocationId: number | null }>({ open: false, parentLocationId: null })

// Las acciones de escritura solo las ve ADMIN (locations.manage está asignado a ese rol).
const { hasPermission } = useAuth()
const canManage = computed(() => hasPermission('locations.manage'))

// Vista y nivel del mapa en la URL (?vista=arbol, ?en=<id>) para que "Atrás" del navegador regrese de nivel.
const route = useRoute()
const router = useRouter()
const view = computed(() => (route.query.vista === 'arbol' ? 'tree' : 'map'))
const mapLevel = computed(() => {
  const id = Number(route.query.en)
  return Number.isInteger(id) && id > 0 && locations.value.some((l) => l.locationId === id) ? id : null
})
function setView(next: 'map' | 'tree') {
  router.replace({ query: next === 'tree' ? { vista: 'arbol' } : {} })
}
function openLevel(locationId: number | null) {
  router.push({ query: locationId === null ? {} : { en: String(locationId) } })
}

function loadLocations() {
  state.value = 'loading'
  locationsApi
    .list()
    .then((items) => {
      locations.value = items
      // Raíces expandidas por defecto para ver la estructura del plantel de inmediato.
      expanded.value = new Set(items.filter((item) => item.parentLocationId === null).map((item) => item.locationId))
      state.value = 'ready'
    })
    .catch(() => (state.value = 'error'))
}

onMounted(() => {
  loadLocations()
  fetchLocationTypes()
    .then((types) => (locationTypes.value = types))
    .catch(() => (locationTypes.value = []))
})

// Búsqueda con debounce: evita re-filtrar en cada tecla.
let searchTimer: ReturnType<typeof setTimeout> | undefined
watch(search, (value) => {
  clearTimeout(searchTimer)
  searchTimer = setTimeout(() => (debouncedSearch.value = value.trim().toLowerCase()), 200)
})
onBeforeUnmount(() => clearTimeout(searchTimer))

const typeNameByCode = computed(() => new Map(locationTypes.value.map((type) => [type.code, type.name])))

// Lista plana -> árbol padre/hijo (la API ya ordena por code, el mapa conserva ese orden).
const childrenByParent = computed(() => {
  const map = new Map<number, LocationItem[]>()
  for (const item of locations.value) {
    if (item.parentLocationId === null) continue
    const siblings = map.get(item.parentLocationId)
    if (siblings) siblings.push(item)
    else map.set(item.parentLocationId, [item])
  }
  return map
})

const roots = computed(() => locations.value.filter((item) => item.parentLocationId === null))

// Con búsqueda activa se muestran las coincidencias más sus ancestros (todo
// expandido, sin importar lo que el usuario expandió) y el resto se oculta.
const searchResult = computed<Set<number> | null>(() => {
  const term = debouncedSearch.value
  if (!term) return null
  const byId = new Map(locations.value.map((item) => [item.locationId, item]))
  const visibleIds = new Set<number>()
  for (const item of locations.value) {
    const typeName = typeNameByCode.value.get(item.locationTypeCode) ?? item.locationTypeCode
    const matches =
      item.name.toLowerCase().includes(term) ||
      item.code.toLowerCase().includes(term) ||
      typeName.toLowerCase().includes(term)
    if (!matches) continue
    // Sube por los padres para mantener el contexto del árbol.
    let current: LocationItem | undefined = item
    let guard = 0
    while (current && guard++ < 20) {
      visibleIds.add(current.locationId)
      current = current.parentLocationId !== null ? byId.get(current.parentLocationId) : undefined
    }
  }
  return visibleIds
})

const visibleRoots = computed(() =>
  roots.value.filter((root) => searchResult.value === null || searchResult.value.has(root.locationId)),
)

// Tras guardar: recarga la lista y expande el padre del nodo guardado.
function handleSaved(_locationId: number, parentLocationId: number | null) {
  locationsApi
    .list()
    .then((items) => {
      locations.value = items
      if (parentLocationId !== null) expanded.value = new Set([...expanded.value, parentLocationId])
    })
    .catch(() => (error.value = 'No se pudieron recargar las ubicaciones.'))
}

function toggle(locationId: number) {
  const next = new Set(expanded.value)
  if (next.has(locationId)) next.delete(locationId)
  else next.add(locationId)
  expanded.value = next
}
</script>

<template>
  <UiBasePage class="space-y-4">
    <header class="flex flex-wrap items-center justify-between gap-2">
      <h1 class="font-display text-2xl font-semibold text-foreground">Ubicaciones</h1>
      <div class="flex items-center gap-3">
        <span v-if="state === 'ready'" class="text-sm text-muted-foreground">
          {{ locations.length }} {{ locations.length === 1 ? 'ubicación' : 'ubicaciones' }}
        </span>
        <UiButton
          v-if="canManage && state === 'ready'"
          variant="primary"
          @click="createForm = { open: true, parentLocationId: null }"
        >
          Nueva ubicación
        </UiButton>
      </div>
    </header>

    <p v-if="error" role="alert" class="rounded-md bg-destructive/10 px-3 py-2 text-sm text-destructive-ink">{{ error }}</p>

    <div v-if="state === 'error'" role="alert" class="flex flex-wrap items-center justify-between gap-2 rounded-md bg-destructive/10 px-3 py-2 text-sm text-destructive-ink">
      <span>No se pudieron cargar las ubicaciones.</span>
      <UiButton @click="loadLocations">Reintentar</UiButton>
    </div>

    <UiLoading v-if="state === 'loading'">Cargando ubicaciones…</UiLoading>

    <div v-if="state === 'ready' && locations.length === 0" class="rounded-lg border border-dashed border-border p-8 text-center">
      <p class="font-medium text-foreground">Sin ubicaciones</p>
      <p class="mt-1 text-sm text-muted-foreground">Registra el primer edificio del plantel.</p>
    </div>

    <div v-if="state === 'ready' && locations.length > 0" role="group" aria-label="Forma de ver las ubicaciones" class="inline-flex rounded-md border border-border bg-card p-0.5">
      <button
        v-for="option in [{ key: 'map', label: 'Mapa' }, { key: 'tree', label: 'Árbol' }] as const"
        :key="option.key"
        type="button"
        class="min-h-[40px] rounded px-4 text-sm font-medium"
        :class="view === option.key ? 'bg-primary text-on-primary' : 'text-foreground hover:bg-muted'"
        :aria-pressed="view === option.key"
        @click="setView(option.key)"
      >
        {{ option.label }}
      </button>
    </div>

    <LocationMap
      v-if="state === 'ready' && locations.length > 0 && view === 'map'"
      :locations="locations"
      :current-id="mapLevel"
      :type-name-by-code="typeNameByCode"
      :can-manage="canManage"
      @open="openLevel"
      @add-child="createForm = { open: true, parentLocationId: $event }"
    />

    <div v-if="state === 'ready' && locations.length > 0 && view === 'tree'" class="space-y-3">
      <div>
        <label for="location-search" class="mb-1 block text-sm font-medium text-foreground">Buscar</label>
        <input
          id="location-search"
          v-model="search"
          type="search"
          placeholder="Nombre, código o tipo de ubicación"
          class="min-h-[44px] w-full max-w-md rounded-md border border-border bg-background px-3 text-foreground"
        />
      </div>

      <p
        v-if="searchResult !== null && searchResult.size === 0"
        class="rounded-md border border-dashed border-border px-3 py-2 text-sm text-muted-foreground"
      >
        Sin resultados para «{{ search.trim() }}».
      </p>

      <ul v-else class="space-y-0.5">
        <LocationTreeNode
          v-for="root in visibleRoots"
          :key="root.locationId"
          :item="root"
          :depth="0"
          :children-by-parent="childrenByParent"
          :expanded="expanded"
          :searching="searchResult !== null"
          :visible-ids="searchResult"
          :type-name-by-code="typeNameByCode"
          :can-manage="canManage"
          @toggle="toggle"
          @add-child="createForm = { open: true, parentLocationId: $event }"
        />
      </ul>
    </div>

    <LocationFormModal
      :open="createForm.open"
      mode="create"
      :parent-location-id="createForm.parentLocationId"
      :locations="locations"
      @close="createForm = { ...createForm, open: false }"
      @saved="handleSaved"
      @concurrency-conflict="error = 'Otra persona modificó las ubicaciones. Recarga la página.'"
    />
  </UiBasePage>
</template>
