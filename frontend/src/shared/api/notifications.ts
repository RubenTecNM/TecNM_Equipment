import { http } from './http'

// Avisos propios del usuario (backend/Modules/Notifications/specs/notifications.spec.md).
// El servidor decide qué ve cada quien; aquí solo se consumen sus endpoints.

export interface NotificationItem {
  id: number
  type: string
  title: string
  body: string | null
  link: string | null
  createdAt: string
  readAt: string | null
}

export interface NotificationGroup {
  type: string
  unread: number
}

export interface NotificationsPage {
  items: NotificationItem[]
  pageNumber: number
  pageSize: number
  totalCount: number
  groups: NotificationGroup[]
}

export interface NotificationFilters {
  type?: string
  unread?: boolean
  pageNumber?: number
  pageSize?: number
}

export const notificationsApi = {
  list(filters: NotificationFilters = {}): Promise<NotificationsPage> {
    const params = new URLSearchParams()
    if (filters.type) params.set('type', filters.type)
    if (filters.unread !== undefined) params.set('unread', String(filters.unread))
    params.set('pageNumber', String(filters.pageNumber ?? 1))
    params.set('pageSize', String(filters.pageSize ?? 20))
    return http.get<NotificationsPage>(`/api/notifications?${params.toString()}`)
  },
  unreadCount(): Promise<{ unread: number }> {
    return http.get<{ unread: number }>('/api/notifications/unread-count')
  },
  markRead(id: number): Promise<void> {
    return http.post<void>(`/api/notifications/${id}/read`)
  },
  readAll(type?: string): Promise<{ marked: number }> {
    const query = type ? `?type=${encodeURIComponent(type)}` : ''
    return http.post<{ marked: number }>(`/api/notifications/read-all${query}`)
  },
}
