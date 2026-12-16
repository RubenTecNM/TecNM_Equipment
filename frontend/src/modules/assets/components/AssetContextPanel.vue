<script setup lang="ts">
import { ref, watch } from 'vue'
import { useAuth } from '../../../shared/hooks/useAuth'
import { formatDate } from '../../../shared/utils/format'
import { incidentsApi } from '../../incidents'
import type { IncidentSummary } from '../../incidents'
import { locationsApi } from '../../locations'
import { assetsApi } from '../api'
import { assetStatusView } from '../status'
import type { AssetAssignment, AssetDetail } from '../types'
import AssetTag from '../../../shared/components/AssetTag.vue'

// Contexto del equipo en el detalle de un incidente o ticket: dónde está, quién lo tiene y qué le ha pasado.
// Solo con assets.view (quien lo monta lo verifica); cada parte falla por separado sin tumbar el panel.
// hideIdentity: quien lo monta ya muestra el código y el estado del equipo (detalle de incidente).
const props = defineProps<{ assetId: number; excludeIncidentId?: number; hideIdentity?: boolean }>()

const { hasPermission } = useAuth()
const asset = ref<AssetDetail | null>(null)
const place = ref<string | null>(null)
const holder = ref<AssetAssignment | null>(null)
const history = ref<IncidentSummary[] | null>(null)
const error = ref('')

watch(
  () => props.assetId,
  async (assetId) => {
    error.value = ''
    asset.value = null
    try {
      asset.value = await assetsApi.getById(assetId)
    } catch {
      error.value = 'No se pudieron cargar los datos del equipo.'
      return
    }
    const locationId = asset.value.currentLocationId
    place.value = null
    if (locationId !== null)
      locationsApi.getById(locationId).then((l) => (place.value = l.breadcrumb.join(' › '))).catch(() => (place.value = null))
    assetsApi.getAssignments(assetId).then((list) => (holder.value = list.find((a) => a.isActive) ?? null)).catch(() => (holder.value = null))
    history.value = null
    if (hasPermission('incidents.view'))
      incidentsApi
        .list({ assetId }, 1, 6)
        .then((page) => (history.value = page.items.filter((i) => i.incidentId !== props.excludeIncidentId).slice(0, 5)))
        .catch(() => (history.value = []))
  },
  { immediate: true },
)
</script>

<template>
  <section aria-labelledby="contexto-equipo" class="rounded-lg border border-border bg-card p-5">
    <h2 id="contexto-equipo" class="mb-3 font-display text-base font-semibold text-foreground">El equipo</h2>
    <p v-if="error" role="alert" class="text-sm text-destructive-ink">{{ error }}</p>
    <p v-else-if="!asset" class="text-sm text-muted-foreground">Cargando…</p>
    <template v-else>
      <div v-if="!props.hideIdentity" class="flex flex-wrap items-center gap-2">
        <AssetTag :code="asset.inventoryCode" :to="`/assets/${asset.assetId}`" />
        <span :class="['chip', assetStatusView(asset.statusCode).chip]">{{ asset.statusCode.replace(/_/g, ' ').toLowerCase() }}</span>
      </div>
      <dl :class="[props.hideIdentity ? '' : 'mt-3', 'space-y-2 text-sm']">
        <div v-if="asset.manufacturerName || asset.modelName">
          <dt class="text-muted-foreground">Modelo</dt>
          <dd class="text-foreground">{{ [asset.manufacturerName, asset.modelName].filter(Boolean).join(' ') }}</dd>
        </div>
        <div v-if="asset.serialNumber">
          <dt class="text-muted-foreground">Número de serie</dt>
          <dd class="text-foreground">{{ asset.serialNumber }}</dd>
        </div>
        <div>
          <dt class="text-muted-foreground">Ubicación</dt>
          <dd class="text-foreground">{{ place ?? (asset.currentLocationId === null ? 'Sin ubicación' : '…') }}</dd>
        </div>
        <div>
          <dt class="text-muted-foreground">Lo tiene</dt>
          <dd class="text-foreground">
            {{ holder ? `${holder.assignedToUsername}, desde el ${formatDate(holder.assignedAt)}` : 'Nadie (sin asignación vigente)' }}
          </dd>
        </div>
      </dl>
      <div v-if="history !== null" class="mt-4">
        <h3 class="text-sm font-medium text-foreground">Otros incidentes de este equipo</h3>
        <p v-if="history.length === 0" class="mt-1 text-sm text-muted-foreground">Ninguno.</p>
        <ul v-else class="mt-1 divide-y divide-border">
          <li v-for="i in history" :key="i.incidentId" class="py-1.5 text-sm">
            <RouterLink :to="`/incidents/${i.incidentId}`" class="text-primary underline-offset-2 hover:underline">{{ i.title }}</RouterLink>
            <span class="text-muted-foreground"> ({{ i.statusName.toLowerCase() }})</span>
          </li>
        </ul>
      </div>
    </template>
  </section>
</template>
