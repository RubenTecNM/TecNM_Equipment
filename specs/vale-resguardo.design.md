# Diseño — Vale de resguardo, componentes solo en mantenimiento y normalización

Estado: **implementado** (2026-12-13). Al implementarse, el detalle vigente pasa a
`backend/Modules/Assets/specs/` (vales) y `backend/Modules/Components/specs/` (regla de componentes).

## Por qué

El vale de resguardo dice **quién responde por un equipo**. Hoy la asignación (`asset_assignments`) cambia el
estado a `ASIGNADO` pero no deja constancia firmada: si falta una pieza o el equipo, no hay documento que diga qué
recibió la persona y cuándo. Cada vez que cambia el responsable, o lo que el responsable tiene en las manos, debe
existir un vale nuevo firmado.

## Objetivos

1. Cada asignación genera un vale de resguardo en PDF que se firma por **uno de dos caminos**:
   - **Digital:** firma dibujada (dedo o mouse) en el sistema.
   - **Físico:** se imprime el PDF, se firma a mano y se sube escaneado.
2. La firma digital se puede hacer de **dos formas** (decisión del usuario, opción C):
   - **En persona:** en la sesión del técnico/ADMIN que entrega; el vale registra quién la presenció.
   - **Desde la cuenta propia:** el resguardante entra con LoginControl y firma desde "Mis equipos".
3. **Cada reasignación exige firma nueva**: devolver cierra el vale vigente; asignar a otra persona crea uno nuevo.
4. Si un equipo asignado sale de mantenimiento **con componentes cambiados**, se cierra su vale y se crea uno nuevo
   pendiente de firma **para la misma persona** (decisión del usuario: sí se vuelve a firmar).
5. El vale **no** lleva el desglose completo del equipo: solo identifica el equipo (código, tipo, marca, modelo,
   serie, estado, ubicación). Lleva la sección **"Cambios desde el último vale"** solo si hubo cambios de componentes.
6. Los componentes solo se pueden agregar, quitar o reemplazar mientras el equipo está **`EN_MANTENIMIENTO`**. Se
   captura lo que se agregó o cambió, no un inventario completo.

## No objetivos

- e.firma del SAT ni firma electrónica avanzada (descartada por el usuario).
- Requisiciones en Adquisiciones: **ya no existen**. El módulo solo registra compras hechas (proveedor, OC,
  factura, montos, activos). No hay cambio que hacer; se confirmó en `frontend/src/modules/procurement` y en
  `procurement.spec.md`.
- Firmas del jefe de área o de varias personas en un mismo vale.
- Vales para préstamos sin asignación.

## Anti-objetivos (sería un fracaso aunque funcione)

- Un vale firmado que se pueda editar o regenerar distinto: el PDF firmado es inmutable.
- Bloquear la entrega del equipo porque la persona no tiene cuenta: el camino en persona y el físico siempre existen.
- Exigir capturar todas las piezas del equipo al asignarlo.

## Enfoques considerados

| Enfoque | Qué es | Contra |
|---|---|---|
| A. Solo en persona | Firma en la pantalla del técnico | No comprueba la identidad del firmante |
| B. Solo cuenta propia | El resguardante firma desde "Mis equipos" | Requiere cuenta LoginControl; vales pendientes por días |
| **C. Ambas (elegido)** | En persona por defecto; cuenta propia si la tiene | Dos entradas al mismo flujo de firma |

Elegido **C** por el usuario. El vale guarda el canal (`PRESENCIAL` o `CUENTA_PROPIA`).

## Diseño

### Modelo de datos (script nuevo `scripts/add-custody-vouchers.sql`, idempotente, y en `database.sql`)

Tabla `custody_vouchers` (histórica, **sin** soft delete, como `asset_assignments`: no se corrige borrando):

