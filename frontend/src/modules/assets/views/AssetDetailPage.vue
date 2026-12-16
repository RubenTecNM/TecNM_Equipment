<script setup lang="ts">
import UiBasePage from '../../../shared/components/UiBasePage.vue'
import { computed, onBeforeUnmount, reactive, ref, watch } from 'vue'
import { useRoute } from 'vue-router'
import { ApiError } from '../../../shared/api/http'
import UiField from '../../../shared/components/UiField.vue'
import UiButton from '../../../shared/components/UiButton.vue'
import AssetDirectoryLookup from '../components/AssetDirectoryLookup.vue'
import AssetComponentsSection from '../components/AssetComponentsSection.vue'
import AssignmentVoucherPanel from '../components/AssignmentVoucherPanel.vue'
import AssetDisposalSection from '../components/AssetDisposalSection.vue'
import AssetDocumentsSection from '../components/AssetDocumentsSection.vue'
import AssetMaintenanceSection from '../components/AssetMaintenanceSection.vue'
import AssetOsSection from '../components/AssetOsSection.vue'
import AssetSoftwareSection from '../components/AssetSoftwareSection.vue'
import AssetTimelineSection from '../components/AssetTimelineSection.vue'
import AssetWarrantySection from '../components/AssetWarrantySection.vue'
import UiLoading from '../../../shared/components/UiLoading.vue'
import { useAuth } from '../../../shared/hooks/useAuth'
import { formatDate, formatDateTime } from '../../../shared/utils/format'
import { assetsApi, catalogName } from '../api'
import { assetStatusView } from '../status'
import AssetTag from '../../../shared/components/AssetTag.vue'
import { downloadFile } from '../../../shared/utils/download'
import type {
  AssetAssignment,
  AssetDetail,
  AssetMovement,
  GetCatalogsResponse,
  LocationItem,
  PagedResult,
  UserItem,
} from '../types'

type LoadState = 'loading' | 'not-found' | 'error' | 'ready'

const route = useRoute()
const { hasPermission } = useAuth()

const printingLabel = ref(false)
const labelError = ref('')
async function printLabel() {
  if (!detail.value) return
  printingLabel.value = true
  labelError.value = ''
  try {
    await downloadFile(`/api/assets/labels.pdf?ids=${detail.value.assetId}`)
  } catch (err) {
    labelError.value = err instanceof ApiError ? err.message : 'No se pudo generar la etiqueta.'
  } finally {
    printingLabel.value = false
  }
}
const numericId = computed(() => Number(route.params.assetId))
const isValidId = computed(() => Number.isInteger(numericId.value))

const state = ref<LoadState>('loading')
const detail = ref<AssetDetail | null>(null)
const catalogs = ref<GetCatalogsResponse | null>(null)
const locations = ref<LocationItem[]>([])
const movements = ref<PagedResult<AssetMovement> | null>(null)
const movementsPage = ref(1)
const movementsError = ref('')
const assignments = ref<AssetAssignment[] | null>(null)
const assignmentsError = ref('')

const movementForm = reactive({ toLocationId: '', movementReasonId: '', notes: '' })
const assignmentForm = reactive({ assignedTo: '', assignmentTypeId: '', locationId: '', notes: '' })
const userSearch = ref('')
const users = ref<UserItem[]>([])
const submitting = ref<'movement' | 'assignment' | null>(null)
const formError = ref('')
const detailLoading = ref(false)

// Bloquea los formularios mientras hay una operación o una recarga de la
// ficha en curso (evita un falso 409 por enviar con la versión de antes).
const busy = computed(() => submitting.value !== null || detailLoading.value)

async function loadDetail() {
  detailLoading.value = true
  try {
    const [d, c, l] = await Promise.all([
      assetsApi.getById(numericId.value),
      // Un catálogo roto no debe ocultar la ficha: los combos quedan vacíos y
      // los nombres de tipo/estado caen al código.
      assetsApi.catalogs().catch(() => null),
      // GET /api/locations exige locations.view; sin él la ficha carga igual
      // y la ubicación se muestra como "—".
      assetsApi.locations().catch(() => [] as LocationItem[]),
    ])
    detail.value = d
    catalogs.value = c
    locations.value = l
  } finally {
    detailLoading.value = false
  }
}

