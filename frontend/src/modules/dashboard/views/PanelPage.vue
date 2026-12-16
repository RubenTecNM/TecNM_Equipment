<script setup lang="ts">
import UiBasePage from '../../../shared/components/UiBasePage.vue'
import { computed, onMounted, onUnmounted, ref } from 'vue'
import { ApiError } from '../../../shared/api/http'
import UiLoading from '../../../shared/components/UiLoading.vue'
import { formatDateTime, formatNumber } from '../../../shared/utils/format'
import { ticketNumber } from '../../tickets'
import { dashboardApi } from '../api'
import { niceScale } from '../history'
import { ageLabel, barPercent, dayLabel, formatHours, linePoints, timeAgo, trendTotals } from '../panel'
import type { CountItem, DashboardOperations, DashboardSummary } from '../types'

// Panel de operación (ADMIN): tickets + inventario de un vistazo. Combina /summary (inventario) y /operations.
const REFRESH_MS = 60_000
const ops = ref<DashboardOperations | null>(null)
const summary = ref<DashboardSummary | null>(null)
const error = ref('')
const loading = ref(false)
const updatedAt = ref(0)
const now = ref(Date.now())
let refreshTimer: number | undefined
let clockTimer: number | undefined

async function load() {
  if (loading.value) return
  loading.value = true
  try {
    ;[ops.value, summary.value] = await Promise.all([dashboardApi.operations(), dashboardApi.summary()])
    error.value = ''
    updatedAt.value = Date.now()
  } catch (err) {
    error.value = err instanceof ApiError ? err.message : 'No se pudo cargar el panel.'
  } finally {
    loading.value = false
  }
}

// Se pausa con la pestaña oculta y se pone al día al volver.
function onVisibility() {
  if (!document.hidden && Date.now() - updatedAt.value >= REFRESH_MS) void load()
}

onMounted(() => {
  void load()
  refreshTimer = window.setInterval(() => { if (!document.hidden) void load() }, REFRESH_MS)
  clockTimer = window.setInterval(() => (now.value = Date.now()), 10_000)
  document.addEventListener('visibilitychange', onVisibility)
})
onUnmounted(() => {
  window.clearInterval(refreshTimer)
  window.clearInterval(clockTimer)
  document.removeEventListener('visibilitychange', onVisibility)
})

const count = (code: string) => summary.value?.assetsByStatus.find((s) => s.code === code)?.count ?? 0

interface Kpi { label: string; value: string; hint?: string; alert?: boolean }
const kpis = computed<Kpi[]>(() => {
  const o = ops.value
  const s = summary.value
  if (!o || !s) return []
  return [
    { label: 'Tickets abiertos', value: formatNumber(o.openTickets) },
    { label: 'Sin asignar', value: formatNumber(o.unassignedTickets), alert: o.unassignedTickets > 0 },
    { label: 'Creados hoy', value: formatNumber(o.createdToday), hint: `${formatNumber(o.createdThisWeek)} esta semana` },
    { label: 'Resolución promedio', value: formatHours(o.avgResolutionHours), hint: `últimos ${o.trendDays} días` },
    { label: 'Activos en servicio', value: formatNumber(s.totalAssets) },
    { label: 'En mantenimiento', value: formatNumber(count('EN_MANTENIMIENTO')) },
    { label: 'Con falla o de baja', value: formatNumber(count('CON_FALLA') + count('DADO_DE_BAJA')), hint: `${formatNumber(count('CON_FALLA'))} con falla, ${formatNumber(count('DADO_DE_BAJA'))} de baja` },
    { label: 'Garantías por vencer', value: formatNumber(o.warrantiesExpiring), hint: `en ${o.warrantyDays} días`, alert: o.warrantiesExpiring > 0 },
  ]
})

