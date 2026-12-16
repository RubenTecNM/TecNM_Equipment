# Normalización 3FN — Plan de implementación

> Ejecución en línea (executing-plans), sin subagentes, sin commits sin autorización (AGENTS.md regla 2).

**Objetivo:** la base cumple 3FN quitando las cinco dependencias de `specs/normalizacion-3fn.design.md`.
**Arquitectura:** un script de migración idempotente + `database.sql` con la forma final; el backend resuelve el
modelo del equipo; la API de pantallas no cambia de forma.
**Stack:** PostgreSQL 18, .NET 10 + EF Core (database-first, mapeo a mano), Vue 3.
**Spec:** `specs/normalizacion-3fn.design.md`

## Restricciones globales
- Scripts idempotentes, registrados en orden en `scripts/README.md` (después de `add-custody-vouchers.sql`, antes de
  `add-assignments-permission.sql`); `PostgresTestSupport` y el `.csproj` de pruebas los incluyen.
- Sin librerías nuevas. Transacción, `audit_log` y lock del activo primero (reglas 13/19). Soft delete (regla 20).
- `database.sql` corre antes de cada migración: debe funcionar sobre la forma vieja y la nueva.

## Review Focus
1. BD real con equipos incoherentes: la migración conserva el tipo y la marca que hoy muestra cada equipo.
2. Re-ejecutar `database.sql` + todos los scripts sobre una BD ya migrada no falla ni duplica modelos.
3. Alta con un `modelId` de otro tipo → 400 con motivo, no un equipo incoherente.
4. Carga masiva con fabricante/modelo nuevos y sin modelo → genera los modelos correctos, sin duplicar "Genérico".
5. Renovar sesión de un usuario de LoginControl sin `central_user_id` en el token sigue funcionando.

---

### Tarea 1: Migración y esquema
- Crear `scripts/normalize-3nf.sql` con las reglas de la spec; editar `database.sql` (forma final de `assets`,
  `models`, `acquisitions`, `asset_disposals`, `refresh_tokens`; índice `ix_assets_active_type` pasa a
  `ix_assets_active_model`; vista `v_asset_summary` desde el modelo); `scripts/README.md`; soporte de pruebas.
- Prueba `Integration/Normalize3nfMigrationTests.cs` (Postgres): BD con la forma vieja (columnas re-agregadas por
  la prueba) e incoherencias → tras el script: modelos repuntados, "Genérico" único por marca+tipo, tipo de
  modelos llenado, garantías de compra copiadas a `asset_warranties`, columnas borradas; re-ejecución idempotente.

### Tarea 2: Backend de activos
- `Asset` sin `AssetTypeId`/`ManufacturerId` (navegación por `Model`); `Model.AssetTypeId` no nulo; mapeo.
- `AssetModelResolver` (nuevo, en `Modules/Assets`): `ResolveAsync(typeId, manufacturerId?, modelId?)` → modelo o
  400; crea "Genérico" auditado. Lo usan alta, edición de datos generales, carga masiva y asistente.
- Filtros por tipo/fabricante vía `Model`; Assets, Incidents, Reports, Catalogs, CustodyVoucherIssuer, Assistant.
- Pruebas: alta con modelo de otro tipo → 400; sin modelo → Genérico reutilizado; filtros por tipo.

### Tarea 3: Carga masiva y datos de prueba
- `AssetImportChecker`/`BulkImportService` crean modelos con tipo y reutilizan "Genérico";
  `SandboxData` genera equipos coherentes; `seed-assistant-demo.sql` sin columnas borradas.

### Tarea 4: Compras, bajas y sesiones
- Compras: sin `TotalAmount` de entrada (respuesta = subtotal + impuesto), sin garantía; pantalla de compras.
- Bajas: sin `ActDocumentPath`. Sesiones: `CentralUserId` sale de `user_external_logins`.
- Pruebas de compras y de renovación de sesión central ajustadas.

### Tarea 5: Cierre
- Specs de módulos y README; suite completa, `npm run build`/`lint`/`test`; sandbox aplica el script y las
  pantallas de activos, compras y carga masiva funcionan.
