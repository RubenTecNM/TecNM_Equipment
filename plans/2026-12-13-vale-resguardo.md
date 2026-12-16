# Vale de resguardo — Plan de implementación

> **Para agentes:** SUB-SKILL REQUERIDA: superpowers:subagent-driven-development (recomendada) o
> superpowers:executing-plans, tarea por tarea. Pasos con casillas (`- [ ]`).

**Meta:** cada asignación genera un vale de resguardo en PDF que se firma dibujando (en persona o desde la cuenta
propia) o se sube escaneado; los componentes solo cambian en mantenimiento y, si cambian, el resguardante firma un
vale nuevo.

**Arquitectura:** módulo nuevo `backend/Modules/CustodyVouchers` (Controller → Service, DTOs, Validators, specs).
Un helper estático `CustodyVoucherIssuer` crea y cierra vales **dentro de la transacción de quien lo llama**
(asignar, devolver, completar mantenimiento), igual que `ComponentRules`/`MaintenanceAssetRelease`. El PDF se genera
con QuestPDF; el firmado se guarda con `IFileStorageService` como documento `CUSTODY_VOUCHER`.

**Stack:** .NET 10, EF Core Database-First (mapeo manual en `TecnmInventarioDbContext.Custom.cs`), PostgreSQL 18,
QuestPDF, xUnit; Vue 3 + TS + Tailwind v4.

**Spec:** `specs/vale-resguardo.design.md` (léela completa antes de empezar).

## Restricciones globales

- `AGENTS.md` del repo manda: leerlo, más `backend/AGENTS.md` y `frontend/AGENTS.md`.
- **Sin `git commit` ni `git push` sin autorización explícita del usuario** (regla 2). Los pasos "Commit" de este
  plan significan: dejar el cambio listo y pedir permiso. Commits sin `Co-Authored-By` (CONTRIBUTING).
- Sin librerías nuevas (regla 10): firma con `<canvas>` nativo, PDF con QuestPDF.
- Escrituras: lock del activo primero (regla 19) y `IAuditLogService.LogAsync` con snapshot sin secretos ni la
  imagen de la firma (regla 16): solo folio, estado, método, canal, hash.
- Estados de vale exactos: `PENDIENTE`, `FIRMADO`, `CERRADO`, `CANCELADO`. Motivos: `ASIGNACION`,
  `CAMBIO_COMPONENTES`. Método: `DIGITAL`, `FISICO`. Canal: `PRESENCIAL`, `CUENTA_PROPIA`.
- Permiso nuevo exacto: `assignments.manage`. Owner type de documento exacto: `CUSTODY_VOUCHER`.
- Archivos subidos: mismos tipos y límite que `documents` (`application/pdf`, `image/jpeg`, `image/png`; ≤ 5 MiB).
- Pruebas backend: `dotnet test backend/TecnmInventario.slnx --filter "Category!=Integration&Category!=Eval&Category!=EvalEngine"`.
  Frontend: `npm run build` y `npm run lint` en `frontend/`.

## Foco de revisión

1. **Firma vacía o imagen basura** (base64 inválido, PNG de 0×0, > 1 MiB): debe dar 400, nunca un PDF firmado
   en blanco. → prueba en Tarea 5.
2. **Doble firma concurrente** (técnico y resguardante firman el mismo vale a la vez): uno gana, el otro 409 por
   `ExpectedVersion`. → prueba en Tarea 5.
3. **Devolver con vale pendiente y luego reasignar a la misma persona**: el viejo queda `CANCELADO` y el nuevo
   `PENDIENTE`; nunca dos vigentes. → prueba en Tarea 4.
4. **Mantenimiento de un equipo `DISPONIBLE` (sin asignación) con cambios**: no crea vale. → prueba en Tarea 6.
5. **Usuario sin `assignments.manage` que no es el resguardante intenta firmar o descargar**: 403. → prueba en Tarea 5.

---

### Tarea 1: Componentes solo con el equipo EN_MANTENIMIENTO

