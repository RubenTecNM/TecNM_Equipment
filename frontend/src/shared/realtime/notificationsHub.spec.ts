// Tests del respaldo y la reconexión del hub (node --test, conexión y temporizadores falsos).
import { describe, test } from 'node:test'
import assert from 'node:assert/strict'
import { NotificationsRealtime, type NotificationConnection } from './notificationsHub.ts'

async function flush(): Promise<void> {
  for (let i = 0; i < 5; i++) await Promise.resolve()
}

function createFakeTimers() {
  let now = 0
  let nextId = 1
  const intervals = new Map<number, { handler: () => void; ms: number; due: number }>()
  const timeouts = new Map<number, { handler: () => void; due: number }>()

  const api = {
    setIntervalImpl: (handler: () => void, ms: number) => {
      const id = nextId++
      intervals.set(id, { handler, ms, due: now + ms })
      return id as unknown as ReturnType<typeof setInterval>
    },
    clearIntervalImpl: (id: ReturnType<typeof setInterval>) => {
      intervals.delete(id as unknown as number)
    },
    setTimeoutImpl: (handler: () => void, ms: number) => {
      const id = nextId++
      timeouts.set(id, { handler, due: now + ms })
      return id as unknown as ReturnType<typeof setTimeout>
    },
    clearTimeoutImpl: (id: ReturnType<typeof setTimeout>) => {
      timeouts.delete(id as unknown as number)
    },
    activeTimers: () => intervals.size + timeouts.size,
    async advance(ms: number) {
      const target = now + ms
      while (true) {
        let earliest: { due: number; run: () => void } | null = null
        for (const [id, t] of intervals) {
          if (t.due <= target && (!earliest || t.due < earliest.due)) {
            earliest = { due: t.due, run: () => { t.due += t.ms; t.handler() } }
            void id
          }
        }
        for (const [id, t] of timeouts) {
          if (t.due <= target && (!earliest || t.due < earliest.due)) {
            earliest = { due: t.due, run: () => { timeouts.delete(id); t.handler() } }
            void id
          }
        }
        if (!earliest) break
        now = earliest.due
        earliest.run()
        await flush()
      }
      now = target
    },
  }
  return api
}

function createFakeConnection() {
  const handlers: Record<string, (...args: never[]) => void> = {}
  const connection = {
    fail: true,
    startCalls: 0,
    stopCalls: 0,
    handlers,
    on(event: string, handler: (...args: never[]) => void) {
      handlers[event] = handler
    },
    onreconnecting(handler: () => void) {
      handlers.reconnecting = handler
    },
    onreconnected(handler: () => void) {
      handlers.reconnected = handler
    },
    onclose(handler: () => void) {
      handlers.close = handler
    },
    async start() {
      connection.startCalls++
      if (connection.fail) throw new Error('sin conexión')
    },
    async stop() {
      connection.stopCalls++
    },
  }
  return connection as typeof connection & NotificationConnection
}

function setup(fail = true) {
  const timers = createFakeTimers()
  const connection = createFakeConnection()
  connection.fail = fail
  const counts: number[] = []
  let fetches = 0
  const realtime = new NotificationsRealtime((count) => counts.push(count), {
    buildConnection: () => connection,
    fetchUnread: async () => {
      fetches++
      return fetches
    },
    setIntervalImpl: timers.setIntervalImpl,
    clearIntervalImpl: timers.clearIntervalImpl,
    setTimeoutImpl: timers.setTimeoutImpl,
    clearTimeoutImpl: timers.clearTimeoutImpl,
  })
  return { realtime, connection, timers, counts, fetches: () => fetches }
}

describe('NotificationsRealtime', () => {
  test('consulta cada 30 s mientras no conecta', async () => {
    const { realtime, timers, fetches } = setup(true)
    await realtime.start()
    await flush()
    assert.equal(fetches(), 0)
    await timers.advance(29_000)
    assert.equal(fetches(), 0)
    await timers.advance(1_000)
    assert.equal(fetches(), 1)
    await timers.advance(30_000)
    assert.equal(fetches(), 2)
    await realtime.stop()
  })

  test('deja de consultar al conectar y pide el contador al conectar', async () => {
    const { realtime, connection, timers, counts, fetches } = setup(true)
    await realtime.start()
    await timers.advance(30_000)
    assert.equal(fetches(), 1)
    connection.fail = false
    await timers.advance(5_000)
    assert.equal(realtime.isConnected, true)
    assert.equal(fetches(), 2)
    assert.deepEqual(counts, [1, 2])
    await timers.advance(120_000)
    assert.equal(fetches(), 2, 'ya conectado: no debe consultar cada 30 s')
    await realtime.stop()
  })

  test('actualiza el contador al reconectar y consulta mientras reconecta', async () => {
    const { realtime, connection, timers, fetches } = setup(false)
    await realtime.start()
    await flush()
    assert.equal(fetches(), 1)
    connection.handlers.reconnecting()
    await timers.advance(30_000)
    assert.equal(fetches(), 2, 'mientras reconecta debe consultar')
    connection.handlers.reconnected()
    await flush()
    assert.equal(fetches(), 3, 'al reconectar pide unread-count')
    await timers.advance(120_000)
    assert.equal(fetches(), 3, 'conectado de nuevo: sin consulta periódica')
    await realtime.stop()
  })

  test('al cerrar sesión se detiene todo: sin conexión ni temporizadores', async () => {
    const { realtime, connection, timers, fetches } = setup(true)
    await realtime.start()
    await timers.advance(30_000)
    assert.equal(fetches(), 1)
    await realtime.stop()
    assert.equal(connection.stopCalls, 1)
    assert.equal(timers.activeTimers(), 0)
    const starts = connection.startCalls
    await timers.advance(120_000)
    assert.equal(fetches(), 1)
    assert.equal(connection.startCalls, starts)
    await flush()
  })
})