const STATUS_FILL: Record<string, string> = {
  ABIERTO: 'bg-state-assigned', EN_ATENCION: 'bg-state-maintenance', ESPERANDO_USUARIO: 'bg-accent',
  RESUELTO: 'bg-state-available', CERRADO: 'bg-state-disposed', CANCELADO: 'bg-state-disposed',
}
const PRIORITY_FILL: Record<string, string> = {
  CRITICA: 'bg-destructive', ALTA: 'bg-priority-high', MEDIA: 'bg-state-maintenance', BAJA: 'bg-state-disposed',
}
const ASSET_FILL: Record<string, string> = {
  DISPONIBLE: 'bg-state-available', ASIGNADO: 'bg-state-assigned', EN_MANTENIMIENTO: 'bg-state-maintenance',
  CON_FALLA: 'bg-state-fault', DADO_DE_BAJA: 'bg-state-disposed',
}

interface Group { id: string; title: string; items: CountItem[]; fill: Record<string, string> | null; empty: string }
const ticketGroups = computed<Group[]>(() => [
  { id: 'estado', title: 'Tickets por estado', items: ops.value?.ticketsByStatus ?? [], fill: STATUS_FILL, empty: 'Aún no hay tickets.' },
  { id: 'prioridad', title: 'Abiertos por prioridad', items: ops.value?.openTicketsByPriority ?? [], fill: PRIORITY_FILL, empty: 'No hay tickets abiertos.' },
])
const assetGroups = computed<Group[]>(() => [
  { id: 'a-estado', title: 'Activos por estado', items: summary.value?.assetsByStatus ?? [], fill: ASSET_FILL, empty: 'Sin activos.' },
  { id: 'a-tipo', title: 'Activos por tipo', items: summary.value?.assetsByType ?? [], fill: null, empty: 'Sin activos en servicio.' },
  { id: 'a-ubic', title: 'Ubicaciones con más activos', items: (summary.value?.assetsByLocation ?? []).slice(0, 6), fill: null, empty: 'Ningún activo tiene ubicación.' },
])
const maxOf = (items: CountItem[]) => Math.max(...items.map((i) => i.count), 0)

// Tendencia: dos líneas sobre un mismo eje (tickets por día).
const W = 720
const H = 180
const PAD = { top: 12, right: 8, bottom: 22, left: 32 }
const plotW = W - PAD.left - PAD.right
const plotH = H - PAD.top - PAD.bottom
const trend = computed(() => {
  const days = ops.value?.trend ?? []
  const scale = niceScale(Math.max(0, ...days.flatMap((d) => [d.created, d.closed])))
  return {
    totals: trendTotals(days),
    ticks: scale.ticks.map((v) => ({ v, y: PAD.top + plotH - (v / scale.top) * plotH })),
    created: linePoints(days.map((d) => d.created), plotW, plotH, scale.top),
    closed: linePoints(days.map((d) => d.closed), plotW, plotH, scale.top),
    labels: days.length ? [0, Math.floor(days.length / 2), days.length - 1].map((i) => ({ x: (i / (days.length - 1 || 1)) * plotW, text: dayLabel(days[i].date) })) : [],
  }
})
const trendAlt = computed(() => `Tickets creados y cerrados por día, últimos ${ops.value?.trendDays ?? 30} días: ${trend.value.totals.created} creados y ${trend.value.totals.closed} cerrados.`)
const stamp = computed(() => (updatedAt.value ? timeAgo(updatedAt.value, now.value) : ''))
</script>

