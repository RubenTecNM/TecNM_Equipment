# Spec — Componentes (Components)

## Propósito

Hardware interno de cada activo (RAM, disco, procesador, etc.) y su historial de reemplazos.

## Modelo (database.sql)

`asset_components`: asset_component_id, asset_id, component_type_id, description (≤ 250; marca, modelo y
capacidad van aquí: no hay columnas de marca/modelo), serial_number (≤ 150), installed_at, removed_at
(null = instalado), auditoría y baja lógica. Catálogo `component_types` (ALMACENAMIENTO, CPU, FUENTE_PODER,
GPU, OTRO, RAM, TARJETA_MADRE).

## Endpoints (`backend/Modules/Components/`, permiso `components.manage`: solo ADMIN)

| Método | Ruta | Descripción |
| --- | --- | --- |
| GET | `/api/assets/{assetId}/components?includeRemoved=` | Instalados (y con `includeRemoved`, el historial) |
| POST | `/api/assets/{assetId}/components` | Agregar `{ componentTypeId, description, serialNumber, installedAt }` |
| POST | `.../{id}/replace?expectedVersion=` | Reemplazar `{ description, serialNumber, replacedAt }` |
| POST | `.../{id}/remove?expectedVersion=` | Retirar sin reemplazo `{ removedAt }` |
| DELETE | `.../{id}?expectedVersion=` | Borrado lógico de una captura errónea (`ISoftDeleteAuditor`) |

## Reglas de negocio

- Se permiten varios componentes vigentes del mismo tipo (dos módulos de RAM).
- Descripción o número de serie obligatorio (al menos uno). Fechas no futuras.
- Reemplazar: el actual queda con `removed_at` = fecha del cambio y se crea el nuevo del mismo tipo, en la
  misma transacción (UPDATE + INSERT en `audit_log`). La fecha no puede ser anterior a la instalación del actual.
- No se reemplaza ni retira uno ya retirado (400).
- Los componentes solo cambian con el activo `EN_MANTENIMIENTO` (agregar, editar, reemplazar, retirar; en
  cualquier otro estado = 400 "abre un mantenimiento"). Se captura lo que se agregó o cambió, no el desglose
  completo. Borrar una captura errónea se permite en cualquier estado. Ver `specs/vale-resguardo.design.md`.
- Toda escritura va en `ITransactionRunner.RunAsync` + `audit_log`; versión vieja = 409.

## Criterios de aceptación

- [x] Alta, reemplazo, retiro y borrado lógico con historial de cambios
- [x] Sección "Componentes" en la ficha del activo
- [x] Editar un componente instalado: `PUT /api/assets/{assetId}/components/{id}?expectedVersion=` (descripción, serie, fecha de instalación; sin cambios no audita; retirado o activo dado de baja → 400). Botón "Editar" en la ficha.
- [x] Buscar por número de serie de componente: el buscador de Activos (`GET /api/assets?search=`) también encuentra el equipo cuyo componente instalado tiene esa serie.

## Implementación

- Módulo: `backend/Modules/Components/`
- Frontend: `frontend/src/modules/assets/components/AssetComponentsSection.vue` (sin página propia)
- Tests: `ComponentsTests`
