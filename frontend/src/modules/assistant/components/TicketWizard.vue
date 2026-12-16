<script setup lang="ts">
import { computed, nextTick, onMounted, ref, useId } from 'vue'
import { ticketsApi, REQUESTER_PRIORITIES } from '../../tickets'
import type { LocationOption, TicketCatalogs } from '../../tickets'
import { assistantApi } from '../api'
import { WIZARD_STEPS, WIZARD_TITLES, buildDraft, emptyAnswers, progressLabel, stepComplete } from '../ticketWizard'
import type { MyAsset } from '../types'
import TecsitoIcon from './TecsitoIcon.vue'
import TicketDraftCard from './TicketDraftCard.vue'

// Ticket guiado: Tecsito pregunta en 4 pasos con respuestas rápidas y al final muestra la tarjeta de
// confirmación. Aquí no se crea nada: solo el botón "Crear ticket" de la tarjeta escribe.
const emit = defineEmits<{ close: [] }>()

const step = ref(1)
const review = ref(false)
const answers = ref(emptyAnswers())
// Paso 2: 'asset' (uno suyo), 'other' (no está en la lista) o 'none' (no es de un equipo).
const equipment = ref<'asset' | 'other' | 'none' | null>(null)
const catalogs = ref<TicketCatalogs | null>(null)
const assets = ref<MyAsset[]>([])
const locations = ref<LocationOption[]>([])
const locationSearch = ref('')
const loading = ref(true)
const failed = ref(false)

const root = ref<HTMLElement | null>(null)
const titleId = useId()
const textId = useId()

onMounted(async () => {
  try {
    catalogs.value = await ticketsApi.catalogs()
  } catch {
    failed.value = true
  }
  // Equipos y ubicaciones son opcionales: si fallan, se puede seguir sin ellos.
  await Promise.all([
    assistantApi.myAssets().then((l) => (assets.value = l)).catch(() => (assets.value = [])),
    ticketsApi.locations().then((l) => (locations.value = l)).catch(() => (locations.value = [])),
  ])
  // Un solo equipo asignado: ya se sabe cuál es (sesión), queda elegido; en el paso 2 se puede cambiar.
  if (assets.value.length === 1) preselect(assets.value[0])
  loading.value = false
})

const equipmentChosen = computed(() => equipment.value !== null)
const canNext = computed(() => stepComplete(step.value, answers.value, equipmentChosen.value))
const draft = computed(() => (review.value ? buildDraft(answers.value) : null))
const placeMatches = computed(() => {
  const q = locationSearch.value.trim().toLowerCase()
  if (!q) return []
  return locations.value.filter((l) => `${l.code} ${l.name}`.toLowerCase().includes(q)).slice(0, 6)
})
// La ubicación registrada del equipo elegido, si coincide con una del catálogo.
const assetPlace = computed(() => {
  const name = answers.value.asset?.ubicacion
  return name ? locations.value.find((l) => l.name === name) ?? null : null
})

function focusSoon() {
  nextTick(() => root.value?.querySelector<HTMLElement>('[data-autofocus]')?.focus())
}

function preselect(a: MyAsset) {
  equipment.value = 'asset'
  answers.value.other = null
  answers.value.asset = {
    assetId: a.assetId,
    inventario: a.inventoryCode,
    tipo: a.assetTypeName,
    marca: a.manufacturerName,
    modelo: a.modelName,
    serie: a.serialNumber,
    ubicacion: a.locationName,
  }
}

function pickAsset(a: MyAsset) {
  preselect(a)
  next()
}

function pickOther() {
  equipment.value = 'other'
  answers.value.asset = null
  answers.value.other = answers.value.other ?? { brand: '', model: '' }
}

function pickNone() {
  equipment.value = 'none'
  answers.value.asset = null
  answers.value.other = null
  next()
}

function unknownBrand() {
  answers.value.other = { brand: '', model: '' }
  next()
}

function pickLocation(l: LocationOption | null) {
  answers.value.locationId = l?.locationId ?? null
  answers.value.locationName = l?.name ?? ''
  next()
}

function pickPriority(code: string) {
  const p = catalogs.value?.incidentPriorities.find((x) => x.code === code)
  if (!p) return
  Object.assign(answers.value, { priorityId: p.id, priorityName: REQUESTER_PRIORITIES.find((r) => r.code === code)?.label ?? p.name, priorityCode: code })
  next()
}

