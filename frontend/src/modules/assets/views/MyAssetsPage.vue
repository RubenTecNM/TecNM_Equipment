<script setup lang="ts">
import UiBasePage from '../../../shared/components/UiBasePage.vue'
import { computed, onMounted, ref } from 'vue'
import { ApiError } from '../../../shared/api/http'
import UiButton from '../../../shared/components/UiButton.vue'
import UiLoading from '../../../shared/components/UiLoading.vue'
import UiModal from '../../../shared/components/UiModal.vue'
import SignaturePad from '../../../shared/components/SignaturePad.vue'
import { downloadFile } from '../../../shared/utils/download'
import { formatDate, formatRelative } from '../../../shared/utils/format'
import { statusClass, statusLabel } from '../../tickets'
import { assetsApi } from '../api'
import { assetStatusView } from '../status'
import type { CustodyVoucher, MyAsset } from '../types'
import AssetTag from '../../../shared/components/AssetTag.vue'

// "Mis equipos": lo que el usuario tiene a su cargo (asignaciones vigentes). El servidor
// devuelve solo lo suyo; desde aquí reporta fallas de su equipo sin ver el inventario completo.
const assets = ref<MyAsset[]>([])
const loading = ref(true)
const error = ref('')

// Vales de resguardo vigentes del usuario: firma el suyo desde aquí (canal "cuenta propia").
const vouchers = ref<CustodyVoucher[]>([])
const pendingCount = computed(() => vouchers.value.filter((v) => v.status === 'PENDIENTE').length)
const signing = ref<CustodyVoucher | null>(null)
const busy = ref(false)
const voucherError = ref('')

const voucherOf = (assetId: number) => vouchers.value.find((v) => v.assetId === assetId) ?? null

async function loadVouchers() {
  try {
    vouchers.value = await assetsApi.myVouchers()
  } catch {
    vouchers.value = []
  }
}

async function voucherAction(action: () => Promise<unknown>, fallback: string) {
  if (busy.value) return
  busy.value = true
  voucherError.value = ''
  try {
    await action()
    signing.value = null
  } catch (e) {
    voucherError.value =
      e instanceof ApiError && e.status === 409
        ? 'Tu vale cambió mientras lo firmabas. Lo recargamos; revísalo e intenta de nuevo.'
        : e instanceof ApiError ? e.message : fallback
  } finally {
    busy.value = false
    await loadVouchers()
  }
}

const sign = (png: string) => voucherAction(() => assetsApi.signVoucher(signing.value!, png), 'No se pudo firmar el vale.')
const viewPdf = (v: CustodyVoucher) =>
  voucherAction(() => downloadFile(assetsApi.voucherPdfPath(v.custodyVoucherId)), 'No se pudo descargar el vale.')

async function load() {
  loading.value = true
  error.value = ''
  try {
    assets.value = await assetsApi.mine()
  } catch (e) {
    error.value = e instanceof ApiError ? e.message : 'No se pudieron cargar tus equipos.'
  } finally {
    loading.value = false
  }
}

onMounted(() => {
  void loadVouchers()
  void load()
})

function title(asset: MyAsset): string {
  return [asset.assetTypeName, asset.manufacturerName, asset.modelName].filter(Boolean).join(' ') || 'Equipo'
}
</script>

