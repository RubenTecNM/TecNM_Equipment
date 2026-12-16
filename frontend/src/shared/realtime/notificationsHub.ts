// Conexión SignalR del hub de notificaciones: solo recibe { unread }.
// Respaldo: si no conecta (o mientras se reconecta), consulta GET /api/notifications/unread-count cada 30 s.
// Al conectar o reconectar pide unread-count para actualizar el contador.
// Al cerrar sesión se detiene y no vuelve a conectar.

import * as signalR from '@microsoft/signalr'

// Misma base que http.ts: vacía en desarrollo (proxy de Vite), VITE_API_BASE_URL en producción
// (la API vive en otro puerto que la SPA).
const apiBase = (import.meta as ImportMeta & { env?: Record<string, string | undefined> }).env?.VITE_API_BASE_URL ?? ''

export const NOTIFICATIONS_HUB_URL = `${apiBase.replace(/\/+$/, '')}/api/hubs/notifications`

export interface NotificationConnection {
  on(event: string, handler: (...args: never[]) => void): void
  onreconnecting?(handler: () => void): void
  onreconnected?(handler: () => void): void
  onclose(handler: () => void): void
  start(): Promise<void>
  stop(): Promise<void>
}

export interface NotificationsRealtimeOptions {
  hubUrl?: string
  pollIntervalMs?: number
  restartDelayMs?: number
  buildConnection?: (url: string) => NotificationConnection
  fetchUnread?: () => Promise<number>
  setIntervalImpl?: (handler: () => void, ms: number) => ReturnType<typeof setInterval>
  clearIntervalImpl?: (id: ReturnType<typeof setInterval>) => void
  setTimeoutImpl?: (handler: () => void, ms: number) => ReturnType<typeof setTimeout>
  clearTimeoutImpl?: (id: ReturnType<typeof setTimeout>) => void
}

// Sin implementación por omisión para que las pruebas de `node --test` no carguen
// axios/http.ts; quien arranca la conexión (notificationsStore) inyecta `fetchUnread`.
function unsupportedFetchUnread(): Promise<number> {
  return Promise.reject(new Error('fetchUnread no configurado'))
}

/**
 * Mantiene el contador de no leídos en vivo por SignalR y, mientras no haya conexión,
 * lo consulta cada 30 s. Los errores de red o del hub nunca rompen la interfaz.
 */
export class NotificationsRealtime {
  private readonly onUnread: (count: number) => void
  private connection: NotificationConnection | null = null
  private active = false
  private connected = false
  private pollTimer: ReturnType<typeof setInterval> | null = null
  private restartTimer: ReturnType<typeof setTimeout> | null = null

  private readonly hubUrl: string
  private readonly pollIntervalMs: number
  private readonly restartDelayMs: number
  private readonly buildConnection: (url: string) => NotificationConnection
  private readonly fetchUnread: () => Promise<number>
  private readonly setIntervalImpl: (handler: () => void, ms: number) => ReturnType<typeof setInterval>
  private readonly clearIntervalImpl: (id: ReturnType<typeof setInterval>) => void
  private readonly setTimeoutImpl: (handler: () => void, ms: number) => ReturnType<typeof setTimeout>
  private readonly clearTimeoutImpl: (id: ReturnType<typeof setTimeout>) => void

  constructor(onUnread: (count: number) => void, options: NotificationsRealtimeOptions = {}) {
    this.onUnread = onUnread
    this.hubUrl = options.hubUrl ?? NOTIFICATIONS_HUB_URL
    this.pollIntervalMs = options.pollIntervalMs ?? 30_000
    this.restartDelayMs = options.restartDelayMs ?? 5_000
    this.buildConnection =
      options.buildConnection ??
      ((url) =>
        new signalR.HubConnectionBuilder()
          .withUrl(url, { withCredentials: true })
          .withAutomaticReconnect()
          .build())
    this.fetchUnread = options.fetchUnread ?? unsupportedFetchUnread
    this.setIntervalImpl = options.setIntervalImpl ?? ((handler, ms) => setInterval(handler, ms))
    this.clearIntervalImpl = options.clearIntervalImpl ?? ((id) => clearInterval(id))
    this.setTimeoutImpl = options.setTimeoutImpl ?? ((handler, ms) => setTimeout(handler, ms))
    this.clearTimeoutImpl = options.clearTimeoutImpl ?? ((id) => clearTimeout(id))
  }

  get isConnected(): boolean {
    return this.connected
  }

  /** Arranca la conexión y, si no conecta, el respaldo por consulta. Idempotente. */
  async start(): Promise<void> {
    if (this.active) return
    this.active = true
    this.connection = this.buildConnection(this.hubUrl)
    this.connection.on('unread', (payload: unknown) => {
      const count = (payload as { unread?: number } | null)?.unread
      if (typeof count === 'number') this.onUnread(count)
    })
    // Reconexión automática: mientras reconecta no hay conexión → respaldo por consulta.
    this.connection.onreconnecting?.(() => {
      if (!this.active) return
      this.connected = false
      this.startPolling()
    })
    this.connection.onreconnected?.(() => {
      if (!this.active) return
      this.connected = true
      this.stopPolling()
      void this.refreshUnread()
    })
    this.connection.onclose(() => {
      this.connected = false
      if (this.active) this.scheduleRestartAndPoll()
    })
    await this.connect()
  }

  private async connect(): Promise<void> {
    const connection = this.connection
    if (!connection || !this.active) return
    try {
      await connection.start()
      if (!this.active) {
        await connection.stop().catch(() => {})
        return
      }
      this.connected = true
      this.stopPolling()
      void this.refreshUnread()
    } catch {
      this.connected = false
      if (this.active) this.scheduleRestartAndPoll()
    }
  }

  private scheduleRestartAndPoll(): void {
    this.startPolling()
    if (this.restartTimer !== null) return
    this.restartTimer = this.setTimeoutImpl(() => {
      this.restartTimer = null
      if (this.active && !this.connected) void this.connect()
    }, this.restartDelayMs)
  }

  private refreshUnread(): Promise<void> {
    return this.fetchUnread()
      .then((count) => {
        if (this.active) this.onUnread(count)
      })
      .catch(() => {})
  }

  private startPolling(): void {
    if (this.pollTimer !== null) return
    this.pollTimer = this.setIntervalImpl(() => {
      if (!this.active || this.connected) return
      void this.refreshUnread()
    }, this.pollIntervalMs)
  }

  private stopPolling(): void {
    if (this.pollTimer !== null) {
      this.clearIntervalImpl(this.pollTimer)
      this.pollTimer = null
    }
  }

  /** Detiene todo (cierre de sesión o desmontaje): no se reconecta ni consulta más. */
  async stop(): Promise<void> {
    this.active = false
    this.connected = false
    this.stopPolling()
    if (this.restartTimer !== null) {
      this.clearTimeoutImpl(this.restartTimer)
      this.restartTimer = null
    }
    const connection = this.connection
    this.connection = null
    if (connection) await connection.stop().catch(() => {})
  }
}

// Instancia compartida por la app: una sola conexión y un solo sonido para todas las campanas.
// useAuth la detiene al cerrar sesión.
let shared: NotificationsRealtime | null = null

export function startNotificationsRealtime(
  onUnread: (count: number) => void,
  fetchUnread?: () => Promise<number>,
): NotificationsRealtime {
  if (!shared) {
    shared = new NotificationsRealtime(onUnread, fetchUnread ? { fetchUnread } : {})
    void shared.start()
  }
  return shared
}

export async function disconnectNotificationsRealtime(): Promise<void> {
  const current = shared
  shared = null
  if (current) await current.stop()
}
