<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { RouterLink, useRoute } from 'vue-router'
import { ApiError } from '../../../shared/api/http'
import UiBasePage from '../../../shared/components/UiBasePage.vue'
import UiButton from '../../../shared/components/UiButton.vue'
import UiLoading from '../../../shared/components/UiLoading.vue'
import { downloadFile } from '../../../shared/utils/download'
import { formatDate } from '../../../shared/utils/format'
import { usersApi } from '../api'
import type { UserCustody, UserCustodyVoucher } from '../types'

// Todo lo de un usuario con relación a equipos, en un lugar: lo que tiene asignado, su vale de resguardo y lo que ya devolvió.
const route = useRoute()
const userId = computed(() => Number(route.params.userId))
const data = ref<UserCustody | null>(null)
const error = ref('')
const downloading = ref<number | null>(null)

const statusLabel: Record<UserCustodyVoucher['status'], string> = {
  PENDIENTE: 'Pendiente de firma',
  FIRMADO: 'Firmado',
  CERRADO: 'Cerrado',
  CANCELADO: 'Cancelado',
}
const statusChip: Record<UserCustodyVoucher['status'], string> = {
  PENDIENTE: 'chip-warning',
  FIRMADO: 'chip-success',
  CERRADO: 'chip-neutral',
  CANCELADO: 'chip-neutral',
}

// El vale vigente (pendiente o firmado); si no hay, el más reciente.
function currentVoucher(vouchers: UserCustodyVoucher[]): UserCustodyVoucher | null {
  return vouchers.find((v) => v.status === 'PENDIENTE' || v.status === 'FIRMADO') ?? vouchers[0] ?? null
}

const pending = computed(() => data.value?.assets.filter((a) => currentVoucher(a.vouchers)?.status === 'PENDIENTE').length ?? 0)

async function load() {
  data.value = null
  error.value = ''
  try {
    data.value = await usersApi.custody(userId.value)
  } catch (e) {
    error.value = e instanceof ApiError ? e.message : 'No se pudo cargar la información del usuario.'
  }
}
watch(userId, load, { immediate: true })

async function pdf(v: UserCustodyVoucher) {
  downloading.value = v.custodyVoucherId
  error.value = ''
  try {
    await downloadFile(usersApi.voucherPdfPath(v.custodyVoucherId))
  } catch (e) {
    error.value = e instanceof ApiError ? e.message : 'No se pudo descargar el vale.'
  } finally {
    downloading.value = null
  }
}
</script>

