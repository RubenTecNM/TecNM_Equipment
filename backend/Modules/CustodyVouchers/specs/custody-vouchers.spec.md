# Spec — Vales de resguardo (CustodyVouchers)

Diseño: `specs/vale-resguardo.design.md`. Tabla: `scripts/add-custody-vouchers.sql`.

## Reglas
- Asignar (`POST /api/assets/{id}/assignments`) crea en la misma transacción un vale `PENDIENTE` (`ASIGNACION`).
- Devolver cierra el vale vigente: `FIRMADO` → `CERRADO`, `PENDIENTE` → `CANCELADO` (`closed_at`).
- Completar un mantenimiento con el activo de vuelta en `ASIGNADO` y componentes cambiados desde el vale vigente
  cierra/cancela ese vale y crea uno `PENDIENTE` (`CAMBIO_COMPONENTES`) en la misma asignación.
- Un solo vale vigente (`PENDIENTE`/`FIRMADO`) por asignación (índice único parcial).
- El vale guarda su contenido congelado (`content_snapshot`): equipo, resguardante, ubicación y "Cambios desde el
  último vale" (componentes instalados/retirados después del `generated_at` del vale anterior del mismo activo).
- Un vale firmado es inmutable: PDF (o escaneo) guardado como documento `CUSTODY_VOUCHER` + SHA-256 en `file_sha256`.

## Endpoints
| Método y ruta | Quién | Respuesta |
|---|---|---|
| `GET /api/assets/{assetId}/assignments/{assignmentId}/vouchers` | `assets.view` | `CustodyVoucherResponse[]` |
| `POST /api/assets/{assetId}/assignments/{assignmentId}/vouchers` | `assignments.manage`; 400 si ya hay vigente o está devuelta | `CustodyVoucherResponse` |
| `GET /api/users/{userId}/custody` | `assets.view` | Vista del admin (`/users/:id`): datos del usuario, equipos asignados vigentes con sus vales y equipos ya devueltos. Usuario borrado también; inexistente → 404 |
| `GET /api/custody-vouchers/mine` | autenticado; solo los suyos, pendientes primero | `CustodyVoucherResponse[]` |
| `GET /api/custody-vouchers/{id}/pdf` | resguardante o `assets.view` (403 si no) | PDF |
| `POST /api/custody-vouchers/{id}/sign` `{expectedVersion, signaturePngBase64}` | resguardante → `CUENTA_PROPIA`; con `assignments.manage` → `PRESENCIAL` + testigo; si no 403 | `CustodyVoucherResponse` |
| `POST /api/custody-vouchers/{id}/scan` (multipart `file`, `expectedVersion`) | `assignments.manage` → `FISICO` + testigo | `CustodyVoucherResponse` |

Orden de errores al firmar/subir: validación (400) → permiso (403) → versión (409) → estado no `PENDIENTE` (400).
Firma: PNG real, ≤ 1 MB, con al menos un píxel con datos (lienzo transparente vacío = 400).
Escaneo: PDF/JPEG/PNG por contenido, ≤ 5 MB.

## Criterios de aceptación
- [x] Asignar crea vale pendiente; devolver cancela/cierra; reasignar deja un solo vigente (`CustodyVoucherIssueTests`).
- [x] Firma cuenta propia / en persona, firma vacía 400, doble firma 409, ajeno 403, firmado inmutable, escaneo físico,
      PDF firmado idéntico al guardado, generar vale para asignación vieja (`CustodyVoucherSignTests`).
- [x] Esquema: índice único y CHECKs (`CustodyVoucherSchemaTests`).
