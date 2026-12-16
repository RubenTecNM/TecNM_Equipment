// Estado compartido de la campana: contador de no leídos, preferencia de sonido y una sola
// conexión en tiempo real, aunque la campana se monte en móvil y escritorio a la vez.
// El sonido suena una sola vez (aquí), nunca en cada campana.

import { ref } from 'vue'
import { notificationsApi } from '../api/notifications'
import { setSoundEnabled, shouldPlaySound, soundEnabled } from './notificationsLogic'
import { checkNewNotifications, refreshDesktopState, resetAlerts } from './notificationAlerts'
import { disconnectNotificationsRealtime, startNotificationsRealtime } from './notificationsHub'

const unread = ref(0)
const soundOn = ref(false)

let realtime = false
let subscribers = 0

function playBeep() {
  try {
    const AudioCtor =
      window.AudioContext ?? (window as unknown as { webkitAudioContext?: typeof AudioContext }).webkitAudioContext
    if (!AudioCtor) return
    const ctx = new AudioCtor()
    const oscillator = ctx.createOscillator()
    const gain = ctx.createGain()
    oscillator.type = 'sine'
    oscillator.frequency.value = 880
    gain.gain.value = 0.04
    oscillator.connect(gain).connect(ctx.destination)
    oscillator.start()
    oscillator.stop(ctx.currentTime + 0.12)
    oscillator.onended = () => void ctx.close().catch(() => {})
  } catch {
    // Audio no disponible o bloqueado: el aviso visual sigue funcionando.
  }
}

/** Fija el contador y suena solo si la preferencia está activa y el contador subió. */
function applyUnread(count: number) {
  const next = Math.max(0, count)
  const previous = unread.value
  unread.value = next
  if (shouldPlaySound(previous, next, soundOn.value)) playBeep()
}

/** Contador que manda el servidor: además de la campana, anuncia lo que sea nuevo. */
function onServerUnread(count: number) {
  applyUnread(count)
  void checkNewNotifications()
}

async function refreshCount() {
  try {
    const response = await notificationsApi.unreadCount()
    applyUnread(response.unread)
  } catch {
    // Sin red o sin permiso: el contador conserva su último valor.
  }
}

function toggleSound() {
  soundOn.value = !soundOn.value
  setSoundEnabled(localStorage, soundOn.value)
}

/** Se llama al montar cada campana; la conexión se crea con la primera y se comparte. */
export function acquireNotifications(): void {
  soundOn.value = soundEnabled(localStorage)
  refreshDesktopState()
  subscribers++
  if (!realtime) {
    realtime = true
    void checkNewNotifications() // Anota lo que ya había: eso no se anuncia.
    void refreshCount()
    startNotificationsRealtime(onServerUnread, () =>
      notificationsApi
        .unreadCount()
        .then((response) => response.unread),
    )
  }
}

/** Se llama al desmontar cada campana; la conexión se detiene cuando ya no queda ninguna. */
export function releaseNotifications(): void {
  subscribers = Math.max(0, subscribers - 1)
  if (subscribers === 0 && realtime) {
    realtime = false
    resetAlerts()
    void disconnectNotificationsRealtime().catch(() => {})
  }
}

/** Cierre de sesión: sin conexión, sin temporizadores y contador a cero. */
export async function resetNotifications(): Promise<void> {
  subscribers = 0
  realtime = false
  unread.value = 0
  resetAlerts()
  await disconnectNotificationsRealtime().catch(() => {})
}

export function useNotificationsState() {
  return {
    unread,
    soundOn,
    setUnread: applyUnread,
    refreshCount,
    toggleSound,
  }
}