async function loadMovements() {
  movementsError.value = ''
  try {
    movements.value = await assetsApi.getMovements(numericId.value, movementsPage.value)
  } catch (err) {
    movementsError.value = err instanceof ApiError ? err.message : 'No se pudieron cargar los movimientos.'
  }
}

async function loadAssignments() {
  assignmentsError.value = ''
  try {
    assignments.value = await assetsApi.getAssignments(numericId.value)
  } catch (err) {
    assignmentsError.value = err instanceof ApiError ? err.message : 'No se pudieron cargar las asignaciones.'
  }
}

// Un 409 significa que otra persona modificó el activo: se recargan los
// datos automáticamente; los botones quedan deshabilitados mientras tanto.
function operationError(err: unknown, fallback: string): string {
  if (err instanceof ApiError && err.status === 409) {
    loadDetail().catch(() => {
      // La recarga es automática; si falla, el usuario recarga a mano.
    })
    return 'Otra persona modificó este activo. Recargamos los datos; revísalos e intenta de nuevo.'
  }
  return err instanceof ApiError ? err.message : fallback
}

// Carga inicial (y al cambiar de activo en la misma vista).
function loadAsset() {
  if (!isValidId.value) return
  movements.value = null
  assignments.value = null
  movementsError.value = ''
  assignmentsError.value = ''
  state.value = 'loading'
  loadDetail()
    .then(() => (state.value = 'ready'))
    .catch((err) => {
      state.value = err instanceof ApiError && err.status === 404 ? 'not-found' : 'error'
    })
}
watch(numericId, loadAsset, { immediate: true })

// Movimientos y asignaciones: cada llamada por su cuenta (un fallo no vacía la otra).
watch(
  [state, movementsPage],
  () => {
    if (state.value !== 'ready') return
    void loadMovements()
    void loadAssignments()
  },
  { immediate: true },
)

// Búsqueda de usuarios con debounce de 200 ms.
let userTimer: ReturnType<typeof setTimeout> | undefined
watch(
  userSearch,
  (search) => {
    clearTimeout(userTimer)
    userTimer = setTimeout(() => {
      assetsApi
        .users(search)
        .then((list) => (users.value = list))
        .catch(() => (users.value = []))
    }, 200)
  },
  { immediate: true },
)
onBeforeUnmount(() => clearTimeout(userTimer))

// Persona dada de alta/elegida desde LoginControl: se agrega a la lista y se selecciona.
function selectDirectoryUser(p: { userId: number; fullName: string }) {
  if (!users.value.some((u) => u.userId === p.userId)) {
    users.value = [{ userId: p.userId, username: '', firstName: p.fullName, lastName: '', roleCode: '', status: '' }, ...users.value]
  }
  assignmentForm.assignedTo = String(p.userId)
}

// Dado de baja es terminal: sin movimientos, asignaciones ni tickets nuevos.
const isDisposed = computed(() => detail.value?.statusCode === 'DADO_DE_BAJA')
const canAssign = computed(() => hasPermission('assignments.manage'))
const canMove = computed(() => hasPermission('assets.move'))
const activeAssignment = computed(() => assignments.value?.find((a) => a.isActive) ?? null)

function assignedName(a: AssetAssignment): string {
  const u = users.value.find((x) => x.userId === a.assignedTo)
  const full = u ? `${u.firstName} ${u.lastName}`.trim() : ''
  return full || a.assignedToUsername
}