**Archivos:**
- Modificar: `backend/Modules/Components/ComponentRules.cs` (`EnsureAssetInServiceAsync`)
- Modificar: `backend/tests/TecnmInventario.Api.Tests/ComponentsTests.cs` (los activos de prueba pasan a `EnMantenimiento`)
- Modificar: `frontend/src/modules/assets/components/AssetComponentsSection.vue`
- Modificar: `backend/Modules/Components/specs/*.spec.md` y `frontend/src/modules/components/README.md` si describe la regla

**Interfaces:** Produce la regla; nada nuevo que consuman otras tareas.

- [ ] **Paso 1: Prueba que falla** en `ComponentsTests`:
  ```csharp
  [Theory]
  [InlineData(AssetStatusCodes.Disponible)]
  [InlineData(AssetStatusCodes.Asignado)]
  [InlineData(AssetStatusCodes.ConFalla)]
  public async Task Fuera_de_mantenimiento_no_se_cambian_componentes(string status)
  {
      var asset = _h.AddAsset(status);
      var ex = await Assert.ThrowsAsync<BusinessRuleViolationException>(() => Add(asset.AssetId, "8 GB DDR4"));
      Assert.Contains("mantenimiento", ex.Message, StringComparison.OrdinalIgnoreCase);
  }
  ```
- [ ] **Paso 2:** correr; falla (hoy `Disponible`/`Asignado` sí dejan).
- [ ] **Paso 3:** `EnsureAssetInServiceAsync` exige `AssetStatusCodes.EnMantenimiento`; mensaje:
  `"Solo se pueden cambiar componentes con el equipo en mantenimiento. Abre un mantenimiento primero."`
  Conserva el lock (regla 19). Renombrar a `EnsureAssetInMaintenanceAsync` y actualizar los 5 llamadores.
- [ ] **Paso 4:** las pruebas existentes de `ComponentsTests` que usan `Asignado` pasan a `EnMantenimiento`;
  la de "dado de baja" sigue dando 400. Toda la suite en verde.
- [ ] **Paso 5:** UI: en `AssetComponentsSection.vue` los botones de agregar/reemplazar/retirar/borrar solo
  aparecen con estado `EN_MANTENIMIENTO`; fuera, texto: "Para cambiar componentes, abre un mantenimiento."
  `npm run build` y `npm run lint` limpios.
- [ ] **Paso 6:** pedir autorización y commit `feat(components): cambios solo con el equipo en mantenimiento`.

### Tarea 2: Permiso `assignments.manage` para ADMIN y TECNICO

**Archivos:**
- Crear: `scripts/add-assignments-permission.sql` (idempotente, `ON CONFLICT DO NOTHING`, da el permiso a ADMIN y TECNICO)
- Modificar: `scripts/README.md` (orden de producción **antes** de `solo-logincontrol.sql`, y la matriz de TECNICO)
- Modificar: `scripts/solo-logincontrol.sql` (matriz fija de TECNICO incluye `assignments.manage`)
- Modificar: `AGENTS.md` regla 20 si enumera la matriz; `backend/Modules/Users/specs/users.spec.md` (matriz)
- Modificar: `backend/Modules/Assets/AssetsController.cs` (crear y devolver asignación: `[Authorize(Policy = "assignments.manage")]`)

**Interfaces:** Produce la política `"assignments.manage"`, que usan las Tareas 5 y 7.

- [ ] **Paso 1:** `CliDeployLogicTests.Orden_de_scripts_sale_del_README_sin_los_de_desarrollo` debe seguir en
  verde con el script nuevo en el orden; agregar aserción de que `add-assignments-permission.sql` va antes de
  `solo-logincontrol.sql`. Correr: falla.
- [ ] **Paso 2:** escribir el script y el README; correr: pasa.
- [ ] **Paso 3:** cambiar las políticas del controller. Verificar contra la BD de desarrollo (sandbox):
  `psql` muestra `assignments.manage` en `role_permissions` de TECNICO tras correr el script y luego
  `solo-logincontrol.sql` dos veces (la segunda no cambia ni audita nada).
- [ ] **Paso 4:** pedir autorización y commit `feat(roles): permiso assignments.manage para ADMIN y TECNICO`.

### Tarea 3: Tabla `custody_vouchers`, entidad y mapeo

