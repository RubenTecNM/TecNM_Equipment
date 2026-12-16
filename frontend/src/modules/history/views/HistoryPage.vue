<script setup lang="ts">
import UiBasePage from '../../../shared/components/UiBasePage.vue'
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { ApiError } from '../../../shared/api/http'
import AuditChanges from '../../../shared/components/AuditChanges.vue'
import UiButton from '../../../shared/components/UiButton.vue'
import UiLoading from '../../../shared/components/UiLoading.vue'
import { formatDateTime, formatNumber } from '../../../shared/utils/format'
import { assetsApi } from '../../assets'
import { ticketsApi, ticketNumber } from '../../tickets'
import { usersApi } from '../../users'
import { historyApi } from '../api'
import type { AuditFilters, AuditLogItem, PagedResult } from '../types'

const result = ref<PagedResult<AuditLogItem> | null>(null)
const tables = ref<string[]>([])
const page = ref(1)
const table = ref('')
const recordId = ref('')
const userId = ref('')
const from = ref('')
const to = ref('')
const error = ref('')

onMounted(() => {
  historyApi.tables().then((t) => (tables.value = t)).catch(() => (tables.value = []))
})

// ---- Usuario: se busca por nombre o correo, no por id ----
interface UserOption {
  userId: number
  label: string
}
const userQuery = ref('')
const userLabel = ref('')
const userOptions = ref<UserOption[]>([])
let userTimer: ReturnType<typeof setTimeout> | undefined
watch(userQuery, (value) => {
  const term = value.trim()
  if (term === userLabel.value) return
  if (userId.value) userId.value = ''
  userOptions.value = []
  clearTimeout(userTimer)
  if (!term) {
    userLabel.value = ''
    return
  }
  if (term.length < 2) return
  userTimer = setTimeout(async () => {
    const list = await usersApi.accounts(1, term).catch(() => null)
    if (userQuery.value.trim() !== term || userId.value) return
    userOptions.value = (list?.items ?? []).slice(0, 6).map((u) => ({ userId: u.userId, label: `${u.fullName} (${u.username})` }))
  }, 250)
})
function chooseUser(option: UserOption) {
  userId.value = String(option.userId)
  userLabel.value = option.label
  userQuery.value = option.label
  userOptions.value = []
}

// ---- Registro: se busca equipo por código o ticket por título, no por id ----
interface RecordOption {
  key: string
  label: string
  table: 'assets' | 'tickets'
  recordId: number
}
const recordQuery = ref('')
const recordLabel = ref('')
const recordTable = ref<'' | 'assets' | 'tickets'>('')
const recordOptions = ref<RecordOption[]>([])
let recordTimer: ReturnType<typeof setTimeout> | undefined

function clearRecord() {
  recordQuery.value = ''
  recordLabel.value = ''
  recordTable.value = ''
  recordId.value = ''
  recordOptions.value = []
}

watch(recordQuery, (value) => {
  const term = value.trim()
  if (term === recordLabel.value) return
  if (recordId.value) recordId.value = ''
  recordTable.value = ''
  recordOptions.value = []
  clearTimeout(recordTimer)
  if (!term) {
    recordLabel.value = ''
    return
  }
  if (term.length < 2) return
  recordTimer = setTimeout(async () => {
    const options: RecordOption[] = []
    if (!table.value || table.value === 'assets') {
      const assets = await assetsApi.list(1, 6, { search: term }).catch(() => null)
      for (const a of assets?.items ?? []) {
        options.push({ key: `a-${a.assetId}`, label: `${a.inventoryCode} · ${a.assetTypeName}`, table: 'assets', recordId: a.assetId })
      }
    }
    if (!table.value || table.value === 'tickets') {
      const tickets = await ticketsApi.list({ search: term }, 1, 6).catch(() => null)
      for (const t of tickets?.items ?? []) {
        options.push({ key: `t-${t.ticketId}`, label: `${ticketNumber(t.ticketId)} · ${t.title}`, table: 'tickets', recordId: t.ticketId })
      }
    }
    if (recordQuery.value.trim() === term && !recordId.value) recordOptions.value = options.slice(0, 8)
  }, 250)
})
function chooseRecord(option: RecordOption) {
  table.value = option.table
  recordId.value = String(option.recordId)
  recordTable.value = option.table
  recordLabel.value = option.label
  recordQuery.value = option.label
  recordOptions.value = []
}
watch(table, (value) => {
  if (recordTable.value && value !== recordTable.value) clearRecord()
  recordOptions.value = []
})
onBeforeUnmount(() => {
  clearTimeout(userTimer)
  clearTimeout(recordTimer)
})