// Índice de la ficha: solo las secciones que la persona puede ver (van con sus permisos).
const sectionLinks = computed(() => {
  const links = [
    { id: 'datos-generales', label: 'Datos generales' },
    { id: 'movimientos', label: 'Movimientos' },
    { id: 'asignaciones', label: 'Asignaciones' },
  ]
  if (hasPermission('maintenance.view')) links.push({ id: 'mantenimiento', label: 'Mantenimiento' })
  if (hasPermission('components.manage')) links.push({ id: 'componentes', label: 'Componentes' })
  if (hasPermission('software.manage')) {
    links.push({ id: 'sistema-operativo', label: 'Sistema operativo' })
    links.push({ id: 'software-instalado', label: 'Software' })
  }
  if (hasPermission('procurement.manage')) links.push({ id: 'garantias', label: 'Garantías' })
  links.push({ id: 'documentos', label: 'Documentos' })
  if (hasPermission('history.view')) links.push({ id: 'linea-tiempo', label: 'Línea de tiempo' })
  if (isDisposed.value || hasPermission('assets.delete'))
    links.push({ id: isDisposed.value ? 'baja-formal' : 'dar-de-baja', label: 'Baja' })
  return links
})

const statusView = computed(() => assetStatusView(detail.value?.statusCode ?? ''))

function onDisposalConflict() {
  formError.value = operationError(new ApiError('', 409), '')
}

const currentLocationName = computed(
  () => locations.value.find((l) => l.locationId === detail.value?.currentLocationId)?.name ?? '—',
)
const assetTypeName = computed(() => catalogName(catalogs.value?.assetTypes, detail.value?.assetTypeCode ?? ''))
const assetStatusName = computed(() => catalogName(catalogs.value?.assetStatuses, detail.value?.statusCode ?? ''))

async function handleMovementSubmit() {
  formError.value = ''
  if (!detail.value) return
  if (!movementForm.toLocationId || !movementForm.movementReasonId) {
    formError.value = 'Selecciona ubicación de destino y motivo.'
    return
  }
  submitting.value = 'movement'
  try {
    // La versión mostrada en pantalla es la que se envía como expectedVersion.
    await assetsApi.createMovement(numericId.value, detail.value.version, {
      toLocationId: Number(movementForm.toLocationId),
      movementReasonId: Number(movementForm.movementReasonId),
      notes: movementForm.notes.trim() || undefined,
    })
    Object.assign(movementForm, { toLocationId: '', movementReasonId: '', notes: '' })
    await Promise.all([loadDetail(), loadMovements()])
  } catch (err) {
    formError.value = operationError(err, 'No se pudo registrar el movimiento.')
  } finally {
    submitting.value = null
  }
}

async function handleAssignmentSubmit() {
  formError.value = ''
  if (!detail.value) return
  if (!assignmentForm.assignedTo || !assignmentForm.assignmentTypeId) {
    formError.value = 'Selecciona usuario y tipo de asignación.'
    return
  }
  submitting.value = 'assignment'
  try {
    await assetsApi.createAssignment(numericId.value, detail.value.version, {
      assignedTo: Number(assignmentForm.assignedTo),
      assignmentTypeId: Number(assignmentForm.assignmentTypeId),
      locationId: assignmentForm.locationId ? Number(assignmentForm.locationId) : null,
      notes: assignmentForm.notes.trim() || undefined,
    })
    Object.assign(assignmentForm, { assignedTo: '', assignmentTypeId: '', locationId: '', notes: '' })
    await Promise.all([loadDetail(), loadAssignments()])
  } catch (err) {
    formError.value = operationError(err, 'No se pudo registrar la asignación.')
  } finally {
    submitting.value = null
  }
}

async function handleReturn(assignmentId: number) {
  formError.value = ''
  if (!detail.value) return
  try {
    await assetsApi.returnAssignment(numericId.value, assignmentId, detail.value.version)
    await Promise.all([loadDetail(), loadAssignments()])
  } catch (err) {
    formError.value = operationError(err, 'No se pudo devolver la asignación.')
  }
}

const inputClass = 'min-h-[44px] w-full rounded-md border border-border bg-background px-3 text-foreground'
const selectClass = 'min-h-[44px] w-full cursor-pointer rounded-md border border-border bg-background px-2.5 text-foreground'
</script>

