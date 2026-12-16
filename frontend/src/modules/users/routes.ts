import type { RouteRecordRaw } from 'vue-router'

const routes: RouteRecordRaw[] = [
  {
    path: '/users',
    name: 'users',
    component: () => import('./views/UsersPage.vue'),
    meta: {
      permission: 'users.roles.assign',
      nav: {
        label: 'Usuarios',
        group: 'Sistema',
        order: 80,
        permission: 'users.roles.assign',
        icon: ['M9 11a3 3 0 100-6 3 3 0 000 6z', 'M3 20c0-3.3 2.7-6 6-6s6 2.7 6 6', 'M16 11h5M18.5 8.5v5'],
      },
    },
  },
  {
    path: '/users/:userId',
    name: 'user-custody',
    component: () => import('./views/UserCustodyPage.vue'),
    meta: { title: 'Usuario', permission: 'assets.view' },
  },
]

export default routes
