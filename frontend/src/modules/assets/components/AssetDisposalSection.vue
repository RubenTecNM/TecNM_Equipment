<script setup lang="ts">
import { computed, ref, useId, watch } from 'vue'
import { ApiError } from '../../../shared/api/http'
import DocumentList from '../../../shared/components/DocumentList.vue'
import UiButton from '../../../shared/components/UiButton.vue'
import UiField from '../../../shared/components/UiField.vue'
import UiModal from '../../../shared/components/UiModal.vue'
import UiLoading from '../../../shared/components/UiLoading.vue'
import { useAuth } from '../../../shared/hooks/useAuth'
import { downloadFile } from '../../../shared/utils/download'
import { formatDate, todayIso } from '../../../shared/utils/format'
import { maintenanceApi, disposalMaintenanceNotice } from '../../maintenance'
import { assetsApi } from '../api'
import type { AssetDetail, AssetDisposalInfo, GetCatalogsResponse } from '../types'

// Baja formal del activo: si ya está dado de baja muestra el acta; si no,
// ofrece el botón (assets.delete). Las precondiciones (incidentes abiertos,
// asignación activa, mantenimiento en curso) las valida el servidor y llegan
// como mensaje. Con maintenance.view, al abrir el modal se avisa antes de
// confirmar: un EN_CURSO bloquea y los PROGRAMADOS se cancelarán.
const props = defineProps<{
  asset: AssetDetail
  catalogs: GetCatalogsResponse | null
}>()

const emit = defineEmits<{ changed: []; conflict: [] }>()

const { hasPermission } = useAuth()
const canDispose = computed(() => hasPermission('assets.delete'))
const isDisposed = computed(() => props.asset.statusCode === 'DADO_DE_BAJA')

const reasonFieldId = useId()
const folioFieldId = useId()
const dateFieldId = useId()
const dictamenFieldId = useId()

const disposal = ref<AssetDisposalInfo | null>(null)
const disposalError = ref('')
const loadingDisposal = ref(false)
const open = ref(false)
const reasonId = ref('')
const folio = ref('')
const disposedAt = ref('')
const dictamen = ref('')
const saving = ref(false)
const error = ref('')

const today = todayIso

type Notice = ReturnType<typeof disposalMaintenanceNotice>
const maintenance = ref<Notice | null>(null)
const checkingMaintenance = ref(false)
let maintenanceRequest = 0

// Sin maintenance.view no se consulta (el backend decide igual).
function checkMaintenance() {
  maintenance.value = null
  if (!hasPermission('maintenance.view')) return
  const current = ++maintenanceRequest
  checkingMaintenance.value = true
  maintenanceApi
    .list({ pageNumber: 1, pageSize: 100, assetId: props.asset.assetId, status: ['EN_CURSO', 'PROGRAMADO'] })
    .then((page) => current === maintenanceRequest && (maintenance.value = disposalMaintenanceNotice(page.items)))
    .catch(() => current === maintenanceRequest && (maintenance.value = null))
    .finally(() => current === maintenanceRequest && (checkingMaintenance.value = false))
}

function loadDisposal() {
  disposalError.value = ''
  loadingDisposal.value = true
  assetsApi
    .disposal(props.asset.assetId)
    .then((d) => (disposal.value = d))
    .catch((err) => (disposalError.value = err instanceof ApiError ? err.message : 'No se pudieron cargar los datos de la baja.'))
    .finally(() => (loadingDisposal.value = false))
}

watch(
  isDisposed,
  (disposed) => {
    disposal.value = null
    disposalError.value = ''
    if (disposed) loadDisposal()
  },
  { immediate: true },
)

function openForm() {
  reasonId.value = ''
  folio.value = ''
  disposedAt.value = today()
  dictamen.value = ''
  error.value = ''
  open.value = true
  checkMaintenance()
}

async function submit() {
  if (saving.value) return
  error.value = ''
  if (maintenance.value?.blocked) return
  if (!reasonId.value || !folio.value.trim()) {
    error.value = 'El motivo y el folio del acta son obligatorios.'
    return
  }
  saving.value = true
  try {
    await assetsApi.dispose(props.asset.version, {
      assetId: props.asset.assetId,
      disposalReasonId: Number(reasonId.value),
      folio: folio.value.trim(),
      dictamen: dictamen.value.trim() || undefined,
      disposedAt: disposedAt.value || undefined,
    })
    open.value = false
    emit('changed')
  } catch (err) {
    if (err instanceof ApiError && err.status === 409) {
      open.value = false
      emit('conflict')
      return
    }
    error.value = err instanceof ApiError ? err.message : 'No se pudo registrar la baja.'
  } finally {
    saving.value = false
  }
}

const fieldClass = 'min-h-[44px] w-full rounded-md border border-border bg-background px-3 text-foreground'

// Acta generada por el servidor con los datos de la baja; la firmada se sube abajo.
const downloading = ref(false)
const actError = ref('')
async function downloadAct() {
  if (!disposal.value) return
  downloading.value = true
  actError.value = ''
  try {
    await downloadFile(`/api/disposals/${disposal.value.assetDisposalId}/act.pdf`)
  } catch (err) {
    actError.value = err instanceof ApiError ? err.message : 'No se pudo generar el acta.'
  } finally {
    downloading.value = false
  }
}
</script>

