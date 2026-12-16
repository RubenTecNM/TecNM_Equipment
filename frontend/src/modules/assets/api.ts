import { http } from '../../shared/api/http'
import type {
  AssetOsItem,
  AssetAssignment,
  CustodyVoucher,
  AssetComponentItem,
  AssetSoftwareItem,
  SoftwareOption,
  AssetDisposalInfo,
  AuditLogItem,
  CreateWarrantyInput,
  SupplierOption,
  WarrantyItem,
  AssetFilters,
  CreateDisposalInput,
  AssetDetail,
  AssetMovement,
  AssetSummary,
  MyAsset,
  CatalogItem,
  CreateAssignmentInput,
  CreateMovementInput,
  GetCatalogsResponse,
  LocationItem,
  PagedResult,
  UserItem,
  DirectoryUser,
  DirectoryImportResult,
} from './types'

function buildQuery(params: Record<string, string | number | boolean | undefined>): string {
  const search = new URLSearchParams()
  for (const [key, value] of Object.entries(params)) {
    if (value !== undefined) search.set(key, String(value))
  }
  const query = search.toString()
  return query ? `?${query}` : ''
}

export const assetsApi = {
  // Equipos asignados al usuario actual (sin assets.view: cada quien ve solo lo suyo).
  mine() {
    return http.get<MyAsset[]>('/api/assets/mine')
  },
  list(pageNumber = 1, pageSize = 20, filters: AssetFilters = {}) {
    return http.get<PagedResult<AssetSummary>>(
      `/api/assets${buildQuery({ pageNumber, pageSize, ...filters })}`,
    )
  },
  getById(assetId: number) {
    return http.get<AssetDetail>(`/api/assets/${assetId}`)
  },
  createMovement(assetId: number, expectedVersion: number, input: CreateMovementInput) {
    return http.post<{ assetMovementId: number; assetVersion: number }>(
      `/api/assets/${assetId}/movements?expectedVersion=${expectedVersion}`,
      input,
    )
  },
  getMovements(assetId: number, pageNumber = 1, pageSize = 10) {
    return http.get<PagedResult<AssetMovement>>(
      `/api/assets/${assetId}/movements${buildQuery({ pageNumber, pageSize })}`,
    )
  },
  createAssignment(assetId: number, expectedVersion: number, input: CreateAssignmentInput) {
    return http.post<{ assetAssignmentId: number; assetVersion: number }>(
      `/api/assets/${assetId}/assignments?expectedVersion=${expectedVersion}`,
      input,
    )
  },
  getAssignments(assetId: number) {
    return http.get<AssetAssignment[]>(`/api/assets/${assetId}/assignments`)
  },
  returnAssignment(assetId: number, assignmentId: number, expectedVersion: number) {
    return http.post<{ assetAssignmentId: number; assetVersion: number }>(
      `/api/assets/${assetId}/assignments/${assignmentId}/return?expectedVersion=${expectedVersion}`,
      {},
    )
  },
  vouchers(assetId: number, assignmentId: number) {
    return http.get<CustodyVoucher[]>(`/api/assets/${assetId}/assignments/${assignmentId}/vouchers`)
  },
  issueVoucher(assetId: number, assignmentId: number) {
    return http.post<CustodyVoucher>(`/api/assets/${assetId}/assignments/${assignmentId}/vouchers`, {})
  },
  myVouchers() {
    return http.get<CustodyVoucher[]>('/api/custody-vouchers/mine')
  },
  voucherPdfPath(voucherId: number) {
    return `/api/custody-vouchers/${voucherId}/pdf`
  },
  signVoucher(v: CustodyVoucher, signaturePngBase64: string) {
    return http.post<CustodyVoucher>(`/api/custody-vouchers/${v.custodyVoucherId}/sign`, {
      expectedVersion: v.version,
      signaturePngBase64,
    })
  },
  uploadVoucherScan(v: CustodyVoucher, file: File) {
    const form = new FormData()
    form.append('expectedVersion', String(v.version))
    form.append('file', file)
    return http.postForm<CustodyVoucher>(`/api/custody-vouchers/${v.custodyVoucherId}/scan`, form)
  },
  users(search?: string) {
    return http.get<UserItem[]>(`/api/users${buildQuery({ search })}`)
  },
  searchDirectory(q: string) {
    return http.get<DirectoryUser[]>(`/api/users/directory${buildQuery({ q })}`)
  },
  importDirectoryUser(centralUserId: string) {
    return http.post<DirectoryImportResult>(`/api/users/directory/${encodeURIComponent(centralUserId)}/import`, {})
  },
  locations() {
    return http.get<LocationItem[]>('/api/locations')
  },
  catalogs() {
    return http.get<GetCatalogsResponse>('/api/catalogs')
  },
  // Baja formal: única vía a DADO_DE_BAJA (el cambio manual de estado no la acepta).
  disposal(assetId: number) {
    return http
      .get<PagedResult<AssetDisposalInfo>>(`/api/disposals${buildQuery({ assetId, pageSize: 1 })}`)
      .then((page) => page.items[0] ?? null)
  },
  dispose(expectedVersion: number, input: CreateDisposalInput) {
    return http.post<{ assetDisposalId: number }>(`/api/disposals?expectedVersion=${expectedVersion}`, input)
  },
  // Línea de tiempo (history.view, solo ADMIN).
  timeline(assetId: number) {
    return http.get<AuditLogItem[]>(`/api/history/assets/${assetId}`)
  },
  // Garantías (procurement.manage, solo ADMIN).
  warranties(assetId: number) {
    return http.get<WarrantyItem[]>(`/api/assets/${assetId}/warranties`)
  },
  addWarranty(input: CreateWarrantyInput) {
    return http.post<{ warrantyId: number }>('/api/warranties', input)
  },
  removeWarranty(warrantyId: number, expectedVersion: number) {
    return http.delete(`/api/warranties/${warrantyId}?expectedVersion=${expectedVersion}`)
  },
  suppliers() {
    return http.get<PagedResult<SupplierOption>>('/api/suppliers?pageSize=100').then((page) => page.items)
  },
  // Componentes internos (components.manage: solo ADMIN).
  components(assetId: number, includeRemoved: boolean) {
    return http.get<AssetComponentItem[]>(`/api/assets/${assetId}/components${buildQuery({ includeRemoved })}`)
  },
  addComponent(assetId: number, input: { componentTypeId: number; description: string | null; serialNumber: string | null; installedAt: string | null }) {
    return http.post<{ assetComponentId: number }>(`/api/assets/${assetId}/components`, input)
  },
  replaceComponent(assetId: number, c: AssetComponentItem, input: { description: string | null; serialNumber: string | null; replacedAt: string | null }) {
    return http.post(`/api/assets/${assetId}/components/${c.assetComponentId}/replace?expectedVersion=${c.version}`, input)
  },
  // Corrige datos capturados; cambiar la pieza física es replaceComponent.
  updateComponent(assetId: number, c: AssetComponentItem, input: { description: string | null; serialNumber: string | null; installedAt: string }) {
    return http.put(`/api/assets/${assetId}/components/${c.assetComponentId}?expectedVersion=${c.version}`, input)
  },
  removeComponent(assetId: number, c: AssetComponentItem) {
    return http.post(`/api/assets/${assetId}/components/${c.assetComponentId}/remove?expectedVersion=${c.version}`, {})
  },
  deleteComponent(assetId: number, c: AssetComponentItem) {
    return http.delete(`/api/assets/${assetId}/components/${c.assetComponentId}?expectedVersion=${c.version}`)
  },
  // Sistema operativo e historial (software.manage).
  operatingSystems(assetId: number, includeHistory: boolean) {
    return http.get<AssetOsItem[]>(`/api/assets/${assetId}/os${buildQuery({ includeHistory })}`)
  },
  registerOperatingSystem(assetId: number, input: { osName: string; osVersion: string | null; installedAt: string | null }) {
    return http.post<{ assetOsHistoryId: number }>(`/api/assets/${assetId}/os`, input)
  },
  // Software instalado (software.manage: solo ADMIN).
  software(assetId: number, includeHistory: boolean) {
    return http.get<AssetSoftwareItem[]>(`/api/assets/${assetId}/software${buildQuery({ includeHistory })}`)
  },
  // shortcut: trae hasta 100 programas (tope de PagedRequest); con más, cambiar a buscador.
  softwareCatalog() {
    return http.get<PagedResult<SoftwareOption>>('/api/software?pageSize=100').then((page) => page.items)
  },
  installSoftware(assetId: number, input: { softwareId: number; versionInstalled: string | null; installedAt: string | null }) {
    return http.post<{ assetSoftwareId: number }>(`/api/assets/${assetId}/software`, input)
  },
  uninstallSoftware(assetId: number, item: AssetSoftwareItem) {
    return http.post<{ hasActiveLicense: boolean }>(
      `/api/assets/${assetId}/software/${item.assetSoftwareId}/uninstall?expectedVersion=${item.version}`,
      {},
    )
  },
}

export function catalogName(
  items: CatalogItem[] | undefined,
  code: string,
): string {
  return items?.find((item) => item.code === code)?.name ?? code
}