**Archivos:**
- Crear: `scripts/add-custody-vouchers.sql` (idempotente; también amplía el CHECK de `documents.owner_type` con `CUSTODY_VOUCHER`); registrarlo en `scripts/README.md` antes de `solo-logincontrol.sql`
- Modificar: `database.sql` (misma tabla, comentada como en las demás)
- Crear: `backend/Core/Entities/CustodyVoucher.cs`
- Modificar: `backend/Data/TecnmInventarioDbContext.Custom.cs` (DbSet `CustodyVouchers` + mapeo manual, como `MailOutbox`)
- Modificar: `backend/Modules/Documents/DocumentOwnerTypes.cs` (`CustodyVoucher = "CUSTODY_VOUCHER"`, en `All`)
- Crear: `backend/Common/Domain/CustodyVoucherCodes.cs`

**Interfaces — Produce:**
```csharp
public static class CustodyVoucherStatusCodes { Pendiente="PENDIENTE", Firmado="FIRMADO", Cerrado="CERRADO", Cancelado="CANCELADO" }
public static class CustodyVoucherReasonCodes { Asignacion="ASIGNACION", CambioComponentes="CAMBIO_COMPONENTES" }
public static class CustodyVoucherSignMethods { Digital="DIGITAL", Fisico="FISICO" }
public static class CustodyVoucherSignChannels { Presencial="PRESENCIAL", CuentaPropia="CUENTA_PROPIA" }
public partial class CustodyVoucher {
  long CustodyVoucherId; long AssetAssignmentId; AssetAssignment AssetAssignment; string Reason; string Status;
  string ContentSnapshot /* jsonb */; long? PreviousVoucherId; DateTime GeneratedAt; string? SignMethod;
  string? SignChannel; long? WitnessedBy; DateTime? SignedAt; long? DocumentId; string? FileSha256;
  DateTime? ClosedAt; DateTime CreatedAt; long? CreatedBy; DateTime UpdatedAt; long? UpdatedBy; int Version (concurrency token) }
```
Columnas, CHECKs e índice único parcial exactamente como la sección "Modelo de datos" de la spec.

- [ ] **Paso 1:** prueba en memoria `CustodyVoucherMappingTests.Se_guarda_y_lee_un_vale` (crea asignación con
  `AssetFlowsHarness.AddAssignment`, agrega vale `PENDIENTE`, lo relee con su `AssetAssignment`). Falla por compilar.
- [ ] **Paso 2:** entidad, códigos y mapeo; pasa.
- [ ] **Paso 3:** aplicar el script en la BD de desarrollo dos veces (idempotente) y comprobar con `psql`:
  el índice único rechaza un segundo vale `PENDIENTE` en la misma asignación; el CHECK rechaza `FIRMADO` sin hash.
  Si hay pruebas de integración Postgres (`Integration/`), agregar ahí esas dos.
- [ ] **Paso 4:** pedir autorización y commit `feat(db): tabla custody_vouchers`.

### Tarea 4: Emitir y cerrar vales al asignar y devolver

**Archivos:**
- Crear: `backend/Modules/CustodyVouchers/CustodyVoucherIssuer.cs`
- Crear: `backend/Modules/CustodyVouchers/CustodyVoucherContent.cs`
- Modificar: `backend/Modules/Assets/AssetsService.cs` (`CreateAssetAssignmentAsync`, `EndAssetAssignmentAsync`)
- Test: `backend/tests/TecnmInventario.Api.Tests/CustodyVoucherIssueTests.cs`