| Columna | Tipo | Nota |
|---|---|---|
| `custody_voucher_id` | bigint identity PK | Folio del vale |
| `asset_assignment_id` | bigint NOT NULL FK `asset_assignments` | El equipo y la persona salen de aquí (no se repiten) |
| `reason` | varchar(30) CHECK IN (`ASIGNACION`,`CAMBIO_COMPONENTES`) | Por qué se generó |
| `status` | varchar(20) CHECK IN (`PENDIENTE`,`FIRMADO`,`CERRADO`,`CANCELADO`) | |
| `content_snapshot` | jsonb NOT NULL | Lo que dice el vale, congelado al generarlo (ver abajo) |
| `previous_voucher_id` | bigint FK `custody_vouchers` NULL | Vale anterior del mismo equipo, para "cambios desde" |
| `generated_at` | timestamptz NOT NULL | |
| `sign_method` | varchar(10) CHECK IN (`DIGITAL`,`FISICO`) NULL | Se llena al firmar |
| `sign_channel` | varchar(20) CHECK IN (`PRESENCIAL`,`CUENTA_PROPIA`) NULL | Solo si `DIGITAL` |
| `witnessed_by` | bigint FK `app_users` NULL | Técnico/ADMIN presente (firma presencial o subida física) |
| `signed_at` | timestamptz NULL | |
| `document_id` | bigint FK `documents` NULL | PDF firmado o escaneo subido |
| `file_sha256` | char(64) NULL | Huella del archivo guardado |
| `closed_at` | timestamptz NULL | |
| `created_*`, `updated_*`, `version` | | Convención del repo |

Restricciones:
- Índice único parcial: un solo vale **no** `CERRADO`/`CANCELADO` por `asset_assignment_id`.
- CHECK de coherencia: `FIRMADO` ⇒ `signed_at`, `sign_method`, `document_id` y `file_sha256` no nulos;
  `DIGITAL` ⇒ `sign_channel` no nulo.
- `documents.owner_type` acepta `CUSTODY_VOUCHER` (script ajusta el CHECK; `DocumentOwnerTypes` lo agrega).

`content_snapshot` es jsonb a propósito: es la foto inmutable de un documento legal (datos del equipo, nombre del
resguardante, ubicación, cambios), no datos operativos. Por eso no contradice la normalización.

### Cambios desde el último vale

Se calculan al generar el vale desde `asset_components` del activo: filas con `installed_at` o `removed_at`
posteriores a `generated_at` del vale anterior (`previous_voucher_id`). Se congelan en `content_snapshot`.
Si no hay vale anterior (primer vale del equipo), no hay sección de cambios.

### Flujos

1. **Asignar** (`POST /api/assets/{id}/assignments`, sin cambio de contrato): en la misma transacción crea el vale
   `PENDIENTE` (`ASIGNACION`). El equipo queda `ASIGNADO` de inmediato; la firma no bloquea la entrega.
2. **Ver/imprimir** (`GET /api/custody-vouchers/{id}/pdf`): pendiente → PDF desde `content_snapshot` con espacio de
   firma (sirve para el camino físico); firmado → el archivo guardado, tal cual.
3. **Firmar digital** (`POST /api/custody-vouchers/{id}/sign`, cuerpo: firma PNG en base64):
   - Si el usuario actual es el resguardante → canal `CUENTA_PROPIA`.
   - Si tiene `assignments.manage` y no es el resguardante → canal `PRESENCIAL`, `witnessed_by` = usuario actual.
   - Genera el PDF final (QuestPDF, ya instalado) con la firma incrustada, fecha, folio y canal; guarda el archivo
     con `IFileStorageService` como documento `CUSTODY_VOUCHER`; calcula SHA-256; pasa a `FIRMADO`.
4. **Subir físico** (`POST /api/custody-vouchers/{id}/scan`, PDF/JPG/PNG, límites de `documents`): requiere
   `assignments.manage`; `sign_method = FISICO`, `witnessed_by` = quien sube, hash del archivo, `FIRMADO`.
5. **Devolver** (`.../assignments/{id}/return`): vale vigente `FIRMADO` → `CERRADO`; `PENDIENTE` → `CANCELADO`.
6. **Completar mantenimiento** (`CompleteMaintenanceAsync`): si el activo vuelve a `ASIGNADO` y hubo cambios de
   componentes desde el vale vigente → cierra (o cancela si estaba pendiente) el vigente y crea uno `PENDIENTE`
   (`CAMBIO_COMPONENTES`) en la misma asignación, con `previous_voucher_id`.

Todo en una transacción con `IAuditLogService.LogAsync` (reglas 13 y 19: lock del activo primero). Snapshots de
auditoría sin la imagen de la firma (solo folio, estado, hash).