<template>
  <UiBasePage class="space-y-8">
    <header class="flex flex-wrap items-end justify-between gap-x-6 gap-y-2">
      <div>
        <h1 class="font-display text-3xl font-medium text-foreground text-balance">Panel de operación</h1>
        <p class="mt-1 text-sm text-muted-foreground">Tickets e inventario de un vistazo.</p>
      </div>
      <div class="flex items-center gap-3 text-sm text-muted-foreground">
        <span v-if="stamp" :title="formatDateTime(ops?.generatedAt)" aria-live="off">Actualizado {{ stamp }}</span>
        <button type="button" class="rounded-md px-3 py-1.5 font-medium text-foreground ring-1 ring-border transition-colors hover:ring-accent disabled:opacity-60" :disabled="loading" @click="load">
          {{ loading ? 'Actualizando…' : 'Actualizar' }}
        </button>
      </div>
    </header>

    <div v-if="error" role="alert" class="flex flex-wrap items-center justify-between gap-2 rounded-md bg-destructive/10 px-3 py-2 text-sm text-destructive-ink">
      <span>{{ error }}</span>
      <button type="button" class="font-medium underline" @click="load">Reintentar</button>
    </div>
    <UiLoading v-if="!ops && !error">Cargando panel…</UiLoading>

    <template v-if="ops && summary">
      <section aria-labelledby="kpis">
        <h2 id="kpis" class="sr-only">Indicadores</h2>
        <dl class="grid grid-cols-2 gap-3 md:grid-cols-4">
          <div v-for="k in kpis" :key="k.label" class="rounded-lg bg-card p-4 ring-1 ring-border">
            <dt class="text-sm text-muted-foreground">{{ k.label }}</dt>
            <dd :class="['mt-1 font-display text-3xl font-semibold tabular-nums', k.alert ? 'text-priority-high' : 'text-foreground']">{{ k.value }}</dd>
            <dd v-if="k.hint" class="text-xs text-muted-foreground">{{ k.hint }}</dd>
          </div>
        </dl>
      </section>

      <section aria-labelledby="tickets" class="space-y-3">
        <h2 id="tickets" class="font-display text-xl font-semibold text-foreground">Tickets</h2>
        <div class="grid gap-4 lg:grid-cols-[minmax(0,2fr)_minmax(0,1fr)]">
          <figure class="rounded-lg bg-card p-5 ring-1 ring-border">
            <figcaption class="flex flex-wrap items-baseline justify-between gap-x-4 gap-y-1">
              <span class="font-medium text-foreground">Creados y cerrados por día</span>
              <span class="flex items-center gap-4 text-sm text-muted-foreground">
                <span class="flex items-center gap-2"><span class="h-0.5 w-4 bg-accent" aria-hidden="true" />Creados <span class="tabular-nums text-foreground">{{ formatNumber(trend.totals.created) }}</span></span>
                <span class="flex items-center gap-2"><span class="h-0.5 w-4 bg-success" aria-hidden="true" />Cerrados <span class="tabular-nums text-foreground">{{ formatNumber(trend.totals.closed) }}</span></span>
              </span>
            </figcaption>
            <svg :viewBox="`0 0 ${W} ${H}`" class="mt-3 block h-auto w-full" role="img" :aria-label="trendAlt">
              <g v-for="t in trend.ticks" :key="t.v">
                <line :x1="PAD.left" :x2="W - PAD.right" :y1="t.y" :y2="t.y" :class="t.v === 0 ? 'stroke-muted-foreground/40' : 'stroke-border'" />
                <text :x="PAD.left - 6" :y="t.y" dy="0.32em" text-anchor="end" class="fill-muted-foreground font-mono text-[11px]">{{ t.v }}</text>
              </g>
              <g :transform="`translate(${PAD.left} ${PAD.top})`" fill="none" stroke-width="2" stroke-linejoin="round" stroke-linecap="round">
                <polyline :points="trend.closed" class="stroke-success" />
                <polyline :points="trend.created" class="stroke-accent" />
              </g>
              <text v-for="l in trend.labels" :key="l.text" :x="PAD.left + l.x" :y="H - 6" text-anchor="middle" class="fill-muted-foreground font-mono text-[11px]">{{ l.text }}</text>
            </svg>
          </figure>

          <div class="space-y-4">
            <section v-for="g in ticketGroups" :key="g.id" :aria-labelledby="g.id" class="rounded-lg bg-card p-5 ring-1 ring-border">
              <h3 :id="g.id" class="font-medium text-foreground">{{ g.title }}</h3>
              <p v-if="!maxOf(g.items)" class="mt-2 text-sm text-muted-foreground">{{ g.empty }}</p>
              <ul v-else class="mt-3 space-y-2">
                <li v-for="i in g.items" :key="i.code" class="grid grid-cols-[7.5rem_minmax(0,1fr)_2rem] items-center gap-2 text-sm">
                  <span class="truncate text-secondary">{{ i.name }}</span>
                  <span class="h-2 rounded-full bg-muted" aria-hidden="true"><span :class="['block h-2 rounded-full', g.fill?.[i.code] ?? 'bg-accent']" :style="{ width: `${barPercent(i.count, maxOf(g.items))}%` }" /></span>
                  <span class="text-right font-mono tabular-nums text-foreground">{{ formatNumber(i.count) }}</span>
                </li>
              </ul>
            </section>
          </div>
        </div>

        <section aria-labelledby="antiguos" class="rounded-lg bg-card p-5 ring-1 ring-border">
          <h3 id="antiguos" class="font-medium text-foreground">Abiertos más antiguos (sin asignar primero)</h3>
          <p v-if="!ops.oldestOpen.length" class="mt-2 text-sm text-muted-foreground">No hay tickets abiertos.</p>
          <ul v-else class="mt-2 divide-y divide-border">
            <li v-for="t in ops.oldestOpen" :key="t.ticketId">
              <RouterLink :to="`/tickets/${t.ticketId}`" class="flex flex-wrap items-center gap-x-3 gap-y-1 py-2 text-sm hover:bg-muted/50">
                <span class="font-mono text-muted-foreground">{{ ticketNumber(t.ticketId) }}</span>
                <span class="min-w-0 flex-1 truncate font-medium text-foreground">{{ t.title }}</span>
                <span class="text-muted-foreground">{{ t.priorityName }}</span>
                <span :class="t.assignedTo ? 'text-secondary' : 'font-medium text-priority-high'">{{ t.assignedTo ?? 'Sin asignar' }}</span>
                <span class="w-14 text-right font-mono tabular-nums text-foreground">{{ ageLabel(t.createdAt, now) }}</span>
              </RouterLink>
            </li>
          </ul>
        </section>
      </section>

      <section aria-labelledby="inventario" class="space-y-3">
        <h2 id="inventario" class="font-display text-xl font-semibold text-foreground">Inventario</h2>
        <div class="grid gap-4 md:grid-cols-2 xl:grid-cols-4">
          <section v-for="g in assetGroups" :key="g.id" :aria-labelledby="g.id" class="rounded-lg bg-card p-5 ring-1 ring-border">
            <h3 :id="g.id" class="font-medium text-foreground">{{ g.title }}</h3>
            <p v-if="!maxOf(g.items)" class="mt-2 text-sm text-muted-foreground">{{ g.empty }}</p>
            <ul v-else class="mt-3 space-y-2">
              <li v-for="i in g.items" :key="i.code" class="grid grid-cols-[minmax(0,7rem)_minmax(0,1fr)_2.5rem] items-center gap-2 text-sm">
                <span class="truncate text-secondary" :title="i.name">{{ i.name }}</span>
                <span class="h-2 rounded-full bg-muted" aria-hidden="true"><span :class="['block h-2 rounded-full', g.fill?.[i.code] ?? 'bg-accent']" :style="{ width: `${barPercent(i.count, maxOf(g.items))}%` }" /></span>
                <span class="text-right font-mono tabular-nums text-foreground">{{ formatNumber(i.count) }}</span>
              </li>
            </ul>
          </section>

          <section aria-labelledby="proximos" class="rounded-lg bg-card p-5 ring-1 ring-border">
            <h3 id="proximos" class="font-medium text-foreground">Mantenimiento en {{ ops.maintenanceDays }} días</h3>
            <p v-if="!ops.upcomingMaintenance.length" class="mt-2 text-sm text-muted-foreground">Nada programado.</p>
            <ul v-else class="mt-3 space-y-2 text-sm">
              <li v-for="m in ops.upcomingMaintenance" :key="m.maintenanceRecordId" class="flex items-baseline justify-between gap-2">
                <RouterLink :to="`/assets/${m.assetId}`" class="min-w-0 truncate text-foreground hover:underline">{{ m.inventoryCode }} <span class="text-muted-foreground">· {{ m.typeName }}</span></RouterLink>
                <time :datetime="m.scheduledAt" class="shrink-0 font-mono tabular-nums text-muted-foreground">{{ dayLabel(m.scheduledAt.slice(0, 10)) }}</time>
              </li>
            </ul>
          </section>
        </div>
      </section>
    </template>
  </UiBasePage>
</template>