<template>
  <UiBasePage class="space-y-4">
    <RouterLink :to="{ name: 'users' }" class="inline-flex min-h-[44px] items-center text-sm text-primary underline-offset-2 hover:underline">← Usuarios</RouterLink>

    <div v-if="error" role="alert" class="flex flex-wrap items-center justify-between gap-2 rounded-md bg-destructive/10 px-3 py-2 text-sm text-destructive-ink">
      <span>{{ error }}</span>
      <UiButton @click="load">Reintentar</UiButton>
    </div>
    <UiLoading v-if="!data && !error">Cargando usuario…</UiLoading>

    <template v-if="data">
      <header>
        <h1 class="font-display text-2xl font-semibold text-foreground">{{ data.fullName }}</h1>
        <p class="mt-1 text-sm text-muted-foreground">{{ data.username }}, {{ data.email }}</p>
        <p class="mt-1 text-sm text-muted-foreground">{{ data.roleName }} · <span class="capitalize">{{ data.status }}</span></p>
      </header>

      <section aria-labelledby="custody-assets" class="space-y-2">
        <h2 id="custody-assets" class="font-display text-lg font-semibold text-foreground">
          Equipos asignados ({{ data.assets.length }})
          <span v-if="pending" class="chip chip-warning ml-2 align-middle text-xs">{{ pending }} vale(s) sin firmar</span>
        </h2>
        <p v-if="data.assets.length === 0" class="text-sm text-muted-foreground">No tiene equipos asignados.</p>
        <template v-else>
          <!-- En móvil, una tarjeta por equipo con los mismos datos de la tabla. -->
          <ul class="space-y-3 md:hidden">
            <li v-for="a in data.assets" :key="a.assetAssignmentId" class="rounded-lg border border-border bg-card p-4 text-sm">
              <div class="flex flex-wrap items-start justify-between gap-2">
                <div class="min-w-0">
                  <RouterLink :to="{ name: 'asset-detail', params: { assetId: a.assetId } }" class="font-medium text-primary hover:underline">{{ a.inventoryCode }}</RouterLink>
                  <p class="text-xs text-muted-foreground">
                    {{ [a.assetTypeName, a.manufacturerName, a.modelName].filter(Boolean).join(' · ') }}<template v-if="a.serialNumber"> · Serie {{ a.serialNumber }}</template>
                  </p>
                </div>
                <span class="chip chip-plain">{{ a.statusName }}</span>
              </div>
              <dl class="mt-3 grid grid-cols-2 gap-x-4 gap-y-2">
                <div>
                  <dt class="text-xs text-muted-foreground">Asignado desde</dt>
                  <dd class="text-foreground">{{ formatDate(a.assignedAt) }}</dd>
                  <dd class="text-xs text-muted-foreground">{{ a.assignmentTypeName }}</dd>
                </div>
                <div class="min-w-0">
                  <dt class="text-xs text-muted-foreground">Ubicación</dt>
                  <dd class="text-foreground">{{ a.locationName ?? '—' }}</dd>
                </div>
              </dl>
              <div class="mt-3 border-t border-border pt-3">
                <template v-if="currentVoucher(a.vouchers)">
                  <div class="flex flex-wrap items-center gap-2">
                    <span :class="['chip', statusChip[currentVoucher(a.vouchers)!.status]]">{{ statusLabel[currentVoucher(a.vouchers)!.status] }}</span>
                    <span v-if="currentVoucher(a.vouchers)!.signedAt" class="text-xs text-muted-foreground">
                      Firmado el {{ formatDate(currentVoucher(a.vouchers)!.signedAt) }}
                    </span>
                  </div>
                  <UiButton class="mt-2" :disabled="downloading !== null" @click="pdf(currentVoucher(a.vouchers)!)">
                    {{ downloading === currentVoucher(a.vouchers)!.custodyVoucherId ? 'Descargando…' : 'Ver vale (PDF)' }}
                  </UiButton>
                </template>
                <span v-else class="text-xs text-muted-foreground">Sin vale (asignación anterior a los vales). Genéralo desde la ficha del equipo.</span>
              </div>
            </li>
          </ul>
          <div class="hidden overflow-x-auto rounded-lg border border-border bg-card md:block">
            <table class="w-full min-w-[48rem] text-left text-sm">
              <thead>
                <tr class="border-b border-border bg-muted">
                  <th scope="col" class="px-4 py-2.5 font-semibold text-foreground">Equipo</th>
                  <th scope="col" class="px-4 py-2.5 font-semibold text-foreground">Estado</th>
                  <th scope="col" class="px-4 py-2.5 font-semibold text-foreground">Asignado desde</th>
                  <th scope="col" class="px-4 py-2.5 font-semibold text-foreground">Vale de resguardo</th>
                </tr>
              </thead>
              <tbody>
                <tr v-for="a in data.assets" :key="a.assetAssignmentId" class="border-b border-border last:border-0 align-top">
                  <td class="px-4 py-3">
                    <RouterLink :to="{ name: 'asset-detail', params: { assetId: a.assetId } }" class="font-medium text-primary hover:underline">{{ a.inventoryCode }}</RouterLink>
                    <p class="text-xs text-muted-foreground">
                      {{ [a.assetTypeName, a.manufacturerName, a.modelName].filter(Boolean).join(' · ') }}<template v-if="a.serialNumber"> · Serie {{ a.serialNumber }}</template>
                    </p>
                  </td>
                  <td class="px-4 py-3 text-secondary">
                    {{ a.statusName }}
                    <p v-if="a.locationName" class="text-xs text-muted-foreground">{{ a.locationName }}</p>
                  </td>
                  <td class="px-4 py-3 text-secondary">
                    {{ formatDate(a.assignedAt) }}
                    <p class="text-xs text-muted-foreground">{{ a.assignmentTypeName }}</p>
                  </td>
                  <td class="px-4 py-3">
                    <template v-if="currentVoucher(a.vouchers)">
                      <span :class="['chip', statusChip[currentVoucher(a.vouchers)!.status]]">{{ statusLabel[currentVoucher(a.vouchers)!.status] }}</span>
                      <p v-if="currentVoucher(a.vouchers)!.signedAt" class="mt-1 text-xs text-muted-foreground">
                        Firmado el {{ formatDate(currentVoucher(a.vouchers)!.signedAt) }}
                      </p>
                      <UiButton class="mt-2" :disabled="downloading !== null" @click="pdf(currentVoucher(a.vouchers)!)">
                        {{ downloading === currentVoucher(a.vouchers)!.custodyVoucherId ? 'Descargando…' : 'Ver vale (PDF)' }}
                      </UiButton>
                    </template>
                    <span v-else class="text-xs text-muted-foreground">Sin vale (asignación anterior a los vales). Genéralo desde la ficha del equipo.</span>
                  </td>
                </tr>
              </tbody>
            </table>
          </div>
        </template>
      </section>

      <section v-if="data.returned.length" aria-labelledby="custody-returned" class="space-y-2">
        <h2 id="custody-returned" class="font-display text-lg font-semibold text-foreground">Equipos que ya devolvió</h2>
        <ul class="divide-y divide-border rounded-lg border border-border bg-card text-sm">
          <li v-for="r in data.returned" :key="`${r.assetId}-${r.assignedAt}`" class="flex flex-wrap justify-between gap-2 px-4 py-2.5">
            <span>
              <RouterLink :to="{ name: 'asset-detail', params: { assetId: r.assetId } }" class="font-medium text-primary hover:underline">{{ r.inventoryCode }}</RouterLink>
              <span class="text-muted-foreground"> · {{ r.modelName }}</span>
            </span>
            <span class="text-secondary">{{ formatDate(r.assignedAt) }} a {{ formatDate(r.returnedAt) }}</span>
          </li>
        </ul>
      </section>
    </template>
  </UiBasePage>
</template>
