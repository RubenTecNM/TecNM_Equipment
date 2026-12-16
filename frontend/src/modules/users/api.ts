import { http } from '../../shared/api/http'
import type { AssignableRole, PagedResult, UserAccount, UserCustody } from './types'

function query(params: Record<string, string | number | undefined>): string {
  const q = new URLSearchParams()
  for (const [key, value] of Object.entries(params)) if (value !== undefined && value !== '') q.set(key, String(value))
  const s = q.toString()
  return s ? `?${s}` : ''
}

// Solo ADMIN (users.roles.assign).
export const usersApi = {
  accounts: (pageNumber = 1, search = '') =>
    http.get<PagedResult<UserAccount>>(`/api/users/accounts${query({ pageNumber, pageSize: 20, search })}`),
  assignRole: (account: UserAccount, role: AssignableRole) =>
    http.put<{ userId: number; roleCode: string; version: number }>(`/api/users/${account.userId}/role`, {
      role,
      expectedVersion: account.version,
    }),
  // Equipos y vales de un usuario (assets.view).
  custody: (userId: number) => http.get<UserCustody>(`/api/users/${userId}/custody`),
  voucherPdfPath: (voucherId: number) => `/api/custody-vouchers/${voucherId}/pdf`,
}
