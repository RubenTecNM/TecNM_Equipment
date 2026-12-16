import type { RouteRecordRaw } from 'vue-router'

const routes: RouteRecordRaw[] = [
  {
    path: '/notificaciones',
    name: 'notifications',
    component: () => import('./views/NotificationsPage.vue'),
    meta: { title: 'Notificaciones', permission: 'notifications.use' },
  },
]

export default routes
