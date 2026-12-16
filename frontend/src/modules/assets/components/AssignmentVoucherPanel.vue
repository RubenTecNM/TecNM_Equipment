<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { ApiError } from '../../../shared/api/http'
import SignaturePad from '../../../shared/components/SignaturePad.vue'
import UiButton from '../../../shared/components/UiButton.vue'
import UiModal from '../../../shared/components/UiModal.vue'
import { downloadFile } from '../../../shared/utils/download'
import { formatDate } from '../../../shared/utils/format'
import { assetsApi } from '../api'
import type { AssetAssignment, CustodyVoucher } from '../types'

// Vale de resguardo de una asignación: estado, firma en persona, impresión y escaneo (assignments.manage).
const props = defineProps<{ assetId: number; assignment: AssetAssignment; canManage: boolean }>()

const vouchers = ref<CustodyVoucher[]>([])
const error = ref('')
const busy = ref(false)
const signing = ref(false)
const fileInput = ref<HTMLInputElement | null>(null)

const current = computed(() => vouchers.value.find((v) => v.status === 'PENDIENTE' || v.status === 'FIRMADO') ?? null)
const latest = computed(() => current.value ?? vouchers.value.at(-1) ?? null)

const statusLabel: Record<CustodyVoucher['status'], string> = {
  PENDIENTE: 'Vale pendiente de firma',
  FIRMADO: 'Vale firmado',
  CERRADO: 'Vale cerrado',
  CANCELADO: 'Vale cancelado',
}

function howSigned(v: CustodyVoucher) {
  if (v.signMethod === 'FISICO') return `Firmado en papel; subió ${v.witnessedByName ?? '—'}`
  if (v.signChannel === 'CUENTA_PROPIA') return 'Firmado desde su cuenta'
  return `Firmado en presencia de ${v.witnessedByName ?? '—'}`
}

async function load() {
  try {
    vouchers.value = await assetsApi.vouchers(props.assetId, props.assignment.assetAssignmentId)
    error.value = ''
  } catch (err) {
    error.value = err instanceof ApiError ? err.message : 'No se pudo cargar el vale.'
  }
}

watch(() => props.assignment.assetAssignmentId, load, { immediate: true })

async function run(action: () => Promise<unknown>, fallback: string) {
  if (busy.value) return
  busy.value = true
  error.value = ''
  try {
    await action()
    signing.value = false
  } catch (err) {
    error.value =
      err instanceof ApiError && err.status === 409
        ? 'Alguien más actualizó este vale. Recargamos su estado; revisa e intenta de nuevo.'
        : err instanceof ApiError ? err.message : fallback
  } finally {
    busy.value = false
    await load()
  }
}

const sign = (png: string) => run(() => assetsApi.signVoucher(current.value!, png), 'No se pudo firmar el vale.')
const issue = () => run(() => assetsApi.issueVoucher(props.assetId, props.assignment.assetAssignmentId), 'No se pudo generar el vale.')
const pdf = (v: CustodyVoucher) => run(() => downloadFile(assetsApi.voucherPdfPath(v.custodyVoucherId)), 'No se pudo descargar el vale.')

function onScan(e: Event) {
  const input = e.target as HTMLInputElement
  const file = input.files?.[0]
  input.value = ''
  if (file && current.value) void run(() => assetsApi.uploadVoucherScan(current.value!, file), 'No se pudo subir el vale firmado.')
}
</script>

<template>
  <div class="mt-2 w-full rounded-md bg-muted px-3 py-2 text-sm">
    <template v-if="latest">
      <div class="flex flex-wrap items-center gap-x-3 gap-y-1">
        <span :class="['chip', latest.status === 'FIRMADO' ? 'chip-success' : latest.status === 'PENDIENTE' ? 'chip-warning' : 'chip-neutral']">
          {{ statusLabel[latest.status] }}
        </span>
        <span class="text-secondary">Folio {{ latest.custodyVoucherId }}</span>
        <span v-if="latest.reason === 'CAMBIO_COMPONENTES'" class="text-secondary">
          Por cambio de componentes ({{ latest.changesCount }})
        </span>
        <span v-if="latest.signedAt" class="text-secondary">{{ howSigned(latest) }} · {{ formatDate(latest.signedAt) }}</span>
      </div>
      <div class="mt-2 flex flex-wrap gap-2">
        <template v-if="latest.status === 'PENDIENTE' && canManage">
          <UiButton variant="primary" :disabled="busy" @click="signing = true">Firmar aquí</UiButton>
          <UiButton :disabled="busy" @click="pdf(latest)">Imprimir</UiButton>
          <UiButton :disabled="busy" @click="fileInput?.click()">Subir firmado</UiButton>
          <input ref="fileInput" type="file" class="hidden" accept="application/pdf,image/jpeg,image/png" @change="onScan" />
        </template>
        <UiButton v-else :disabled="busy" @click="pdf(latest)">Ver PDF</UiButton>
      </div>
    </template>
    <div v-else-if="assignment.isActive && canManage" class="flex flex-wrap items-center gap-2">
      <span class="text-secondary">Esta asignación no tiene vale de resguardo.</span>
      <UiButton :disabled="busy" @click="issue">Generar vale</UiButton>
    </div>
    <div v-if="error" role="alert" class="mt-2 flex flex-wrap items-center justify-between gap-2 text-destructive-ink">
      <span>{{ error }}</span>
      <UiButton :disabled="busy" @click="load">Reintentar</UiButton>
    </div>

    <UiModal :open="signing" title="Firmar vale de resguardo" @close="signing = false">
      <p class="mb-3 text-sm text-secondary">
        Entrega el dispositivo a {{ assignment.assignedToUsername }} para que firme. Quedarás registrado como testigo.
      </p>
      <SignaturePad v-if="signing" :busy="busy" :signer-name="assignment.assignedToUsername" @signed="sign" @cancel="signing = false" />
    </UiModal>
  </div>
</template>
