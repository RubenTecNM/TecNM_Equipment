// Avisos emergentes: recuadro dentro del sistema si está a la vista; aviso de Windows si no.
// El hub solo trae el contador; aquí se pide la lista y se anuncia lo que no se había visto.

import { ref } from 'vue'
import { notificationsApi } from '../api/notifications'
import { DESKTOP_STORAGE_KEY, SHOWN_STORAGE_KEY, alertFor, newNotifications, readFlag, writeFlag } from './notificationsLogic'
import type { AlertView } from './notificationsLogic'

const PAGE_SIZE = 20
// Margen para que una pestaña a la vista muestre su recuadro antes de que otra, oculta, mande el de Windows.
const HIDDEN_TAB_WAIT_MS = 1500

// Los avisos que llegan casi juntos salen en un solo recuadro.
const GROUP_WAIT_MS = 800

export type DesktopState = 'unsupported' | 'blocked' | 'off' | 'on'

const alerts = ref<AlertView[]>([])
const desktop = ref<DesktopState>('unsupported')

// Último aviso conocido; null = todavía no se sabe qué había al entrar (eso no se anuncia).
let lastId: number | null = null
// Cambia al cerrar sesión: descarta lo que venía en camino.
let epoch = 0
let queue: Promise<void> = Promise.resolve()
let openHandler: (alert: AlertView) => void = () => {}
const desktopOpen = new Set<Notification>()

function readDesktop(): DesktopState {
  if (!window.isSecureContext || !('Notification' in window)) return 'unsupported'
  if (Notification.permission === 'denied') return 'blocked'
  return Notification.permission === 'granted' && readFlag(localStorage, DESKTOP_STORAGE_KEY) ? 'on' : 'off'
}

export function refreshDesktopState(): void {
  desktop.value = readDesktop()
}

/** Enciende o apaga los avisos de Windows en este navegador; la primera vez pide permiso (exige un clic). */
export async function toggleDesktop(): Promise<void> {
  if (desktop.value === 'on') writeFlag(localStorage, DESKTOP_STORAGE_KEY, false)
  else if ((await Notification.requestPermission()) === 'granted') writeFlag(localStorage, DESKTOP_STORAGE_KEY, true)
  refreshDesktopState()
}

/** Qué hacer al pulsar un aviso de Windows (navegar y marcarlo leído). */
export function onAlertOpen(handler: (alert: AlertView) => void): void {
  openHandler = handler
}

export function dismissAlert(key: string): void {
  alerts.value = alerts.value.filter((a) => a.key !== key)
}

/** Llamar con cada contador que mande el servidor. En cola: dos avisos seguidos no se anuncian dos veces. */
export function checkNewNotifications(): Promise<void> {
  const current = epoch
  queue = queue.then(() => announce(current)).catch(() => {
    // Sin red o sin permiso: la campana ya muestra el contador.
  })
  return queue
}

async function announce(current: number): Promise<void> {
  // La primera consulta no espera: solo anota lo que ya había.
  if (lastId !== null) await new Promise((resolve) => setTimeout(resolve, GROUP_WAIT_MS))
  if (current !== epoch) return
  const page = await notificationsApi.list({ unread: true, pageSize: PAGE_SIZE })
  if (current !== epoch) return
  const fresh = newNotifications(page.items, lastId)
  lastId = Math.max(lastId ?? 0, ...page.items.map((i) => i.id))
  const alert = alertFor(fresh)
  if (!alert) return

  if (document.visibilityState === 'visible') {
    localStorage.setItem(SHOWN_STORAGE_KEY, String(lastId))
    show(alert)
    return
  }
  const id = lastId
  setTimeout(() => {
    if (current !== epoch || Number(localStorage.getItem(SHOWN_STORAGE_KEY)) >= id) return
    // Sin aviso de Windows, el recuadro espera a que la persona vuelva.
    if (!showDesktop(alert)) show(alert)
  }, HIDDEN_TAB_WAIT_MS)
}

function show(alert: AlertView): void {
  alerts.value = [...alerts.value, alert].slice(-3)
}

function showDesktop(alert: AlertView): boolean {
  if (readDesktop() !== 'on') return false
  try {
    // Solo el título: lo puede leer cualquiera frente a la pantalla. tag: varias pestañas muestran uno solo.
    const native = new Notification(alert.title, { body: 'TecNM Tickets and Inv', tag: alert.key, icon: '/favicon.svg' })
    desktopOpen.add(native)
    native.onclose = () => desktopOpen.delete(native)
    native.onclick = () => {
      window.focus()
      native.close()
      openHandler(alert)
    }
    return true
  } catch {
    return false // Chrome en Android no permite crearlos desde la página.
  }
}

/** Cierre de sesión: nada de la persona anterior queda en pantalla. */
export function resetAlerts(): void {
  epoch++
  lastId = null
  alerts.value = []
  desktopOpen.forEach((n) => n.close())
  desktopOpen.clear()
}

export function useNotificationAlerts() {
  return { alerts, desktop }
}