<template>
  <section v-if="isDisposed" aria-labelledby="baja-formal" class="space-y-4 rounded-lg border border-border bg-card p-5">
    <div class="flex flex-wrap items-center justify-between gap-2">
      <h2 id="baja-formal" class="font-display text-base font-semibold text-foreground">Baja formal</h2>
      <UiButton v-if="disposal" :disabled="downloading" @click="downloadAct">{{ downloading ? 'Generando…' : 'Descargar acta (PDF)' }}</UiButton>
    </div>
    <p v-if="actError" role="alert" class="rounded-md bg-destructive/10 px-3 py-2 text-sm text-destructive-ink">{{ actError }}</p>
    <div v-if="disposalError" role="alert" class="flex flex-wrap items-center justify-between gap-2 rounded-md bg-destructive/10 px-3 py-2 text-sm text-destructive-ink">
      <span>{{ disposalError }}</span>
      <UiButton :disabled="loadingDisposal" @click="loadDisposal">Reintentar</UiButton>
    </div>
    <UiLoading v-else-if="!disposal">Cargando datos de la baja…</UiLoading>
    <dl v-else class="grid gap-x-8 gap-y-3 sm:grid-cols-2">
      <UiField label="Folio del acta" :value="disposal.folio" />
      <UiField label="Motivo" :value="disposal.reasonName" />
      <UiField label="Fecha de baja" :value="formatDate(disposal.disposedAt)" />
      <UiField label="Registró" :value="disposal.createdByUsername" />
      <div class="sm:col-span-2">
        <UiField label="Dictamen" :value="disposal.dictamen" multiline />
      </div>
    </dl>
    <!-- El acta firmada solo la ve y la sube quien da de baja (assets.delete). -->
    <DocumentList
      v-if="disposal && canDispose"
      owner-type="ASSET_DISPOSAL"
      :owner-id="disposal.assetDisposalId"
      title="Acta firmada"
      empty-text="Aún no se adjunta el acta firmada (PDF)."
      can-upload
      can-delete
    />
  </section>

  <section v-else-if="canDispose" aria-labelledby="dar-de-baja" class="rounded-lg border border-border bg-card p-5">
    <h2 id="dar-de-baja" class="font-display text-base font-semibold text-foreground">Baja del activo</h2>
    <p class="mt-1 text-sm text-muted-foreground">
      Requiere folio del acta y que el activo no tenga incidentes abiertos ni una asignación sin devolver. Es definitiva.
    </p>
    <UiButton variant="danger" class="mt-3" @click="openForm">Dar de baja</UiButton>

    <UiModal :open="open" :title="`Dar de baja ${asset.inventoryCode}`" @close="open = false">
      <form novalidate class="space-y-3" @submit.prevent="submit">
        <div>
          <label :for="reasonFieldId" class="mb-1 block text-sm font-medium text-foreground">Motivo</label>
          <select :id="reasonFieldId" v-model="reasonId" :class="[fieldClass, 'cursor-pointer px-2.5']">
            <option value="">Selecciona un motivo</option>
            <option v-for="r in catalogs?.disposalReasons ?? []" :key="r.id" :value="String(r.id)">{{ r.name }}</option>
          </select>
        </div>
        <div class="grid gap-3 sm:grid-cols-2">
          <div>
            <label :for="folioFieldId" class="mb-1 block text-sm font-medium text-foreground">Folio del acta</label>
            <input :id="folioFieldId" v-model="folio" type="text" maxlength="100" :class="fieldClass" placeholder="Folio oficial" />
          </div>
          <div>
            <label :for="dateFieldId" class="mb-1 block text-sm font-medium text-foreground">Fecha de baja</label>
            <input :id="dateFieldId" v-model="disposedAt" type="date" :max="today()" :class="fieldClass" />
          </div>
        </div>
        <div>
          <label :for="dictamenFieldId" class="mb-1 block text-sm font-medium text-foreground">
            Dictamen <span class="font-normal text-muted-foreground">(opcional)</span>
          </label>
          <textarea :id="dictamenFieldId" v-model="dictamen" rows="3" maxlength="4000" class="w-full rounded-md border border-border bg-background px-3 py-2 text-foreground" />
        </div>
        <p class="text-sm text-muted-foreground">Después podrás adjuntar el acta firmada en PDF.</p>
        <p v-if="checkingMaintenance" class="text-sm text-muted-foreground">Revisando mantenimientos del equipo…</p>
        <p v-if="maintenance?.blocked" role="alert" class="rounded-md bg-destructive/10 px-3 py-2 text-sm text-destructive-ink">
          {{ maintenance.blockMessage }}
          <RouterLink :to="`/maintenance/${maintenance.inProgressId}`" class="ml-1 font-medium underline underline-offset-2">Ver mantenimiento en curso</RouterLink>
        </p>
        <p v-if="maintenance?.scheduledMessage" role="status" class="rounded-md bg-warning/10 px-3 py-2 text-sm text-foreground">
          {{ maintenance.scheduledMessage }}
        </p>
        <p v-if="error" role="alert" class="rounded-md bg-destructive/10 px-3 py-2 text-sm text-destructive-ink">{{ error }}</p>
        <div class="flex justify-end gap-2">
          <UiButton :disabled="saving" @click="open = false">Cancelar</UiButton>
          <UiButton type="submit" variant="danger" :disabled="saving || checkingMaintenance || maintenance?.blocked === true">{{ saving ? 'Registrando…' : 'Confirmar baja' }}</UiButton>
        </div>
      </form>
    </UiModal>
  </section>
</template>
