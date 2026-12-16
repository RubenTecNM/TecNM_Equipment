// GET /api/dashboard/summary (dashboard.view). Cacheado 60 s en el servidor.

export interface CountItem {
  code: string
  name: string
  count: number
}

export interface DashboardSummary {
  // Activos en servicio (sin dados de baja).
  totalAssets: number
  // Todos los estados, incluido DADO_DE_BAJA.
  assetsByStatus: CountItem[]
  assetsByType: CountItem[]
  openIncidentsByPriority: CountItem[]
  preventiveOverdue: number
  preventiveDueSoon: number
  // Las 10 ubicaciones con más activos en servicio.
  assetsByLocation: CountItem[]
  licensesExpired: number
  licensesExpiringSoon: number
  // Vales de resguardo sin firmar.
  custodyVouchersPending: number
  windowDays: number
  generatedAt: string
}

// Serie mensual del panel (GET /api/dashboard/history); month = "YYYY-MM".
export interface DashboardMonth {
  month: string
  assetsCreated: number
  assetsDisposed: number
  incidentsReported: number
  ticketsCreated: number
}

export interface DashboardHistory {
  months: DashboardMonth[]
}

// GET /api/dashboard/operations (dashboard.view): foto operativa de tickets y mantenimiento.
export interface TicketCount {
  code: string
  name: string
  count: number
}

export interface DashboardOperations {
  openTickets: number
  unassignedTickets: number
  createdToday: number
  createdThisWeek: number
  avgResolutionHours: number | null
  ticketsByStatus: TicketCount[]
  openTicketsByPriority: TicketCount[]
  trend: { date: string; created: number; closed: number }[]
  oldestOpen: {
    ticketId: number
    title: string
    status: string
    priorityCode: string
    priorityName: string
    assignedTo: string | null
    createdAt: string
  }[]
  warrantiesExpiring: number
  upcomingMaintenance: { maintenanceRecordId: number; assetId: number; inventoryCode: string; typeName: string; scheduledAt: string }[]
  trendDays: number
  warrantyDays: number
  maintenanceDays: number
  generatedAt: string
}