function next() {
  if (!stepComplete(step.value, answers.value, equipmentChosen.value)) return
  if (step.value < WIZARD_STEPS) step.value++
  else review.value = true
  focusSoon()
}

function back() {
  if (review.value) review.value = false
  else if (step.value > 1) step.value--
  focusSoon()
}
</script>

<template>
  <section ref="root" class="rounded-lg border border-border bg-background p-3" :aria-labelledby="titleId">
    <header class="flex items-center gap-2">
      <TecsitoIcon class="h-8 w-8 shrink-0 text-primary" mode="idle" />
      <div class="min-w-0 flex-1">
        <p :id="titleId" class="text-sm font-semibold text-foreground">
          {{ review ? 'Revisa tu ticket' : WIZARD_TITLES[step - 1] }}
        </p>
        <p class="text-xs text-muted-foreground">{{ review ? 'Último paso: confirmar' : progressLabel(step) }}</p>
      </div>
      <button type="button" class="min-h-[40px] cursor-pointer rounded-md px-2 text-sm text-muted-foreground hover:bg-muted" @click="emit('close')">Cerrar</button>
    </header>
    <div
      class="mt-2 h-1.5 overflow-hidden rounded-full bg-muted"
      role="progressbar"
      aria-label="Progreso del ticket"
      :aria-valuemin="1"
      :aria-valuemax="WIZARD_STEPS"
      :aria-valuenow="review ? WIZARD_STEPS : step"
      :aria-valuetext="review ? 'Confirmar' : progressLabel(step)"
    >
      <div class="tecsito-progress h-full rounded-full bg-accent" :style="{ width: `${((review ? WIZARD_STEPS : step) / WIZARD_STEPS) * 100}%` }" />
    </div>

    <p v-if="loading" class="mt-3 text-sm text-muted-foreground">Un momento, preparo las opciones…</p>
    <p v-else-if="failed" role="alert" class="mt-3 rounded-md bg-destructive/10 px-3 py-2 text-sm text-destructive-ink">
      No pude cargar las opciones. Cierra y vuelve a intentarlo.
    </p>

    <!-- Paso 1: qué pasa -->
    <div v-else-if="!review && step === 1" class="mt-3 space-y-2">
      <p class="text-sm text-foreground">Cuéntame qué pasa y elige el tipo de ayuda.</p>
      <div class="flex flex-wrap gap-2" role="group" aria-label="Tipo de ayuda">
        <button
          v-for="c in catalogs?.ticketCategories ?? []"
          :key="c.id"
          type="button"
          :aria-pressed="answers.categoryId === c.id"
          :class="['min-h-[40px] cursor-pointer rounded-full border px-3 text-sm', answers.categoryId === c.id ? 'border-accent bg-accent text-on-accent' : 'border-border bg-card text-primary hover:border-accent']"
          @click="Object.assign(answers, { categoryId: c.id, categoryName: c.name })"
        >
          {{ c.name }}
        </button>
      </div>
      <label :for="textId" class="sr-only">Qué pasa</label>
      <textarea
        :id="textId"
        v-model="answers.title"
        data-autofocus
        rows="2"
        maxlength="200"
        placeholder="Ej. La computadora no prende"
        class="w-full resize-none rounded-md border border-border bg-card px-3 py-2 text-sm text-foreground"
        @keydown.enter.prevent="next"
      />
    </div>

    <!-- Paso 2: qué equipo -->
    <div v-else-if="!review && step === 2" class="mt-3 space-y-2">
      <p class="text-sm text-foreground">¿Con cuál de tus equipos es?</p>
      <div class="flex flex-wrap gap-2">
        <button
          v-for="a in assets"
          :key="a.assetId"
          type="button"
          :aria-pressed="answers.asset?.assetId === a.assetId"
          :class="['min-h-[40px] cursor-pointer rounded-full border px-3 text-left text-sm', answers.asset?.assetId === a.assetId ? 'border-accent bg-accent text-on-accent' : 'border-border bg-card text-primary hover:border-accent']"
          @click="pickAsset(a)"
        >
          {{ [a.assetTypeName, a.manufacturerName, a.modelName].filter(Boolean).join(' ') }} ({{ a.inventoryCode }})
        </button>
        <button type="button" class="min-h-[40px] cursor-pointer rounded-full border border-border bg-card px-3 text-sm text-primary hover:border-accent" @click="pickOther">
          Otro equipo / no está en la lista
        </button>
        <button type="button" class="min-h-[40px] cursor-pointer rounded-full border border-border bg-card px-3 text-sm text-primary hover:border-accent" @click="pickNone">
          No es de un equipo
        </button>
      </div>
      <div v-if="equipment === 'other' && answers.other" class="space-y-2 rounded-md border border-border p-2">
        <p class="text-sm text-foreground">Si sabes la marca y el modelo, escríbelos (son opcionales).</p>
        <input v-model="answers.other.brand" data-autofocus maxlength="60" placeholder="Marca" aria-label="Marca" class="w-full rounded-md border border-border bg-card px-3 py-2 text-sm" />
        <input v-model="answers.other.model" maxlength="60" placeholder="Modelo" aria-label="Modelo" class="w-full rounded-md border border-border bg-card px-3 py-2 text-sm" />
        <div class="flex flex-wrap gap-2">
          <button type="button" class="min-h-[40px] cursor-pointer rounded-full border border-border bg-card px-3 text-sm text-primary hover:border-accent" @click="unknownBrand">No sé</button>
        </div>
      </div>
    </div>

    <!-- Paso 3: dónde está -->
    <div v-else-if="!review && step === 3" class="mt-3 space-y-2">
      <p class="text-sm text-foreground">¿Dónde está el equipo o dónde pasa el problema?</p>
      <div class="flex flex-wrap gap-2">
        <button
          v-if="assetPlace"
          type="button"
          class="min-h-[40px] cursor-pointer rounded-full border border-accent bg-card px-3 text-sm text-primary"
          @click="pickLocation(assetPlace)"
        >
          Donde está registrado: {{ assetPlace.name }}
        </button>
        <button type="button" class="min-h-[40px] cursor-pointer rounded-full border border-border bg-card px-3 text-sm text-primary hover:border-accent" @click="pickLocation(null)">No sé</button>
      </div>
      <template v-if="locations.length">
        <label class="sr-only" :for="`${textId}-loc`">Buscar ubicación</label>
        <input :id="`${textId}-loc`" v-model="locationSearch" data-autofocus placeholder="Busca el salón o laboratorio" class="w-full rounded-md border border-border bg-card px-3 py-2 text-sm" />
        <div class="flex flex-wrap gap-2" aria-live="polite">
          <button
            v-for="l in placeMatches"
            :key="l.locationId"
            type="button"
            class="min-h-[40px] cursor-pointer rounded-full border border-border bg-card px-3 text-sm text-primary hover:border-accent"
            @click="pickLocation(l)"
          >
            {{ l.name }}
          </button>
        </div>
      </template>
    </div>

    <!-- Paso 4: urgencia -->
    <div v-else-if="!review && step === 4" class="mt-3 space-y-2">
      <p class="text-sm text-foreground">¿Qué tan urgente es?</p>
      <div class="flex flex-col gap-2">
        <button
          v-for="p in REQUESTER_PRIORITIES"
          :key="p.code"
          type="button"
          data-autofocus
          class="min-h-[44px] cursor-pointer rounded-md border border-border bg-card px-3 text-left text-sm text-primary hover:border-accent"
          @click="pickPriority(p.code)"
        >
          <span class="font-semibold">{{ p.label }}</span>
          <span class="block text-xs text-muted-foreground">{{ p.hint }}</span>
        </button>
      </div>
    </div>

    <!-- Confirmación: la tarjeta existente; sin confirmar no se crea nada -->
    <div v-else-if="draft" class="mt-3">
      <p class="text-sm text-foreground">Esto es lo que voy a enviar. Si todo está bien, confirma.</p>
      <TicketDraftCard :draft="draft" />
    </div>

    <div v-if="!loading && !failed" class="mt-3 flex flex-wrap gap-2">
      <button v-if="step > 1 || review" type="button" class="min-h-[44px] cursor-pointer rounded-md px-3 text-sm text-primary hover:bg-muted" @click="back">Atrás</button>
      <button
        v-if="!review && (step === 1 || (step === 2 && equipment === 'other'))"
        type="button"
        :disabled="!canNext"
        class="min-h-[44px] cursor-pointer rounded-md bg-accent px-4 text-sm font-semibold text-on-accent hover:bg-accent-hover disabled:cursor-not-allowed disabled:opacity-50"
        @click="next"
      >
        Siguiente
      </button>
    </div>
  </section>
</template>

<style scoped>
@media (prefers-reduced-motion: no-preference) {
  .tecsito-progress {
    transition: width 250ms ease-out;
  }
}
</style>
