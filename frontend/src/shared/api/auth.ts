import { http } from './http'
import type { AuthSession } from './http'

// Endpoints de sesión (backend/Features/Auth). Las cookies las pone y
// borra el servidor; aquí solo se lee el perfil que devuelven. La entrada es por LoginControl; si falta o no responde, por el administrador local.

export const authApi = {
  me(): Promise<AuthSession> {
    return http.get<AuthSession>('/api/auth/me')
  },
  logout(): Promise<void> {
    return http.post<void>('/api/auth/logout')
  },
  // centralLoginUrl: portal de LoginControl (login central TecNM); null si no está configurado.
  // devLogins: entradas de prueba del simulador de LoginControl (solo Development con DevStub); null en cualquier otro caso.
  // localAdmin: ahora mismo se puede entrar con la contraseña del administrador local.
  providers(): Promise<{ centralLoginUrl: string | null; devLogins: { label: string; email: string }[] | null; localAdmin: boolean }> {
    return http.get('/api/auth/providers')
  },
  localLogin(password: string): Promise<AuthSession> {
    return http.post<AuthSession>('/api/auth/local-login', { password })
  },
}
