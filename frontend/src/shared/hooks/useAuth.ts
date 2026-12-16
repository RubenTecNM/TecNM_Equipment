import { readonly, ref } from 'vue'
import { authApi } from '../api/auth'
import { setSessionLostHandler, setSessionRefreshedHandler } from '../api/http'
import type { AuthSession } from '../api/http'
import { resetNotifications } from '../realtime/notificationsStore'

// Estado de sesión compartido por toda la app (un solo módulo = un solo
// estado; no hace falta Pinia). La sesión vive en cookies HttpOnly: aquí
// solo se guarda en memoria el perfil con permisos que devuelve /me.
const session = ref<AuthSession | null>(null)
// true mientras se consulta GET /api/auth/me al arrancar: la cookie
// HttpOnly no se puede leer desde JS, así que hasta entonces no se
// sabe si hay sesión.
const isLoading = ref(true)
let loadPromise: Promise<void> | null = null

setSessionLostHandler(() => {
  session.value = null
})

// El token renovado puede traer otro rol (la API lo revalida en cada petición):
// se recarga el perfil para que menú y permisos coincidan. Si falla, se queda el anterior.
setSessionRefreshedHandler(() => {
  if (!session.value) return
  authApi
    .me()
    .then((profile) => {
      session.value = profile
    })
    .catch(() => {})
})

/** Carga la sesión una sola vez (el guard del router la espera). */
export function loadSession(): Promise<void> {
  loadPromise ??= authApi
    .me()
    .then((profile) => {
      session.value = profile
    })
    .catch(() => {
      session.value = null
    })
    .finally(() => {
      isLoading.value = false
    })
  return loadPromise
}

async function logout(): Promise<void> {
  try {
    await authApi.logout()
  } finally {
    await resetNotifications().catch(() => {})
    session.value = null
  }
}

function hasPermission(permission: string): boolean {
  return session.value?.permissions.includes(permission) ?? false
}

export function useAuth() {
  return {
    session: readonly(session),
    isLoading: readonly(isLoading),
    logout,
    hasPermission,
  }
}
