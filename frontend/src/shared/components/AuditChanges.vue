<script setup lang="ts">
import { computed } from 'vue'

// Antes/después de una fila de audit_log: solo los campos que cambiaron.
const props = defineProps<{ oldData: string | null; newData: string | null }>()

function parse(json: string | null): Record<string, unknown> {
  if (!json) return {}
  try {
    const value = JSON.parse(json)
    return value && typeof value === 'object' && !Array.isArray(value) ? value : { valor: value }
  } catch {
    return { valor: json }
  }
}

// Nombres de columna en español; los técnicos (identificador de LoginControl, control de concurrencia) no se muestran.
const FIELD_LABEL: Record<string, string> = {
  TicketId: 'Ticket', Title: 'Título', Status: 'Estado', Priority: 'Prioridad', Reason: 'Motivo', Notes: 'Notas',
  AuthorId: 'Autor (id)', RequesterId: 'Solicitante (id)', AssignedTo: 'Asignado a (id)', AssignedToUsername: 'Asignado a',
  TicketCategoryId: 'Categoría (id)', TicketCommentId: 'Comentario (id)', IsInternal: 'Nota interna', ClosedAt: 'Cerrado',
  AssetId: 'Activo (id)', InventoryCode: 'Código de inventario', SerialNumber: 'Número de serie', Hostname: 'Nombre de equipo',
  AssetTypeId: 'Tipo (id)', AssetStatusId: 'Estado (id)', ModelId: 'Modelo (id)', ModelName: 'Modelo', Name: 'Nombre', ManufacturerId: 'Fabricante (id)',
  LocationId: 'Ubicación (id)', CurrentLocationId: 'Ubicación (id)', UserId: 'Usuario (id)', Username: 'Usuario',
  Email: 'Correo', Role: 'Rol', RoleId: 'Rol (id)', AuthSource: 'Origen de la cuenta', Provider: 'Proveedor',
  Source: 'Origen', PasswordChanged: 'Cambió contraseña', SessionsRevoked: 'Sesiones cerradas',
}
const HIDDEN = new Set(['Subject', 'Version'])

// Códigos internos que se muestran con su nombre legible (roles, estados).
const VALUE_LABEL: Record<string, string> = {
  ADMIN: 'Administrador',
  TECNICO: 'Técnico',
  USUARIO_GENERAL: 'Usuario general',
  DISPONIBLE: 'Disponible',
  ASIGNADO: 'Asignado',
  EN_MANTENIMIENTO: 'En mantenimiento',
  CON_FALLA: 'Con falla',
  DADO_DE_BAJA: 'Dado de baja',
  ABIERTO: 'Abierto',
  EN_ATENCION: 'En atención',
  ESPERANDO_USUARIO: 'Esperando al usuario',
  EN_DIAGNOSTICO: 'En diagnóstico',
  EN_REPARACION: 'En reparación',
  RESUELTO: 'Resuelto',
  CERRADO: 'Cerrado',
  CANCELADO: 'Cancelado',
  PROGRAMADO: 'Programado',
  EN_CURSO: 'En curso',
  COMPLETADO: 'Completado',
}

function show(value: unknown): string {
  if (value === undefined) return '—'
  if (value === null) return 'vacío'
  if (typeof value === 'boolean') return value ? 'sí' : 'no'
  if (typeof value === 'object') return JSON.stringify(value)
  const text = String(value)
  return VALUE_LABEL[text] ?? text
}

const rows = computed(() => {
  const before = parse(props.oldData)
  const after = parse(props.newData)
  const keys = [...new Set([...Object.keys(before), ...Object.keys(after)])]
  return keys
    .filter((k) => !HIDDEN.has(k) && show(before[k]) !== show(after[k]))
    .map((k) => ({ key: k, label: FIELD_LABEL[k] ?? k, before: k in before ? show(before[k]) : null, after: k in after ? show(after[k]) : null }))
})
</script>

<template>
  <dl v-if="rows.length" class="grid grid-cols-[auto_1fr] gap-x-3 gap-y-0.5 text-xs">
    <template v-for="r in rows" :key="r.key">
      <dt class="font-medium text-secondary">{{ r.label }}</dt>
      <dd class="break-all text-foreground">
        <span v-if="r.before !== null" class="text-muted-foreground line-through">{{ r.before }}</span>
        <span v-if="r.before !== null && r.after !== null" aria-hidden="true"> → </span>
        <span v-if="r.after !== null">{{ r.after }}</span>
      </dd>
    </template>
  </dl>
  <p v-else class="text-xs text-muted-foreground">Sin detalle de campos.</p>
</template>