<template>
  <UiBasePage class="space-y-5">
    <header>
      <h1 class="font-display text-2xl font-semibold text-foreground">Mis equipos</h1>
      <p class="mt-1 text-sm text-muted-foreground">Los equipos del instituto que tienes a tu cargo. Si alguno falla, repórtalo desde aquí.</p>
    </header>

    <p v-if="pendingCount > 0" role="status" class="rounded-md bg-warning/10 px-3 py-2 text-sm text-foreground">
      Tienes {{ pendingCount }} {{ pendingCount === 1 ? 'vale de resguardo' : 'vales de resguardo' }} por firmar. Revísalo y firma en la tarjeta del equipo.
    </p>
    <p v-if="voucherError" role="alert" class="rounded-md bg-destructive/10 px-3 py-2 text-sm text-destructive-ink">{{ voucherError }}</p>

    <div v-if="error" role="alert" class="flex flex-wrap items-center justify-between gap-2 rounded-md bg-destructive/10 px-3 py-2 text-sm text-destructive-ink">
      <span>{{ error }}</span>
      <UiButton @click="load">Reintentar</UiButton>
    </div>

    <UiLoading v-if="loading">Cargando tus equipos…</UiLoading>

    <div v-else-if="!error && assets.length === 0" class="rounded-lg border border-dashed border-border px-6 py-10 text-center">
      <p class="font-medium text-foreground">No tienes equipos asignados.</p>
      <p class="mx-auto mt-1 max-w-prose text-sm text-muted-foreground">
        Si usas un equipo del instituto, pide al área de cómputo que te lo asigne. Para cualquier otro problema, levanta un ticket.
      </p>
      <UiButton variant="primary" class="mt-4" @click="$router.push('/tickets?nuevo=1')">Levantar un ticket</UiButton>
    </div>

    <ul v-else class="grid gap-4 lg:grid-cols-2">
      <li v-for="asset in assets" :key="asset.assetId">
        <article
          :aria-labelledby="`asset-${asset.assetId}`"
          class="flex h-full flex-col rounded-lg border border-border bg-card p-5"
        >
          <div class="flex flex-wrap items-start justify-between gap-3">
            <div class="min-w-0">
              <h2 :id="`asset-${asset.assetId}`" class="text-lg font-semibold text-foreground">{{ title(asset) }}</h2>
              <p class="mt-1 flex flex-wrap items-center gap-2 text-sm text-muted-foreground">
                <AssetTag :code="asset.inventoryCode" /><template v-if="asset.serialNumber">Serie {{ asset.serialNumber }}</template>
              </p>
            </div>
            <span :class="['shrink-0 chip', assetStatusView(asset.statusCode).chip]">
              {{ asset.statusName }}
            </span>
          </div>

          <dl class="mt-4 grid grid-cols-2 gap-x-4 gap-y-2 text-sm">
            <div>
              <dt class="text-muted-foreground">Ubicación</dt>
              <dd class="text-foreground">{{ asset.locationName ?? 'Sin ubicación registrada' }}</dd>
            </div>
            <div>
              <dt class="text-muted-foreground">A tu cargo desde</dt>
              <dd class="text-foreground">{{ formatDate(asset.assignedAt) }} <span class="text-muted-foreground">({{ asset.assignmentTypeName.toLowerCase() }})</span></dd>
            </div>
          </dl>

          <div v-if="voucherOf(asset.assetId)" class="mt-4 flex flex-wrap items-center gap-2 border-t border-border pt-3 text-sm">
            <span class="font-medium text-foreground">Vale de resguardo</span>
            <span :class="['chip', voucherOf(asset.assetId)!.status === 'PENDIENTE' ? 'chip-warning' : 'chip-success']">
              {{ voucherOf(asset.assetId)!.status === 'PENDIENTE' ? 'Por firmar' : 'Firmado' }}
            </span>
            <span class="ml-auto flex gap-2">
              <UiButton :disabled="busy" @click="viewPdf(voucherOf(asset.assetId)!)">Ver vale</UiButton>
              <UiButton
                v-if="voucherOf(asset.assetId)!.status === 'PENDIENTE'"
                variant="primary"
                :disabled="busy"
                @click="signing = voucherOf(asset.assetId)"
              >
                Firmar
              </UiButton>
            </span>
          </div>

          <div class="mt-4 flex-1 border-t border-border pt-3">
            <h3 class="text-sm font-medium text-foreground">Tus reportes de este equipo</h3>
            <p v-if="asset.tickets.length === 0" class="mt-1 text-sm text-muted-foreground">Aún no has reportado problemas de este equipo.</p>
            <ul v-else class="mt-1.5 space-y-1">
              <li v-for="ticket in asset.tickets" :key="ticket.ticketId">
                <RouterLink
                  :to="`/tickets/${ticket.ticketId}`"
                  class="flex min-h-[44px] items-center justify-between gap-3 rounded-md px-2 text-sm text-foreground hover:bg-muted"
                >
                  <span class="min-w-0 truncate">{{ ticket.title }}</span>
                  <span class="flex shrink-0 items-center gap-2">
                    <span class="text-xs text-muted-foreground">{{ formatRelative(ticket.createdAt) }}</span>
                    <span :class="['chip', statusClass(ticket.status)]">{{ statusLabel(ticket.status, true) }}</span>
                  </span>
                </RouterLink>
              </li>
            </ul>
          </div>

          <UiButton variant="primary" class="mt-4 self-start" @click="$router.push(`/tickets?nuevo=1&assetId=${asset.assetId}`)">
            Reportar problema
          </UiButton>
        </article>
      </li>
    </ul>

    <UiModal :open="signing !== null" title="Firmar vale de resguardo" @close="signing = null">
      <p class="mb-3 text-sm text-secondary">
        Al firmar confirmas que recibiste el equipo {{ signing?.inventoryCode }} y quedas como responsable de su resguardo.
        Revisa el vale antes con "Ver vale".
      </p>
      <SignaturePad v-if="signing" :busy="busy" @signed="sign" @cancel="signing = null" />
    </UiModal>
  </UiBasePage>
</template>
