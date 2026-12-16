<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { RouterLink } from 'vue-router'
import { ApiError } from '../../../shared/api/http'
import UiButton from '../../../shared/components/UiButton.vue'
import { assistantApi } from '../api'
import { withEquipment } from '../ticketWizard'
import type { MyAsset, TicketDraft } from '../types'

// Borrador que armó Tecsito. Solo este clic crea el ticket: el modelo nunca escribe.
const props = defineProps<{ draft: TicketDraft }>()

// Sin equipo en el borrador: se pregunta cuál de "Mis equipos" falla (u "Otro"). Si no tiene equipos, no se pregunta;
// si tiene uno solo, es ese (dato de la sesión, specs/agentes-ia.md): se liga sin preguntar y se puede cambiar a "Otro".
const askEquipment = props.draft.activo_id === null && !props.draft.equipo_datos
const assets = ref<MyAsset[]>([])
// undefined = aún sin elegir; null = "Otro / no es de un equipo".
const picked = ref<MyAsset | null | undefined>(undefined)
const mustPick = computed(() => askEquipment && assets.value.length > 0 && picked.value === undefined)
const finalDraft = computed(() => (picked.value === undefined ? props.draft : withEquipment(props.draft, picked.value)))

onMounted(async () => {
  if (!askEquipment) return
  assets.value = await assistantApi.myAssets().catch(() => [])
  if (assets.value.length === 1) picked.value = assets.value[0]
})

const state = ref<'draft' | 'sending' | 'created' | 'discarded'>('draft')
const ticketId = ref<number | null>(null)
const error = ref('')

async function create() {
  if (state.value !== 'draft' || mustPick.value) return
  state.value = 'sending'
  error.value = ''
  try {
    ticketId.value = (await assistantApi.createTicket(finalDraft.value)).ticketId
    state.value = 'created'
  } catch (e) {
    error.value = e instanceof ApiError ? e.message : 'No se pudo crear el ticket. Intenta de nuevo.'
    state.value = 'draft'
  }
}
</script>

<template>
  <div class="mt-3 rounded-lg border border-border bg-background p-3" role="group" aria-label="Borrador de ticket">
    <p class="text-xs font-semibold text-muted-foreground">Borrador de ticket</p>
    <dl class="mt-2 space-y-1 text-sm">
      <div><dt class="inline text-muted-foreground">Tipo: </dt><dd class="inline">{{ draft.categoria }}</dd></div>
      <div><dt class="inline text-muted-foreground">Qué pasa: </dt><dd class="inline font-medium">{{ draft.titulo }}</dd></div>
      <div v-if="draft.descripcion && !draft.equipo_datos"><dt class="inline text-muted-foreground">Detalles: </dt><dd class="inline whitespace-pre-wrap">{{ draft.descripcion }}</dd></div>
      <div v-if="finalDraft.equipo"><dt class="inline text-muted-foreground">Equipo: </dt><dd class="inline">{{ finalDraft.equipo }}</dd></div>
      <template v-if="draft.equipo_datos">
        <div v-if="draft.equipo_datos.tipo"><dt class="inline text-muted-foreground">Tipo de equipo: </dt><dd class="inline">{{ draft.equipo_datos.tipo }}</dd></div>
        <div v-if="draft.equipo_datos.marca"><dt class="inline text-muted-foreground">Marca: </dt><dd class="inline">{{ draft.equipo_datos.marca }}</dd></div>
        <div v-if="draft.equipo_datos.modelo"><dt class="inline text-muted-foreground">Modelo: </dt><dd class="inline">{{ draft.equipo_datos.modelo }}</dd></div>
        <div v-if="draft.equipo_datos.serie"><dt class="inline text-muted-foreground">Número de serie: </dt><dd class="inline">{{ draft.equipo_datos.serie }}</dd></div>
        <div v-if="draft.equipo_datos.inventario"><dt class="inline text-muted-foreground">Inventario: </dt><dd class="inline">{{ draft.equipo_datos.inventario }}</dd></div>
      </template>
      <div v-if="draft.ubicacion"><dt class="inline text-muted-foreground">Ubicación: </dt><dd class="inline">{{ draft.ubicacion }}</dd></div>
      <div v-if="draft.prioridad"><dt class="inline text-muted-foreground">Urgencia: </dt><dd class="inline">{{ draft.prioridad }}</dd></div>
    </dl>

    <fieldset v-if="askEquipment && assets.length && state === 'draft'" class="mt-3">
      <legend class="text-sm font-medium text-foreground">¿Con qué equipo es el problema?</legend>
      <div class="mt-2 flex flex-wrap gap-2">
        <button
          v-for="a in assets"
          :key="a.assetId"
          type="button"
          :aria-pressed="picked?.assetId === a.assetId"
          :class="['min-h-[40px] cursor-pointer rounded-full border px-3 text-left text-sm', picked?.assetId === a.assetId ? 'border-accent bg-accent text-on-accent' : 'border-border bg-card text-primary hover:border-accent']"
          @click="picked = a"
        >
          {{ [a.assetTypeName, a.manufacturerName, a.modelName].filter(Boolean).join(' ') }} ({{ a.inventoryCode }})
        </button>
        <button
          type="button"
          :aria-pressed="picked === null"
          :class="['min-h-[40px] cursor-pointer rounded-full border px-3 text-sm', picked === null ? 'border-accent bg-accent text-on-accent' : 'border-border bg-card text-primary hover:border-accent']"
          @click="picked = null"
        >
          Otro / no es de un equipo
        </button>
      </div>
    </fieldset>

    <p v-if="error" role="alert" class="mt-2 rounded-md bg-destructive/10 px-3 py-2 text-sm text-destructive-ink">{{ error }}</p>

    <p v-if="state === 'created'" role="status" class="mt-3 text-sm text-foreground">
      Ticket creado.
      <RouterLink :to="{ name: 'ticket-detail', params: { ticketId: ticketId } }" class="font-semibold text-primary underline">
        Ver ticket #{{ ticketId }}
      </RouterLink>
    </p>
    <p v-else-if="state === 'discarded'" class="mt-3 text-sm text-muted-foreground">Borrador descartado. No se creó nada.</p>
    <div v-else class="mt-3 flex flex-wrap gap-2">
      <UiButton variant="primary" :disabled="state === 'sending' || mustPick" @click="create">
        {{ state === 'sending' ? 'Creando…' : 'Crear ticket' }}
      </UiButton>
      <UiButton :disabled="state === 'sending'" @click="state = 'discarded'">Descartar</UiButton>
    </div>
    <p v-if="state === 'draft'" class="mt-2 text-xs text-muted-foreground">¿Algo no cuadra? Pídele a Tecsito que lo cambie.</p>
  </div>
</template>