**Interfaces — Consume:** Tarea 3. **Produce:**
```csharp
public sealed record CustodyVoucherChange(string ComponentTypeName, string? Description, string? SerialNumber, string Kind /* "AGREGADO" | "RETIRADO" */, DateTime At);
public sealed record CustodyVoucherContent(string InventoryCode, string TypeName, string? ManufacturerName, string? ModelName,
    string? SerialNumber, string StatusName, string? LocationName, string AssigneeName, string AssignmentTypeName,
    DateTime AssignedAt, IReadOnlyList<CustodyVoucherChange> Changes);
public static class CustodyVoucherIssuer {
  // Crea PENDIENTE con content_snapshot congelado; previous = último vale de cualquier asignación del mismo activo;
  // Changes = componentes con installed_at/removed_at > previous.GeneratedAt (vacío si no hay previous). Audita INSERT.
  Task<CustodyVoucher> IssueAsync(TecnmInventarioDbContext ctx, IAuditLogService audit, long assetAssignmentId, string reason, CancellationToken ct);
  // Vigente FIRMADO→CERRADO, PENDIENTE→CANCELADO, con closed_at; null si no hay. Audita UPDATE.
  Task<CustodyVoucher?> CloseCurrentAsync(TecnmInventarioDbContext ctx, IAuditLogService audit, long assetAssignmentId, CancellationToken ct);
  // ¿Hay componentes instalados/retirados del activo después del GeneratedAt del vale vigente de esa asignación?
  Task<bool> HasComponentChangesSinceCurrentAsync(TecnmInventarioDbContext ctx, long assetAssignmentId, CancellationToken ct);
  CustodyVoucherContent ReadContent(CustodyVoucher voucher);
}
```

- [ ] **Paso 1: pruebas que fallan** (`CustodyVoucherIssueTests`, con `AssetFlowsHarness`):
  - `Asignar_crea_un_vale_pendiente_sin_cambios`: tras `h.Assign.CreateAssetAssignmentAsync(...)`, un vale
    `PENDIENTE`, `ASIGNACION`, `Changes` vacío, `InventoryCode` del activo; activo `ASIGNADO`.
  - `Devolver_cancela_el_pendiente_y_cierra_el_firmado`: pendiente → `CANCELADO`; marcado `FIRMADO` a mano → `CERRADO`; `ClosedAt` no nulo.
  - `Reasignar_tras_devolver_deja_un_solo_vale_vigente` (Foco 3): asignar, devolver, asignar a la misma persona →
    exactamente un vale no cerrado/cancelado y el viejo `CANCELADO`.
  - `El_vale_lista_solo_los_cambios_desde_el_anterior`: vale 1; componente instalado después; vale 2 tiene un
    `Change` `AGREGADO`; un componente instalado **antes** del vale 1 no aparece.
- [ ] **Paso 2:** correr; fallan.
- [ ] **Paso 3:** implementar el helper y llamarlo dentro de la transacción existente de asignar (después del
  cambio a `ASIGNADO`) y de devolver (antes de liberar el activo).
- [ ] **Paso 4:** correr; pasan, y `AssetMovementsAssignmentsTests` sigue verde.
- [ ] **Paso 5:** pedir autorización y commit `feat(assets): vale de resguardo al asignar y devolver`.

### Tarea 5: Firmar, subir escaneo, PDF y endpoints

**Archivos:**
- Crear: `backend/Modules/CustodyVouchers/CustodyVouchersController.cs`, `CustodyVouchersService.cs`,
  `CustodyVouchersDTOs.cs`, `CustodyVouchersValidators.cs`, `CustodyVoucherPdf.cs`, `specs/custody-vouchers.spec.md`
- Modificar: registro DI donde se registran los services de módulo (mismo archivo que `DocumentsService`)
- Modificar: `backend/Modules/Documents/DocumentAuthorizationMap.cs` (descarga de `CUSTODY_VOUCHER`: `assets.view` o resguardante)
- Test: `backend/tests/TecnmInventario.Api.Tests/CustodyVoucherSignTests.cs`

**Interfaces — Consume:** Tareas 2–4, `IFileStorageService.SaveAsync`, `IRolePermissionService.UserHasPermissionAsync`,
`GeneratedFile`. **Produce (rutas que usa la Tarea 7):**