<template>
  <UiBasePage>
    <UiLoading v-if="isValidId && state === 'loading'">Cargando ficha del activo…</UiLoading>

    <div v-else-if="!isValidId || state === 'not-found'" class="space-y-3">
      <p class="font-medium text-foreground">Activo no encontrado</p>
      <RouterLink to="/assets" class="text-sm text-primary underline-offset-2 hover:underline">Volver a activos</RouterLink>
    </div>

    <div v-else-if="state === 'error' || !detail" role="alert" class="flex flex-wrap items-center gap-3 text-sm text-destructive-ink">
      <span>No se pudo cargar la ficha del activo.</span>
      <UiButton @click="loadAsset">Reintentar</UiButton>
    </div>

    <div v-else class="space-y-6">
      <header class="space-y-1">
        <RouterLink to="/assets" class="inline-flex min-h-[44px] items-center text-sm text-primary underline-offset-2 hover:underline">← Activos</RouterLink>
        <div class="flex flex-wrap items-center gap-3">
          <h1><AssetTag :code="detail.inventoryCode" size="lg" /></h1>
          <span class="chip chip-plain">{{ assetTypeName }}</span>
          <span :class="['chip', statusView.chip]">{{ assetStatusName }}</span>
          <span class="ml-auto flex flex-wrap gap-2">
            <!-- La etiqueta con QR (código de inventario) para pegar en el equipo; misma hoja que en Activos. -->
            <button
              v-if="!isDisposed"
              type="button"
              :disabled="printingLabel"
              class="inline-flex min-h-[44px] cursor-pointer items-center rounded-md border border-border bg-card px-4 text-sm text-foreground transition-colors duration-150 hover:bg-muted disabled:cursor-wait disabled:opacity-60"
              @click="printLabel"
            >
              {{ printingLabel ? 'Generando…' : 'Imprimir etiqueta' }}
            </button>
            <!-- Ticket de soporte con este equipo ya elegido (módulo tickets). -->
            <RouterLink
              v-if="hasPermission('tickets.create') && !isDisposed"
              :to="{ path: '/tickets', query: { nuevo: '1', assetId: String(detail.assetId) } }"
              class="inline-flex min-h-[44px] items-center rounded-md border border-border bg-card px-4 text-sm text-foreground transition-colors duration-150 hover:bg-muted"
            >
              Reportar problema
            </RouterLink>
          </span>
        </div>
        <p v-if="labelError" role="alert" class="text-sm text-destructive-ink">{{ labelError }}</p>
        <!-- Qué significa el estado y qué se puede hacer: antes solo se sabía al chocar con el error. -->
        <p v-if="statusView.help" class="flex items-stretch gap-3 pt-2 text-sm text-secondary">
          <span :class="['w-1 shrink-0 rounded-full', statusView.fill]" aria-hidden="true" />
          {{ statusView.help }}
        </p>
      </header>

      <p v-if="formError" role="alert" class="rounded-md bg-destructive/10 px-3 py-2 text-sm text-destructive-ink">
        {{ formError }}
      </p>

      <!-- Lo primero que se busca del equipo: estado, dónde está y quién lo tiene. -->
      <section aria-labelledby="resumen-activo" class="rounded-lg border border-border bg-card p-5">
        <h2 id="resumen-activo" class="mb-3 font-display text-base font-semibold text-foreground">Resumen</h2>
        <dl class="grid gap-x-8 gap-y-3 sm:grid-cols-2 lg:grid-cols-4">
          <UiField label="Estado">
            <span :class="['chip', statusView.chip]">{{ assetStatusName }}</span>
          </UiField>
          <UiField label="Ubicación actual">
            <RouterLink
              v-if="detail.currentLocationId !== null"
              :to="`/locations/${detail.currentLocationId}`"
              class="text-primary underline-offset-2 hover:underline"
            >
              {{ currentLocationName }}
            </RouterLink>
            <template v-else>—</template>
          </UiField>
          <UiField label="Asignación vigente">
            <template v-if="activeAssignment">
              {{ activeAssignment.assignmentTypeName }}, desde el {{ formatDate(activeAssignment.assignedAt) }}
            </template>
            <span v-else-if="assignments === null && !assignmentsError" class="text-muted-foreground">…</span>
            <span v-else-if="assignmentsError" class="text-muted-foreground">No disponible</span>
            <span v-else class="text-muted-foreground">Sin asignación vigente</span>
          </UiField>
          <UiField label="Responsable">
            <template v-if="activeAssignment">{{ assignedName(activeAssignment) }}</template>
            <span v-else-if="assignments === null && !assignmentsError" class="text-muted-foreground">…</span>
            <span v-else-if="assignmentsError" class="text-muted-foreground">No disponible</span>
            <span v-else class="text-muted-foreground">Nadie</span>
          </UiField>
        </dl>
      </section>

      <nav aria-label="Secciones de la ficha" class="flex flex-wrap gap-1.5">
        <a
          v-for="link in sectionLinks"
          :key="link.id"
          :href="`#${link.id}`"
          class="inline-flex min-h-[44px] items-center rounded-full border border-border bg-card px-3.5 text-sm text-secondary transition-colors duration-150 hover:border-accent hover:text-foreground"
        >
          {{ link.label }}
        </a>
      </nav>

      <div class="grid gap-6 xl:grid-cols-2 xl:items-start">
        <div class="space-y-6">
          <section aria-labelledby="datos-generales" class="rounded-lg border border-border bg-card p-5">
            <h2 id="datos-generales" class="mb-3 font-display text-base font-semibold text-foreground">Datos generales</h2>
            <dl class="grid gap-x-8 gap-y-3 sm:grid-cols-2">
              <UiField label="Fabricante" :value="detail.manufacturerName" />
              <UiField label="Modelo" :value="detail.modelName" />
              <UiField label="Serie" :value="detail.serialNumber" />
              <UiField label="Hostname" :value="detail.hostname" />
            </dl>
            <dl v-if="detail.notes" class="mt-3 border-t border-border pt-3">
              <UiField label="Notas" :value="detail.notes" />
            </dl>
          </section>

          <section aria-labelledby="movimientos" class="rounded-lg border border-border border-t-2 border-t-accent/60 bg-card p-5">
            <h2 id="movimientos" class="mb-3 font-display text-base font-semibold text-foreground">Movimientos de ubicación</h2>

            <div v-if="movementsError" role="alert" class="mb-5 flex flex-wrap items-center justify-between gap-2 rounded-md bg-destructive/10 px-3 py-2 text-sm text-destructive-ink">
              <span>{{ movementsError }}</span>
              <UiButton @click="loadMovements">Reintentar</UiButton>
            </div>
            <p v-else-if="movements === null" class="mb-5 text-sm text-muted-foreground">Cargando movimientos…</p>

            <div v-if="!movementsError && movements && movements.items.length > 0" class="mb-5 overflow-x-auto rounded-md border border-border">
              <table class="w-full text-left text-sm">
                <thead>
                  <tr class="border-b border-border bg-muted">
                    <th scope="col" class="px-3 py-2 font-semibold text-foreground">Fecha</th>
                    <th scope="col" class="px-3 py-2 font-semibold text-foreground">Origen</th>
                    <th scope="col" class="px-3 py-2 font-semibold text-foreground">Destino</th>
                    <th scope="col" class="px-3 py-2 font-semibold text-foreground">Motivo</th>
                    <th scope="col" class="px-3 py-2 font-semibold text-foreground">Por</th>
                  </tr>
                </thead>
                <tbody>
                  <tr v-for="movement in movements.items" :key="movement.assetMovementId" class="border-b border-border last:border-0">
                    <td class="px-3 py-2.5 text-secondary">{{ formatDateTime(movement.movedAt) }}</td>
                    <td class="px-3 py-2.5 text-secondary">{{ movement.fromLocationName ?? '—' }}</td>
                    <td class="px-3 py-2.5 font-medium text-foreground">{{ movement.toLocationName }}</td>
                    <td class="px-3 py-2.5 text-secondary">{{ movement.movementReasonName }}</td>
                    <td class="px-3 py-2.5 text-secondary">{{ movement.movedByUsername }}</td>
                  </tr>
                </tbody>
              </table>
            </div>

            <p v-if="!movementsError && movements && movements.items.length === 0" class="mb-5 text-sm text-muted-foreground">Sin movimientos registrados.</p>

            <nav v-if="!movementsError && movements && movements.totalPages > 1" class="mb-5 flex items-center gap-2" aria-label="Paginación de movimientos">
              <UiButton :disabled="movementsPage <= 1" @click="movementsPage--">Anterior</UiButton>
              <span class="text-sm text-muted-foreground">Página {{ movements.pageNumber }} de {{ movements.totalPages }}</span>
              <UiButton :disabled="movementsPage >= movements.totalPages" @click="movementsPage++">Siguiente</UiButton>
            </nav>

            <h3 v-if="!isDisposed && canMove" class="mb-2 text-sm font-semibold text-foreground">Registrar movimiento</h3>
            <form v-if="!isDisposed && canMove" class="grid gap-3 sm:grid-cols-2" novalidate @submit.prevent="handleMovementSubmit">
              <div>
                <label for="to-location" class="mb-1 block text-sm font-medium text-foreground">Ubicación de destino</label>
                <select id="to-location" v-model="movementForm.toLocationId" :class="selectClass">
                  <option value="">Selecciona una ubicación</option>
                  <option v-for="location in locations" :key="location.locationId" :value="String(location.locationId)">
                    {{ location.name }} ({{ location.code }})
                  </option>
                </select>
              </div>
              <div>
                <label for="movement-reason" class="mb-1 block text-sm font-medium text-foreground">Motivo</label>
                <select id="movement-reason" v-model="movementForm.movementReasonId" :class="selectClass">
                  <option value="">Selecciona un motivo</option>
                  <option v-for="reason in catalogs?.movementReasons ?? []" :key="reason.id" :value="String(reason.id)">
                    {{ reason.name }}
                  </option>
                </select>
              </div>
              <div class="sm:col-span-2">
                <label for="movement-notes" class="mb-1 block text-sm font-medium text-foreground">Notas</label>
                <input id="movement-notes" v-model="movementForm.notes" type="text" :class="inputClass" placeholder="Observaciones del movimiento (opcional)" />
              </div>
              <div class="sm:col-span-2">
                <UiButton type="submit" variant="primary" :disabled="busy">
                  {{ submitting === 'movement' ? 'Registrando…' : 'Registrar movimiento' }}
                </UiButton>
              </div>
            </form>
          </section>

          <section aria-labelledby="asignaciones" class="rounded-lg border border-border border-t-2 border-t-accent/60 bg-card p-5">
            <h2 id="asignaciones" class="mb-3 font-display text-base font-semibold text-foreground">Asignaciones</h2>

            <div v-if="assignmentsError" role="alert" class="mb-5 flex flex-wrap items-center justify-between gap-2 rounded-md bg-destructive/10 px-3 py-2 text-sm text-destructive-ink">
              <span>{{ assignmentsError }}</span>
              <UiButton @click="loadAssignments">Reintentar</UiButton>
            </div>
            <p v-else-if="assignments === null" class="mb-5 text-sm text-muted-foreground">Cargando asignaciones…</p>
            <p v-else-if="assignments.length === 0" class="mb-5 text-sm text-muted-foreground">Sin asignaciones registradas.</p>

            <ul v-else class="mb-5 space-y-2">
              <li
                v-for="assignment in assignments"
                :key="assignment.assetAssignmentId"
                class="flex flex-wrap items-center gap-x-4 gap-y-1 rounded-md border border-border px-3 py-2.5 text-sm"
              >
                <span class="font-medium text-foreground">{{ assignedName(assignment) }}</span>
                <span class="text-secondary">{{ assignment.assignmentTypeName }}</span>
                <span class="text-secondary">{{ assignment.locationName ?? 'Sin ubicación de entrega' }}</span>
                <span class="text-muted-foreground">
                  {{ formatDate(assignment.assignedAt) }}<template v-if="assignment.returnedAt"> → {{ formatDate(assignment.returnedAt) }}</template>
                </span>
                <span v-if="assignment.isActive" class="chip chip-success">Activa</span>
                <span v-else class="chip chip-neutral">Devuelta</span>
                <UiButton
                  v-if="assignment.isActive && canAssign"
                  :disabled="busy"
                  class="ml-auto"
                  @click="handleReturn(assignment.assetAssignmentId)"
                >
                  Devolver
                </UiButton>
                <AssignmentVoucherPanel :asset-id="numericId" :assignment="assignment" :can-manage="canAssign && !isDisposed" />
              </li>
            </ul>

            <h3 v-if="!isDisposed && canAssign" class="mb-2 text-sm font-semibold text-foreground">Asignar activo</h3>
            <form v-if="!isDisposed && canAssign" class="grid gap-3 sm:grid-cols-2" novalidate @submit.prevent="handleAssignmentSubmit">
              <div>
                <label for="assigned-to" class="mb-1 block text-sm font-medium text-foreground">Usuario</label>
                <input
                  id="assigned-to-search"
                  v-model="userSearch"
                  type="search"
                  placeholder="Busca por nombre o usuario"
                  :class="['mb-1.5', inputClass]"
                  aria-label="Buscar usuario"
                />
                <select id="assigned-to" v-model="assignmentForm.assignedTo" :class="selectClass">
                  <option value="">Selecciona un usuario</option>
                  <option v-for="user in users" :key="user.userId" :value="String(user.userId)">
                    {{ user.firstName }} {{ user.lastName }}<template v-if="user.username"> ({{ user.username }})</template>
                  </option>
                </select>
                <AssetDirectoryLookup v-if="hasPermission('users.import')" @select="selectDirectoryUser" />
              </div>
              <div>
                <label for="assignment-type" class="mb-1 block text-sm font-medium text-foreground">Tipo de asignación</label>
                <select id="assignment-type" v-model="assignmentForm.assignmentTypeId" :class="selectClass">
                  <option value="">Selecciona un tipo</option>
                  <option v-for="type in catalogs?.assignmentTypes ?? []" :key="type.id" :value="String(type.id)">
                    {{ type.name }}
                  </option>
                </select>
              </div>
              <div>
                <label for="assignment-location" class="mb-1 block text-sm font-medium text-foreground">Ubicación de entrega</label>
                <select id="assignment-location" v-model="assignmentForm.locationId" :class="selectClass">
                  <option value="">Ninguna</option>
                  <option v-for="location in locations" :key="location.locationId" :value="String(location.locationId)">
                    {{ location.name }}
                  </option>
                </select>
              </div>
              <div>
                <label for="assignment-notes" class="mb-1 block text-sm font-medium text-foreground">Notas</label>
                <input id="assignment-notes" v-model="assignmentForm.notes" type="text" :class="inputClass" placeholder="Observaciones (opcional)" />
              </div>
              <div class="sm:col-span-2">
                <UiButton type="submit" variant="primary" :disabled="busy">
                  {{ submitting === 'assignment' ? 'Asignando…' : 'Asignar' }}
                </UiButton>
              </div>
            </form>
          </section>
        </div>

        <div class="space-y-6">
          <AssetMaintenanceSection :asset="detail" @changed="loadDetail" />

          <AssetComponentsSection :asset-id="detail.assetId" :disposed="isDisposed" :in-maintenance="detail.statusCode === 'EN_MANTENIMIENTO'" :component-types="catalogs?.componentTypes ?? []" />

          <AssetOsSection :asset-id="detail.assetId" :disposed="isDisposed" />
          <AssetSoftwareSection :asset-id="detail.assetId" :disposed="isDisposed" />

          <AssetWarrantySection :asset-id="detail.assetId" />

          <AssetDocumentsSection :asset-id="detail.assetId" />

          <AssetTimelineSection :asset-id="detail.assetId" />

          <!-- La baja es irreversible: va al final de la ficha, después de lo informativo. -->
          <AssetDisposalSection :asset="detail" :catalogs="catalogs" @changed="loadDetail" @conflict="onDisposalConflict" />
        </div>
      </div>
    </div>
  </UiBasePage>
</template>
