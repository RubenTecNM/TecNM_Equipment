// Lógica pura de los avisos: agrupar por tipo, títulos en español y decisión del sonido.
// Sin Vue ni DOM para poder probarla con `node --test`.

export interface NotificationLike {
  type: string
  readAt?: string | null
}

export interface NotificationGroupView<T extends NotificationLike> {
  type: string
  title: string
  unread: number
  items: T[]
}

const GROUP_TITLES: Record<string, string> = {
  'ticket.created': 'Tickets nuevos',
  'ticket.assigned': 'Tickets asignados',
  'ticket.commented': 'Comentarios en tickets',
  'ticket.resolved': 'Tickets resueltos',
  'ticket.autoclosed': 'Tickets cerrados automáticamente',
  'ticket.unassigned': 'Tickets sin asignar',
  'incident.created': 'Incidentes reportados',
  'incident.assigned': 'Incidentes asignados',
  'incident.status': 'Incidentes en reparación',
  'incident.resolved': 'Incidentes resueltos',
  'incident.unassigned': 'Incidentes sin asignar',
  'maintenance.scheduled': 'Mantenimientos programados',
  'maintenance.completed': 'Mantenimientos completados',
  'maintenance.cancelled': 'Mantenimientos cancelados',
  'maintenance.overdue': 'Mantenimientos vencidos',
  'asset.assigned': 'Equipos asignados',
  'asset.returned': 'Equipos devueltos',
  'voucher.pending': 'Vales pendientes de firma',
  'voucher.signed': 'Vales firmados',
  'inventory.differences': 'Diferencias en levantamientos',
  'user.imported': 'Usuarios importados',
  'user.role_changed': 'Cambios de rol',
  'warranty.expiring': 'Garantías por vencer',
  'disposal.acta_pending': 'Bajas pendientes de acta',
}

/** Título visible del grupo; nunca devuelve el nombre técnico del tipo. */
export function groupTitle(type: string): string {
  return GROUP_TITLES[type] ?? 'Avisos'
}

/** Agrupa por tipo conservando el orden de llegada y cuenta los no leídos de cada grupo. */
export function groupNotifications<T extends NotificationLike>(items: T[]): NotificationGroupView<T>[] {
  const map = new Map<string, NotificationGroupView<T>>()
  for (const item of items) {
    let group = map.get(item.type)
    if (!group) {
      group = { type: item.type, title: groupTitle(item.type), unread: 0, items: [] }
      map.set(item.type, group)
    }
    group.items.push(item)
    if (!item.readAt) group.unread++
  }
  return [...map.values()]
}

export const SOUND_STORAGE_KEY = 'tecnm.notificaciones.sonido'

interface ReadableStorage {
  getItem(key: string): string | null
  setItem(key: string, value: string): void
}

/** Preferencia de sonido del navegador; apagado por omisión. */
export function soundEnabled(storage: Pick<ReadableStorage, 'getItem'>): boolean {
  return readFlag(storage, SOUND_STORAGE_KEY)
}

export function setSoundEnabled(storage: Pick<ReadableStorage, 'setItem'>, enabled: boolean): void {
  writeFlag(storage, SOUND_STORAGE_KEY, enabled)
}

/** Solo suena si la preferencia está activa y el contador de no leídos subió. */
export function shouldPlaySound(previousUnread: number, nextUnread: number, enabled: boolean): boolean {
  return enabled && nextUnread > previousUnread
}

export const DESKTOP_STORAGE_KEY = 'tecnm.notificaciones.escritorio'
/** Último aviso que alguna pestaña a la vista ya mostró. */
export const SHOWN_STORAGE_KEY = 'tecnm.notificaciones.mostrado'

export function readFlag(storage: Pick<ReadableStorage, 'getItem'>, key: string): boolean {
  try {
    return storage.getItem(key) === '1'
  } catch {
    return false
  }
}

export function writeFlag(storage: Pick<ReadableStorage, 'setItem'>, key: string, enabled: boolean): void {
  try {
    storage.setItem(key, enabled ? '1' : '0')
  } catch {
    // Almacenamiento no disponible (modo privado): la preferencia no persiste.
  }
}

export interface AlertView {
  key: string
  /** Aviso que se marca leído al abrirlo; null si resume varios. */
  id: number | null
  title: string
  body: string | null
  link: string | null
}

interface AlertSource {
  id: number
  title: string
  body: string | null
  link: string | null
}

/**
 * Los que llegaron después del último conocido; null = primera consulta, nada es nuevo.
 * shortcut: un aviso confirmado tarde con un id menor no sale en recuadro (sí en la campana); comparar ids vistos si llega a notarse.
 */
export function newNotifications<T extends { id: number }>(unread: readonly T[], lastId: number | null): T[] {
  return lastId === null ? [] : unread.filter((item) => item.id > lastId)
}

/** Uno solo: ese aviso. Varios a la vez: un resumen que lleva al historial. */
export function alertFor(fresh: readonly AlertSource[]): AlertView | null {
  if (fresh.length === 0) return null
  const key = `aviso-${Math.max(...fresh.map((i) => i.id))}`
  const [only] = fresh
  return fresh.length === 1 && only
    ? { key, id: only.id, title: only.title, body: only.body, link: only.link }
    : { key, id: null, title: `Tienes ${fresh.length} avisos nuevos`, body: null, link: '/notificaciones' }
}

/** Tamaño de página del historial. */
export const HISTORY_PAGE_SIZE = 20
