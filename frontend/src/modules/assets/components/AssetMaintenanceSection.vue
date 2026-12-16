<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { ApiError } from '../../../shared/api/http'
import UiButton from '../../../shared/components/UiButton.vue'
import UiLoading from '../../../shared/components/UiLoading.vue'
import { useAuth } from '../../../shared/hooks/useAuth'
import { formatDate } from '../../../shared/utils/format'
import { maintenanceApi, MaintenanceStatusChip, RecordModal, ScheduleModal, StartDirectModal, referenceDate, startMessage } from '../../maintenance'
import type { MaintenanceListItem, PagedResult } from '../../maintenance'
import type { AssetDetail } from '../types'

// Mantenimiento del activo (maintenance.view): lista compacta con enlace al
// detalle, aviso si hay uno EN_CURSO y, con maintenance.manage, las altas
// (registrar algo ya hecho, programar, iniciar ahora). Borrar, editar, las
// acciones del flujo y las evidencias se hacen en el detalle (/maintenance/:id).
const props = defineProps<{ asset: AssetDetail }>()
// changed: iniciar un mantenimiento cambia el estado del activo; la ficha lo recarga.
const emit = defineEmits<{ changed: [] }>()

const { hasPermission } = useAuth()
const canView = computed(() => hasPermission('maintenance.view'))
const canManage = computed(() => hasPermission('maintenance.manage'))
const isDisposed = computed(() => props.asset.statusCode === 'DADO_DE_BAJA')
const canCreate = computed(() => canManage.value && !isDisposed.value)

const page = ref(1)
const list = ref<PagedResult<MaintenanceListItem> | null>(null)
const inProgress = ref<MaintenanceListItem | null>(null)
const listError = ref('')
const notice = ref<{ text: string; id: number } | null>(null)
const creating = ref<'record' | 'schedule' | 'start' | null>(null)

const fixedAsset = computed(() => ({ assetId: props.asset.assetId, inventoryCode: props.asset.inventoryCode }))

// Solo cuenta la última petición (cambiar de página rápido no mezcla resultados).
let requestId = 0
function load() {
  if (!canView.value) return
  const current = ++requestId
  const assetId = props.asset.assetId
  Promise.all([
    maintenanceApi.list({ pageNumber: page.value, pageSize: 10, assetId }),
    maintenanceApi.list({ pageNumber: 1, pageSize: 1, assetId, status: ['EN_CURSO'] }),
  ])
    .then(([items, running]) => {
      if (current !== requestId) return
      listError.value = ''
      list.value = items
      inProgress.value = running.items[0] ?? null
    })
    .catch((err) => {
      if (current === requestId) listError.value = err instanceof ApiError ? err.message : 'No se pudo cargar el historial de mantenimiento.'
    })
}

watch(() => props.asset.assetId, () => {
  page.value = 1
  notice.value = null
})
watch([() => props.asset.assetId, page], load, { immediate: true })

function created(id: number, text: string) {
  creating.value = null
  notice.value = { text, id }
  page.value = 1
  load()
  emit('changed')
}
</script>

<template>
  <section v-if="canView" aria-labelledby="mantenimiento" class="rounded-lg border border-border bg-card p-5">
    <div class="mb-3 flex flex-wrap items-center justify-between gap-2">
      <h2 id="mantenimiento" class="font-display text-base font-semibold text-foreground">Mantenimiento</h2>
      <div v-if="canCreate" class="flex flex-wrap gap-2">
        <UiButton @click="creating = 'record'">Registrar mantenimiento realizado</UiButton>
        <UiButton @click="creating = 'schedule'">Programar</UiButton>
        <UiButton v-if="!inProgress" @click="creating = 'start'">Iniciar ahora</UiButton>
      </div>
    </div>

    <p v-if="notice" role="status" class="mb-3 rounded-md bg-success/10 px-3 py-2 text-sm text-success">
      {{ notice.text }}
      <RouterLink :to="`/maintenance/${notice.id}`" class="ml-1 font-medium underline underline-offset-2">Ver detalle</RouterLink>
    </p>

    <p v-if="inProgress" role="status" class="mb-3 rounded-md bg-warning/10 px-3 py-2 text-sm text-foreground">
      Este equipo tiene un mantenimiento en curso desde el {{ formatDate(inProgress.startedAt) }}.
      <RouterLink :to="`/maintenance/${inProgress.maintenanceRecordId}`" class="ml-1 font-medium text-primary underline underline-offset-2">
        Ver mantenimiento en curso
      </RouterLink>
    </p>

    <div v-if="listError" role="alert" class="mb-3 flex flex-wrap items-center justify-between gap-2 rounded-md bg-destructive/10 px-3 py-2 text-sm text-destructive-ink">
      <span>{{ listError }}</span>
      <UiButton @click="load">Reintentar</UiButton>
    </div>
    <UiLoading v-else-if="!list">Cargando historial…</UiLoading>
    <p v-else-if="list.items.length === 0" class="text-sm text-muted-foreground">Sin mantenimientos registrados.</p>

    <ul v-else class="divide-y divide-border">
      <li v-for="item in list.items" :key="item.maintenanceRecordId" class="flex flex-wrap items-center gap-x-3 gap-y-1 py-2.5 text-sm">
        <span class="font-medium text-foreground">{{ formatDate(referenceDate(item)) }}</span>
        <MaintenanceStatusChip :status="item.status" />
        <span class="text-secondary">{{ item.maintenanceTypeName }}</span>
        <span class="text-secondary">{{ item.performedBy?.fullName ?? 'Sin técnico' }}</span>
        <span v-if="item.nextMaintenanceAt" class="text-xs text-muted-foreground">Próximo: {{ formatDate(item.nextMaintenanceAt) }}</span>
        <RouterLink
          v-if="item.incidentId && hasPermission('incidents.view')"
          :to="`/incidents/${item.incidentId}`"
          class="text-xs text-primary underline-offset-2 hover:underline"
        >
          Incidente #{{ item.incidentId }}
        </RouterLink>
        <span v-else-if="item.incidentId" class="text-xs text-muted-foreground">Incidente #{{ item.incidentId }}</span>
        <RouterLink :to="`/maintenance/${item.maintenanceRecordId}`" class="ml-auto whitespace-nowrap text-primary underline-offset-2 hover:underline">
          Ver detalle<span class="sr-only"> del mantenimiento #{{ item.maintenanceRecordId }}</span>
        </RouterLink>
      </li>
    </ul>

    <nav v-if="list && list.totalPages > 1" class="mt-3 flex items-center gap-2" aria-label="Paginación de mantenimientos">
      <UiButton :disabled="page <= 1" @click="page--">Anterior</UiButton>
      <span class="text-sm text-muted-foreground">Página {{ list.pageNumber }} de {{ list.totalPages }}</span>
      <UiButton :disabled="page >= list.totalPages" @click="page++">Siguiente</UiButton>
    </nav>

    <template v-if="canCreate">
      <RecordModal
        :open="creating === 'record'"
        :asset-id="asset.assetId"
        :inventory-code="asset.inventoryCode"
        @close="creating = null"
        @created="(id: number) => created(id, 'Mantenimiento registrado.')"
      />
      <ScheduleModal
        :open="creating === 'schedule'"
        :fixed-asset="fixedAsset"
        @close="creating = null"
        @created="(id: number) => created(id, 'Mantenimiento programado.')"
      />
      <StartDirectModal
        :open="creating === 'start'"
        :fixed-asset="fixedAsset"
        @close="creating = null"
        @created="(id: number, assetStatusCode: string) => created(id, startMessage(assetStatusCode))"
      />
    </template>
  </section>
</template>
