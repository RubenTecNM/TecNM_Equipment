<script setup lang="ts">
import { computed, ref, useId, watch } from 'vue'
import { ApiError } from '../../../shared/api/http'
import UiButton from '../../../shared/components/UiButton.vue'
import UiModal from '../../../shared/components/UiModal.vue'
import UiLoading from '../../../shared/components/UiLoading.vue'
import { useAuth } from '../../../shared/hooks/useAuth'
import { formatDate, todayIso } from '../../../shared/utils/format'
import { assetsApi } from '../api'
import type { AssetOsItem } from '../types'

// Sistema operativo del equipo e historial (software.manage). Registrar uno nuevo deja el anterior en el historial.
const props = defineProps<{ assetId: number; disposed: boolean }>()

const { hasPermission } = useAuth()
const canManage = computed(() => hasPermission('software.manage'))
const ids = { name: useId(), version: useId(), date: useId() }

const items = ref<AssetOsItem[] | null>(null)
const showHistory = ref(false)
const listError = ref('')
const open = ref(false)
const saving = ref(false)
const error = ref('')
const form = ref({ name: '', version: '', date: '' })

function load() {
  assetsApi
    .operatingSystems(props.assetId, showHistory.value)
    .then((r) => {
      listError.value = ''
      items.value = r
    })
    .catch((err) => (listError.value = err instanceof ApiError ? err.message : 'No se pudo cargar el sistema operativo.'))
}
watch(() => [props.assetId, canManage.value, showHistory.value], () => canManage.value && load(), { immediate: true })

const current = computed(() => items.value?.find((o) => o.isCurrent) ?? null)
const previous = computed(() => items.value?.filter((o) => !o.isCurrent) ?? [])

function openForm() {
  form.value = { name: '', version: '', date: todayIso() }
  error.value = ''
  open.value = true
}

async function submit() {
  if (saving.value) return
  const f = form.value
  if (!f.name.trim()) return void (error.value = 'Indica el sistema operativo (p. ej. Windows 11 Pro).')
  if (f.date && f.date > todayIso()) return void (error.value = 'La fecha no puede estar en el futuro.')
  saving.value = true
  error.value = ''
  try {
    await assetsApi.registerOperatingSystem(props.assetId, {
      osName: f.name.trim(),
      osVersion: f.version.trim() || null,
      // Mediodía local: no cambia de día al pasar a UTC.
      installedAt: f.date ? new Date(`${f.date}T12:00:00`).toISOString() : null,
    })
    open.value = false
    load()
  } catch (err) {
    error.value = err instanceof ApiError ? err.message : 'No se pudo registrar el sistema operativo.'
  } finally {
    saving.value = false
  }
}

const osLabel = (o: AssetOsItem) => [o.osName, o.osVersion].filter(Boolean).join(' ')
const field = 'min-h-[44px] w-full rounded-md border border-border bg-background px-3 text-foreground'
</script>

<template>
  <section v-if="canManage" aria-labelledby="sistema-operativo" class="rounded-lg border border-border bg-card p-5">
    <div class="mb-3 flex flex-wrap items-center justify-between gap-2">
      <h2 id="sistema-operativo" class="font-display text-base font-semibold text-foreground">Sistema operativo</h2>
      <UiButton v-if="!disposed" @click="openForm">{{ current ? 'Registrar cambio' : 'Registrar sistema operativo' }}</UiButton>
    </div>
    <div v-if="listError" role="alert" class="mb-3 flex flex-wrap items-center justify-between gap-2 rounded-md bg-destructive/10 px-3 py-2 text-sm text-destructive-ink">
      <span>{{ listError }}</span>
      <UiButton @click="load">Reintentar</UiButton>
    </div>
    <UiLoading v-if="!items && !listError">Cargando sistema operativo…</UiLoading>
    <template v-else-if="items">
      <p v-if="!current" class="text-sm text-muted-foreground">Sin sistema operativo registrado.</p>
      <p v-else class="text-sm">
        <span class="font-medium text-foreground">{{ osLabel(current) }}</span>
        <span class="text-muted-foreground">, desde el {{ formatDate(current.installedAt) }}</span>
      </p>
      <div class="mt-3">
        <UiButton :aria-expanded="showHistory" @click="showHistory = !showHistory">
          {{ showHistory ? 'Ocultar anteriores' : 'Ver anteriores' }}
        </UiButton>
        <template v-if="showHistory">
          <p v-if="previous.length === 0" class="mt-2 text-sm text-muted-foreground">No hay sistemas operativos anteriores.</p>
          <ul v-else class="mt-2 divide-y divide-border rounded-md border border-border text-sm">
            <li v-for="o in previous" :key="o.assetOsHistoryId" class="px-3 py-2">
              <span class="text-foreground">{{ osLabel(o) }}</span>
              <span class="text-muted-foreground">, instalado el {{ formatDate(o.installedAt) }}</span>
            </li>
          </ul>
        </template>
      </div>
    </template>

    <UiModal :open="open" title="Registrar sistema operativo" @close="open = false">
      <form novalidate class="space-y-3" @submit.prevent="submit">
        <p v-if="current" class="rounded-md bg-muted px-3 py-2 text-sm text-secondary">
          {{ osLabel(current) }} quedará en el historial.
        </p>
        <div>
          <label :for="ids.name" class="mb-1 block text-sm font-medium text-foreground">Sistema operativo</label>
          <input :id="ids.name" v-model="form.name" type="text" maxlength="120" placeholder="Windows 11 Pro" :class="field" />
        </div>
        <div class="grid gap-3 sm:grid-cols-2">
          <div>
            <label :for="ids.version" class="mb-1 block text-sm font-medium text-foreground">Versión (opcional)</label>
            <input :id="ids.version" v-model="form.version" type="text" maxlength="60" placeholder="24H2" :class="field" />
          </div>
          <div>
            <label :for="ids.date" class="mb-1 block text-sm font-medium text-foreground">Fecha de instalación</label>
            <input :id="ids.date" v-model="form.date" type="date" :max="todayIso()" :class="field" />
          </div>
        </div>
        <p v-if="error" role="alert" class="rounded-md bg-destructive/10 px-3 py-2 text-sm text-destructive-ink">{{ error }}</p>
        <div class="flex justify-end gap-2">
          <UiButton :disabled="saving" @click="open = false">Cancelar</UiButton>
          <UiButton type="submit" variant="primary" :disabled="saving">{{ saving ? 'Guardando…' : 'Registrar' }}</UiButton>
        </div>
      </form>
    </UiModal>
  </section>
</template>