### Componentes solo en mantenimiento

`ComponentRules.EnsureAssetInServiceAsync` (usada por alta, edición, retiro, reemplazo y borrado de componente)
pasa de "no dado de baja" a "**debe estar `EN_MANTENIMIENTO`**". Solo `ComponentsService` escribe
`asset_components`, así que es el único punto. El mensaje de error indica abrir un mantenimiento. La UI de
componentes en la ficha del activo oculta los botones de cambio fuera de mantenimiento.

### Pantallas

- **Ficha del activo → Asignaciones:** cada asignación muestra su vale (estado, canal, folio) y acciones:
  "Firmar aquí" (abre lienzo de firma a pantalla completa, para voltear el dispositivo), "Imprimir",
  "Subir firmado", "Ver PDF".
- **Mis equipos:** aviso "Tienes N vales por firmar"; botón "Firmar" con el mismo lienzo.
- **Dashboard (ADMIN):** contador de vales pendientes.
- Lienzo con `<canvas>` nativo y eventos de puntero; sin librerías nuevas. Botones "Borrar" y "Firmar"; se rechaza
  una firma vacía.

### Permisos

Decisión del usuario: **los técnicos también entregan equipos**. Permiso nuevo **`assignments.manage`**
(script idempotente `scripts/add-assignments-permission.sql`, registrado en `scripts/README.md`):

- Cubre: asignar, devolver, generar vale, firmar en persona (como testigo) y subir vale escaneado.
- Los endpoints de asignación y devolución pasan de `assets.update` a `assignments.manage`. ADMIN lo tiene por
  tener todos; no se da `assets.update` al TECNICO.
- Se agrega a la matriz fija de TECNICO en `solo-logincontrol.sql` (y su documentación en `scripts/README.md` y
  `AGENTS.md` regla 20), para que la re-ejecución no lo quite.

Firmar desde la cuenta propia solo exige ser el resguardante. Ver el PDF: `assets.view` o ser el resguardante.

### Equipos ya asignados

El script **no** crea vales para asignaciones existentes. Las pantallas ofrecen "Generar vale" en asignaciones
activas sin vale (crea uno `PENDIENTE`, `ASIGNACION`).

## Normalización de la base (revisión pedida)

Resuelto en `specs/normalizacion-3fn.design.md` (2026-12-13). Hallazgos en `database.sql`; cada corrección requiere migración de datos y va en una fase **aparte**, después de
los vales:

1. **`assets.manufacturer_id` duplica `models.manufacturer_id`** (dependencia transitiva, viola 3FN). Pueden
   contradecirse. Propuesta: el fabricante del activo se deriva del modelo; `assets.manufacturer_id` solo se
   conserva cuando no hay modelo, con CHECK `model_id IS NULL OR manufacturer_id IS NULL` tras migrar.
   Hay que revisar Carga masiva (fabricante y modelo libres) antes de decidir.
2. **`acquisitions.total_amount` es derivable** de `subtotal + tax_amount`. Propuesta: CHECK de coherencia
   cuando los tres existen (más simple que quitar la columna, porque a veces solo se conoce el total).
3. **Garantía en dos lugares**: `acquisitions.warranty_start/end` y `asset_warranties`. Propuesta: la garantía
   vive solo en `asset_warranties`; la compra la propone a sus activos al registrarse y se retiran las columnas.
4. **`maintenance_records.parts_used` (texto libre)** se traslapa con `asset_components`. Con la regla nueva
   (componentes solo en mantenimiento) las piezas quedan en `asset_components`; `parts_used` queda para
   consumibles sin número de serie (pasta térmica, tornillos). No se quita.
5. `assets.current_location_id` es derivable de `asset_movements`, pero es una caché documentada para consultas
   rápidas. Se conserva.

## Lo que queda al constructor

- Diseño visual exacto del PDF (logo TecNM si existe en el repo; si no, texto).
- Nombres de DTOs, componentes Vue y textos de botones siguiendo las convenciones del módulo.
- Pruebas: firma presencial vs. cuenta propia, firma vacía rechazada, devolución cierra/cancela, mantenimiento
  con y sin cambios, componente fuera de mantenimiento → 400, vale firmado inmutable (hash).