const canSearchRecord = computed(() => !table.value || table.value === 'assets' || table.value === 'tickets')

// Fechas locales del input -> ISO; "hasta" incluye el día completo.
const filters = computed<AuditFilters>(() => ({
  table: table.value || undefined,
  recordId: /^\d+$/.test(recordId.value) ? Number(recordId.value) : undefined,
  userId: /^\d+$/.test(userId.value) ? Number(userId.value) : undefined,
  from: from.value ? new Date(`${from.value}T00:00:00`).toISOString() : undefined,
  to: to.value ? new Date(`${to.value}T23:59:59.999`).toISOString() : undefined,
}))
watch(filters, () => (page.value = 1))

function load() {
  error.value = ''
  historyApi
    .list(filters.value, page.value)
    .then((r) => {
      error.value = ''
      result.value = r
    })
    .catch((err) => (error.value = err instanceof ApiError ? err.message : 'No se pudo cargar el historial.'))
}
watch([filters, page], load, { immediate: true })

const ACTION_CHIP: Record<string, string> = {
  INSERT: 'chip-success',
  UPDATE: 'chip-info',
  DELETE: 'chip-danger',
}
const ACTION_LABEL: Record<string, string> = { INSERT: 'Alta', UPDATE: 'Cambio', DELETE: 'Baja' }
// Nombre legible de cada tabla de la bitácora; una tabla nueva se muestra con su nombre técnico.
const TABLE_LABEL: Record<string, string> = {
  acquisitions: 'Compra',
  app_users: 'Usuario',
  asset_assignments: 'Asignación',
  asset_components: 'Componente',
  asset_disposals: 'Baja de equipo',
  asset_movements: 'Movimiento',
  asset_software: 'Software instalado',
  asset_warranties: 'Garantía',
  assets: 'Activo',
  documents: 'Documento',
  incidents: 'Incidente',
  inventory_records: 'Registro de conteo',
  inventory_sessions: 'Levantamiento',
  locations: 'Ubicación',
  maintenance_records: 'Mantenimiento',
  manufacturers: 'Fabricante',
  models: 'Modelo',
  roles: 'Rol',
  software: 'Programa',
  software_license_assignments: 'Asignación de licencia',
  software_licenses: 'Licencia',
  suppliers: 'Proveedor',
  ticket_comments: 'Comentario de ticket',
  tickets: 'Ticket',
  user_external_logins: 'Cuenta vinculada',
}
const input = 'min-h-[44px] rounded-md border border-border bg-background px-2.5 text-sm text-foreground'
const optionButton = 'block w-full cursor-pointer px-3 py-2 text-left text-sm text-foreground hover:bg-muted focus-visible:bg-muted'
</script>