| Método y ruta | Política / regla | Respuesta |
|---|---|---|
| `GET /api/assets/{assetId}/assignments/{assignmentId}/vouchers` | `assets.view` | `CustodyVoucherResponse[]` |
| `POST /api/assets/{assetId}/assignments/{assignmentId}/vouchers` | `assignments.manage`; 400 si ya hay vigente | `CustodyVoucherResponse` (para asignaciones viejas sin vale) |
| `GET /api/custody-vouchers/mine` | autenticado; solo los del usuario | `CustodyVoucherResponse[]` (pendientes primero) |
| `GET /api/custody-vouchers/{id}/pdf` | `assets.view` o resguardante | PDF (pendiente: generado con espacio de firma; firmado: el guardado) |
| `POST /api/custody-vouchers/{id}/sign` | resguardante → `CUENTA_PROPIA`; si no, `assignments.manage` → `PRESENCIAL` + `witnessed_by`; si no, 403 | `CustodyVoucherResponse` |
| `POST /api/custody-vouchers/{id}/scan` (multipart) | `assignments.manage` | `CustodyVoucherResponse` |

```csharp
public sealed record CustodyVoucherResponse(long CustodyVoucherId, long AssetAssignmentId, string Reason, string Status,
    DateTime GeneratedAt, string? SignMethod, string? SignChannel, string? WitnessedByName, DateTime? SignedAt,
    string? FileSha256, DateTime? ClosedAt, int ChangesCount, int Version);
public sealed record SignCustodyVoucherCommand(long CustodyVoucherId, int ExpectedVersion, string SignaturePngBase64);
public sealed record UploadCustodyVoucherScanCommand(long CustodyVoucherId, int ExpectedVersion, IFormFile File);
public static class CustodyVoucherPdf { byte[] Render(CustodyVoucherContent c, long folio, byte[]? signaturePng, string? signChannel, string? witnessName, DateTime? signedAt); }
```
Firmar y subir solo sobre `PENDIENTE` (otro estado → 400). Tras guardar: `Document` `CUSTODY_VOUCHER` con
`owner_id = custody_voucher_id`, `file_sha256` = SHA-256 hex en minúsculas del archivo guardado.
Validador de firma: base64 válido, PNG real (firma de bytes), ≤ 1 MiB, al menos 1 píxel no transparente.

- [ ] **Paso 1: pruebas que fallan** (`CustodyVoucherSignTests`, storage en carpeta temporal como `Fase55StorageTests`):
  - `El_resguardante_firma_desde_su_cuenta`: canal `CUENTA_PROPIA`, `WitnessedBy` nulo, `FIRMADO`, hash de 64 hex
    igual al SHA-256 del archivo guardado.
  - `El_tecnico_firma_en_persona_como_testigo`: canal `PRESENCIAL`, `WitnessedBy` = técnico.
  - `Firma_vacia_o_invalida_da_400` (Foco 1): base64 inválido, PNG transparente, > 1 MiB.
  - `Doble_firma_da_409` (Foco 2): dos firmas con la misma `ExpectedVersion` → la segunda 409.
  - `Ajeno_sin_permiso_no_firma_ni_descarga` (Foco 5): 403 en `sign` y en `pdf`.
  - `Firmado_no_se_vuelve_a_firmar_ni_subir`: 400.
  - `Escaneo_fisico_marca_FISICO`: PDF válido → `FISICO`, `WitnessedBy` = quien sube; tipo no permitido → 400.
  - `PDF_firmado_es_el_guardado`: dos descargas devuelven bytes idénticos con el mismo hash.
  - En `PdfDocumentsTests`: `Vale_pdf_incluye_cambios_solo_si_hay` (texto "Cambios desde el último vale" presente/ausente).
- [ ] **Paso 2:** correr; fallan.
- [ ] **Paso 3:** implementar service, validadores, PDF y controller (controller delgado, regla 3).
- [ ] **Paso 4:** correr suite completa; verde. Build limpio tras borrar `bin/obj`.
- [ ] **Paso 5:** evidencia (regla 12) en sandbox con `curl`: asignar, firmar, descargar; `psql` muestra el vale
  `FIRMADO`, su `documents` y filas de `audit_log` sin la imagen de la firma.
- [ ] **Paso 6:** pedir autorización y commit `feat(custody-vouchers): firma digital, escaneo y PDF del vale`.

### Tarea 6: Vale nuevo al salir de mantenimiento con cambios

