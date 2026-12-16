export interface PagedResult<T> {
  items: T[]
  pageNumber: number
  pageSize: number
  totalCount: number
  totalPages: number
}

/** Rol que un ADMIN asigna desde la app. ADMIN nunca: sale de ADMIN_EMAILS en cada login. */
export type AssignableRole = 'TECNICO' | 'USUARIO_GENERAL'

/** GET /api/users/accounts (users.roles.assign). */
export interface UserAccount {
  userId: number
  username: string
  fullName: string
  email: string
  roleCode: string
  status: string
  version: number
  /** false en cuentas ADMIN (las gobierna ADMIN_EMAILS) y en la propia. */
  canAssignRole: boolean
}

// GET /api/users/{id}/custody (assets.view): equipos vigentes con sus vales y lo ya devuelto.
export interface UserCustodyVoucher {
  custodyVoucherId: number
  reason: 'ASIGNACION' | 'CAMBIO_COMPONENTES'
  status: 'PENDIENTE' | 'FIRMADO' | 'CERRADO' | 'CANCELADO'
  generatedAt: string
  signMethod: 'DIGITAL' | 'FISICO' | null
  signedAt: string | null
}

export interface UserCustodyAsset {
  assetId: number
  inventoryCode: string
  assetTypeName: string
  manufacturerName: string | null
  modelName: string
  serialNumber: string | null
  statusName: string
  locationName: string | null
  assetAssignmentId: number
  assignmentTypeName: string
  assignedAt: string
  vouchers: UserCustodyVoucher[]
}

export interface UserCustody {
  userId: number
  username: string
  fullName: string
  email: string
  roleName: string
  status: string
  assets: UserCustodyAsset[]
  returned: { assetId: number; inventoryCode: string; modelName: string; assignedAt: string; returnedAt: string }[]
}