<template>
  <UiBasePage class="space-y-4">
    <header>
      <h1 class="font-display text-2xl font-semibold text-foreground">Historial</h1>
      <p class="mt-1 text-sm text-muted-foreground">Bitácora de todos los cambios: quién, cuándo y qué cambió.</p>
    </header>

    <div class="flex flex-wrap gap-2">
      <label class="sr-only" for="h-table">Tipo de registro</label>
      <select id="h-table" v-model="table" :class="[input, 'cursor-pointer']">
        <option value="">Todos los registros</option>
        <option v-for="t in tables" :key="t" :value="t">{{ TABLE_LABEL[t] ?? t }}</option>
      </select>

      <div v-if="canSearchRecord" class="relative">
        <label class="sr-only" for="h-record">Buscar registro por código o título</label>
        <input
          id="h-record"
          v-model="recordQuery"
          type="search"
          autocomplete="off"
          placeholder="Equipo o ticket (código o título)"
          :class="[input, 'w-64']"
          :aria-expanded="recordOptions.length > 0"
        />
        <ul v-if="recordOptions.length" class="absolute z-20 mt-1 w-full overflow-hidden rounded-md border border-border bg-card shadow-lg">
          <li v-for="o in recordOptions" :key="o.key">
            <button type="button" :class="optionButton" @click="chooseRecord(o)">
              <span class="font-medium">{{ o.label }}</span>
              <span class="block text-xs text-muted-foreground">{{ TABLE_LABEL[o.table] }}</span>
            </button>
          </li>
        </ul>
      </div>

      <div class="relative">
        <label class="sr-only" for="h-user">Buscar usuario por nombre o correo</label>
        <input
          id="h-user"
          v-model="userQuery"
          type="search"
          autocomplete="off"
          placeholder="Usuario (nombre o correo)"
          :class="[input, 'w-64']"
          :aria-expanded="userOptions.length > 0"
        />
        <ul v-if="userOptions.length" class="absolute z-20 mt-1 w-full overflow-hidden rounded-md border border-border bg-card shadow-lg">
          <li v-for="u in userOptions" :key="u.userId">
            <button type="button" :class="optionButton" @click="chooseUser(u)">{{ u.label }}</button>
          </li>
        </ul>
      </div>

      <label class="flex items-center gap-1.5 text-sm text-secondary" for="h-from">Desde <input id="h-from" v-model="from" type="date" :class="input" /></label>
      <label class="flex items-center gap-1.5 text-sm text-secondary" for="h-to">Hasta <input id="h-to" v-model="to" type="date" :class="input" /></label>
    </div>

    <div v-if="error" role="alert" class="flex flex-wrap items-center justify-between gap-2 rounded-md bg-destructive/10 px-3 py-2 text-sm text-destructive-ink">
      <span>{{ error }}</span>
      <UiButton @click="load">Reintentar</UiButton>
    </div>
    <UiLoading v-if="!result && !error">Cargando historial…</UiLoading>
    <p v-else-if="result && result.items.length === 0" class="text-sm text-muted-foreground">Sin movimientos con esos filtros.</p>

    <ol v-else-if="result" class="space-y-2">
      <li v-for="item in result.items" :key="item.auditLogId" class="rounded-lg border border-border bg-card px-4 py-3">
        <div class="mb-1.5 flex flex-wrap items-center gap-x-3 gap-y-1 text-sm">
          <span :class="['chip', ACTION_CHIP[item.action]]">{{ ACTION_LABEL[item.action] ?? item.action }}</span>
          <span class="font-medium text-foreground">{{ TABLE_LABEL[item.tableName] ?? item.tableName }} #{{ item.recordId }}</span>
          <span class="text-muted-foreground">{{ item.performedByUsername ?? 'sistema' }}, {{ formatDateTime(item.performedAt) }}</span>
        </div>
        <AuditChanges :old-data="item.oldData" :new-data="item.newData" />
      </li>
    </ol>

    <nav v-if="result && result.totalPages > 1" class="flex items-center justify-between" aria-label="Paginación del historial">
      <p class="text-sm text-muted-foreground">Página {{ result.pageNumber }} de {{ result.totalPages }} ({{ formatNumber(result.totalCount) }} eventos)</p>
      <div class="flex gap-2">
        <UiButton :disabled="page <= 1" @click="page--">Anterior</UiButton>
        <UiButton :disabled="page >= result.totalPages" @click="page++">Siguiente</UiButton>
      </div>
    </nav>
  </UiBasePage>
</template>