**Archivos:**
- Modificar: `backend/Modules/Maintenance/MaintenanceService.cs` (`CompleteMaintenanceAsync`, después de `MaintenanceAssetRelease.ReleaseAsync`)
- Modificar: `backend/Modules/Maintenance/specs/maintenance.spec.md`
- Test: `backend/tests/TecnmInventario.Api.Tests/CustodyVoucherMaintenanceTests.cs`

**Interfaces — Consume:** `CustodyVoucherIssuer.HasComponentChangesSinceCurrentAsync`, `CloseCurrentAsync`, `IssueAsync` (Tarea 4).

Regla: si el resultado de la liberación es `ASIGNADO`, hay asignación activa y hubo cambios → `CloseCurrentAsync`
y `IssueAsync(..., CustodyVoucherReasonCodes.CambioComponentes)` en la misma transacción. Cancelar un mantenimiento
no emite vale (los cambios esperan al siguiente mantenimiento completado o a la siguiente reasignación).

- [ ] **Paso 1: pruebas que fallan:**
  - `Completar_con_cambios_y_asignado_emite_vale_nuevo`: vale firmado → `CERRADO`; nuevo `PENDIENTE`,
    `CAMBIO_COMPONENTES`, 1 `Change`, `PreviousVoucherId` = el firmado.
  - `Completar_sin_cambios_no_emite_vale`: el vigente sigue igual.
  - `Equipo_disponible_con_cambios_no_emite_vale` (Foco 4).
- [ ] **Paso 2:** correr; fallan. **Paso 3:** implementar. **Paso 4:** correr; verde (incluye `MaintenanceStatusTransitionsTests`).
- [ ] **Paso 5:** pedir autorización y commit `feat(maintenance): vale nuevo si cambian componentes`.

### Tarea 7: Pantallas — lienzo de firma, vales en la ficha, Mis equipos, dashboard

**Archivos:**
- Crear: `frontend/src/shared/components/SignaturePad.vue` (`<canvas>` + Pointer Events; emite `signed(pngBase64)`; botones "Borrar" y "Firmar"; "Firmar" deshabilitado si no hay trazo; modo pantalla completa)
- Crear: `frontend/src/modules/assets/components/AssignmentVoucherPanel.vue`
- Modificar: `frontend/src/modules/assets/api.ts`, `types.ts` (tipos de `CustodyVoucherResponse` de la Tarea 5)
- Modificar: `frontend/src/modules/assets/views/AssetDetailPage.vue` (cada asignación muestra su `AssignmentVoucherPanel`)
- Modificar: `frontend/src/modules/assets/views/MyAssetsPage.vue` (aviso "Tienes N vales por firmar" + firmar)
- Modificar: dashboard ADMIN: contador "Vales pendientes" (dato del endpoint de dashboard existente; agregar el conteo en `backend/Modules/Dashboard` con su prueba)
- Modificar: `frontend/src/modules/assets/README.md`

`AssignmentVoucherPanel` muestra estado, folio, canal y testigo; acciones según estado y permiso
`assignments.manage`: pendiente → "Firmar aquí", "Imprimir", "Subir firmado"; firmado → "Ver PDF"; asignación
activa sin vale → "Generar vale". Errores 400/403/409 con el mensaje del servidor; 409 recarga el vale.

- [ ] **Paso 1:** implementar; `npm run build` y `npm run lint` limpios.
- [ ] **Paso 2:** probar en el navegador (sandbox): firmar como técnico en la ficha y como resguardante en
  Mis equipos (táctil o mouse), imprimir, subir escaneo, ver PDF; volver a cargar muestra el estado nuevo.
- [ ] **Paso 3:** pedir autorización y commit `feat(ui): firma y gestión del vale de resguardo`.

### Tarea 8: Cierre

- [ ] Spec del diseño a "implementado" y apuntar a `backend/Modules/CustodyVouchers/specs/custody-vouchers.spec.md`.
- [ ] `docs`/`README.md`: tabla de funciones menciona el vale.
- [ ] Suite backend completa, build/lint frontend, y `tecnm update --yes` en sandbox aplica los scripts nuevos en orden.

**Fuera de este plan:** la fase de normalización (fabricante duplicado, total derivable, garantía en dos lugares),
que va en un plan aparte después de este.
