# Diseño — Normalización de la base a 3FN

Estado: **implementado** (2026-12-13). Opción A "el modelo manda" elegida por el usuario.

## Por qué

El usuario quiere que toda la base cumpla al menos la tercera forma normal. Una auditoría de las 56 tablas
(2026-12-13) encontró cinco dependencias transitivas o datos derivables; el resto ya cumple o guarda copias a
propósito (ver "Se quedan"). En la BD de desarrollo, 85,601 equipos tenían un fabricante distinto al de su modelo
y 92,226 un tipo distinto: el esquema permite la incoherencia y nada la detecta.

## Cambios

| # | Hoy | Dependencia | Queda |
|---|-----|-------------|-------|
| 1 | `assets.asset_type_id`, `assets.manufacturer_id` además de `assets.model_id` | `asset → model → tipo, fabricante` | `assets.model_id NOT NULL`; tipo y fabricante salen del modelo. `models.asset_type_id NOT NULL`. Sin modelo conocido → modelo **"Genérico"** de esa marca (o sin marca) y tipo |
| 2 | `acquisitions.total_amount` | `= subtotal + tax_amount` | se borra; el total se calcula en la respuesta |
| 3 | `acquisitions.warranty_start/_end` | duplica `asset_warranties` | se borran; la garantía vive solo en `asset_warranties` (la migración copia las que existan a cada equipo de la compra) |
| 4 | `asset_disposals.act_document_path` | sin uso; el acta vive en `documents` | se borra |
| 5 | `refresh_tokens.central_user_id` | `token → usuario → login LoginControl` (`UNIQUE(user_id, provider)`) | se borra; se lee de `user_external_logins` (`provider = 'logincontrol'`) |

`models`: la unicidad pasa de `(manufacturer_id, model_name)` a `(manufacturer_id, asset_type_id, model_name)
NULLS NOT DISTINCT` (un "Genérico" por marca y tipo; un modelo sin marca no se duplica).

## Reglas de la migración (`scripts/normalize-3nf.sql`, idempotente)

- Conserva lo que hoy se ve de cada equipo: tipo y fabricante del **equipo** ganan sobre los del modelo.
- Equipo sin modelo → "Genérico" de (su fabricante, su tipo), creado si no existe.
- Equipo cuyo modelo no cuadra con su tipo o su fabricante (ambos no nulos) → modelo con el mismo nombre para
  (su fabricante, su tipo), creado si no existe. Si el equipo no tenía fabricante, se queda el del modelo.
- Modelo sin tipo → el tipo más usado por sus equipos; sin equipos → `OTHER`.
- Después borra las columnas (solo si existen) y pone los `NOT NULL`. Toda la migración en una transacción.
- `database.sql` queda con la forma final y su vista `v_asset_summary` lee tipo y fabricante del modelo, así que
  corre antes y después de la migración.

## API

Sin cambios de forma para las pantallas: alta y edición siguen recibiendo `assetTypeId`, `manufacturerId?`,
`modelId?`, y las respuestas siguen trayendo tipo, fabricante y modelo. El servicio resuelve el modelo:
- con `modelId`: el modelo debe ser de ese tipo (y de ese fabricante si se manda) → si no, 400 con el motivo;
- sin `modelId`: usa o crea el "Genérico" de (fabricante, tipo).
Compras: se quita `totalAmount` de la entrada (la respuesta lo calcula) y los campos de garantía del formulario.

## Se quedan (no rompen 3FN)

Copias congeladas a propósito (ubicación esperada del levantamiento, estado antes/después del mantenimiento,
ubicación del ticket, contenido y SHA-256 del vale), `audit_log`, `documents` con dueño polimórfico (integridad por
trigger), estados como texto con CHECK, `asset_specifications` clave-valor.

## Fuera de alcance

`software.vendor` → FK a fabricantes; `is_current` → fecha de retiro; ligar componentes al mantenimiento.

---

# Auditoría 3FN del esquema completo (56 tablas)

Complementa a "Se quedan": aquí se justifica **tabla por tabla** por qué el esquema completo cumple 1FN, 2FN y 3FN
después de la migración, con la evidencia que se puede volver a medir.

## Evidencia medida (BD de desarrollo, 2026-12-13)

| Comprobación | Consulta | Resultado |
|---|---|---|
| Tablas base del esquema | `information_schema.tables` (`inventario`, `BASE TABLE`) | **56** |
| Llaves foráneas | `information_schema.table_constraints` (`FOREIGN KEY`) | **212** |
| Columnas de tipo arreglo | `data_type LIKE '%[]'` | **0** |
| PK compuestas | `pg_index ... indisprimary` con más de una columna | **2**: `role_permissions(role_id, permission_id)`, `acquisition_assets(acquisition_id, asset_id)` |
| Columnas `jsonb` | `data_type = 'jsonb'` | **3**, todas snapshots: `audit_log.old_data`, `audit_log.new_data`, `custody_vouchers.content_snapshot` |
| `assets` sin tipo ni fabricante propios | `information_schema.columns` | no existen `asset_type_id` ni `manufacturer_id` (salen del modelo) |
| `acquisitions` sin total | ídem | no existe `total_amount` (`subtotal` + `tax_amount`) |

## 1FN — valores atómicos, sin grupos repetidos

- **Todas las columnas son escalares**: `varchar`, `text`, `numeric`, `integer`, `date`, `timestamptz`, `boolean`,
  `inet`, `macaddr`, `uuid`, `char(3)`, `char(64)`. No hay columnas compuestas (una dirección es un `text`, un RFC es
  un `varchar`, una fecha y hora es un solo `timestamptz`).
- **Cero columnas de arreglo** (medido): no hay `text[]`, `bigint[]` ni equivalentes. Nada de listas separadas por
  comas (`parts_used` es prosa de una intervención, no una lista de refacciones).
- **Ningún grupo repetido almacenado**: cada relación "muchos" es su propia tabla, con su propia PK y su FK al
  padre: `asset_components`, `asset_os_history`, `asset_software`, `asset_services`, `asset_specifications`,
  `network_interfaces`, `asset_movements`, `asset_assignments`, `asset_warranties`, `incidents`,
  `maintenance_records`, `acquisition_assets`, `role_permissions`, `ticket_comments`, `inventory_records`,
  `software_license_assignments`, `documents`.
- **Las 3 columnas `jsonb` no son un grupo repetido**: son el *valor* de un evento inmutable (la foto de la fila
  antes y después en `audit_log`, y el contenido firmado del vale en `custody_vouchers`). No se consultan como
  estado operativo ni se actualizan; sustituirlas por tablas de atributos destruiría justo lo que garantizan
  (que el histórico no cambie cuando cambie el catálogo o el nombre de una persona).
- Los pares clave-valor (`asset_specifications`, `building_settings`) son la forma relacional de guardar atributos
  opcionales: **una fila por atributo**, única por `(padre, clave)`, con el valor dependiendo de esa pareja.

## 2FN — sin dependencias parciales

Solo hay **dos PK compuestas** y ninguna tiene atributos que dependan de una parte:

| Tabla | PK | Atributos no clave | Veredicto |
|---|---|---|---|
| `role_permissions` | `(role_id, permission_id)` | ninguno | Trivialmente 2FN/3FN: es la tabla puente del RBAC. |
| `acquisition_assets` | `(acquisition_id, asset_id)` | `unit_cost` | `unit_cost` es el costo **de esa unidad en esa compra** (una compra puede traer el mismo modelo a distinto precio): depende de la pareja completa. |

Las claves candidatas compuestas que no son PK se comportan igual y se revisaron una por una:
`building_settings(location_id, setting_key) → setting_value`; `asset_specifications(asset_id, specification_key)
→ specification_value, unit`; `inventory_records(inventory_session_id, asset_id) → found, location_found_id,
expected_location_id, adjustment…`; `models(manufacturer_id, asset_type_id, model_name) NULLS NOT DISTINCT`;
`software(name, vendor)`; `asset_services(asset_id, service_id)`; `user_external_logins(provider, subject)` y
`(user_id, provider)`; `ux_user_permission_grants_active(user_id, permission_id)`.
En todos, el atributo describe a la pareja y no a uno de sus miembros.

## 3FN — sin dependencias transitivas (atributo no clave → atributo no clave)

No queda ninguna. Las cinco que existían se eliminaron (ver "Cambios") y hoy el esquema las impide por
construcción:

| Cadena que ya no existe | Cómo se impide ahora |
|---|---|
| `asset → model → tipo, fabricante` | `assets` solo guarda `model_id`; el tipo y el fabricante existen únicamente en `models`/`manufacturers` y la vista `v_asset_summary` los une al consultar. |
| `acquisition → subtotal + tax → total` | `total_amount` no existe; el total se calcula en la respuesta. |
| `acquisition → garantía` (copiada de `asset_warranties`) | Las columnas de garantía de `acquisitions` no existen; la garantía vive solo en `asset_warranties`. |
| `disposal → ruta del acta` | `asset_disposals.act_document_path` no existe; el acta es una fila de `documents`. |
| `refresh_token → usuario → login central` | `refresh_tokens.central_user_id` no existe; el vínculo se lee de `user_external_logins` y cada token guarda **su propia** sesión central. |

Reglas generales que se cumplen en las 56 tablas:

- **Catálogos**: las tablas operativas guardan el `*_id` del catálogo y **nunca** su `code`/`name`. Cambiar el nombre
  de un catálogo no reescribe el histórico.
- **Usuarios**: `app_users` guarda `role_id`; no copia `roles.code` ni `roles.name`. Los nombres de las personas
  existen solo en `app_users` y se referencian por FK (`assigned_to`, `reported_by`, `performed_by`…).
- **Direcciones de la jerarquía**: `locations` guarda `parent_location_id`; no materializa código, nombre ni nivel
  del padre.
- **Sin totales ni conteos materializados**: el conteo por ubicación es `v_location_equipment_summary`; el costo de
  una compra se calcula; `software_licenses.quantity_purchased` es un dato comprado, no un derivado de las
  asignaciones.
- **Estados**: se guarda el estado **actual** (`assets.asset_status_id`, `incidents.incident_status_id`) o el
  código con `CHECK` (`tickets.status`, `inventory_sessions.status`), nunca el nombre del estado ni un historial
  resumido en la misma fila.
- **Boyce-Codd**: los determinantes declarados son claves candidatas (PK o restricción `UNIQUE`), así que el
  esquema también cumple BCNF. La única laguna es que `documents.storage_key` no se declara `UNIQUE` (hueco de
  integridad, no de forma normal).

## Auditoría tabla por tabla

### Seguridad y sesiones (8)

| Tabla | Clave | Por qué cumple |
|---|---|---|
| `roles` | `role_id`; `code` UNIQUE | `name`/`description` dependen del rol. |
| `permissions` | `permission_id`; `code` UNIQUE | Ídem. |
| `role_permissions` | `(role_id, permission_id)` | Puente sin atributos no clave. |
| `app_users` | `user_id`; `username` y `email` UNIQUE | Solo `role_id`; el `CHECK` liga `auth_source` con `password_hash` sin duplicar datos de otro lado. |
| `user_permission_grants` | `user_permission_grant_id`; `(user_id, permission_id)` único parcial | `expires_at` y `notes` son del otorgamiento. |
| `refresh_tokens` | `refresh_token_id`; `token_hash` UNIQUE | `family_id`, `replaced_by_id` y `central_session_*` son del token. |
| `user_external_logins` | `user_external_login_id`; `(provider, subject)` y `(user_id, provider)` UNIQUE | `email` es el que reportó el proveedor **al vincular** (atributo del vínculo, no del usuario). |
| `cli_auth_codes` | `cli_auth_code_id`; `code_hash` UNIQUE | `expires_at`/`used_at` del código. |

### Catálogos (15)

`asset_types`, `asset_statuses`, `location_types`, `component_types`, `incident_types`, `incident_priorities`,
`incident_statuses`, `maintenance_types`, `relation_types`, `assignment_types`, `movement_reasons`,
`disposal_reasons`, `software_types`, `license_types`, `ticket_categories`: todas con `<id> PK`, `code UNIQUE`
(`manufacturers`/`services` usan `name UNIQUE`) y `name`/`description` que dependen solo de esa clave.
Se mantienen como tablas separadas —y no una sola con un `catalog_type`— porque cada una tiene su propia FK y
podrá tener atributos propios; no es una violación de forma normal.

### Maestros y ubicaciones (5)

| Tabla | Clave | Por qué cumple |
|---|---|---|
| `manufacturers` | `manufacturer_id`; `name` UNIQUE | Un atributo propio. |
| `models` | `model_id`; `(manufacturer_id, asset_type_id, model_name)` UNIQUE NULLS NOT DISTINCT | El modelo es quien define tipo y fabricante; `assets` solo lo referencia. |
| `locations` | `location_id`; `code` UNIQUE | `parent_location_id` es FK; no se copia nada del padre. |
| `building_settings` | `building_setting_id`; `(location_id, setting_key)` UNIQUE | El valor depende de la pareja. |
| `services` | `service_id`; `name` UNIQUE | Un atributo propio. |

### Activos e internos (7)

| Tabla | Clave | Por qué cumple |
|---|---|---|
| `assets` | `asset_id`; `inventory_code` UNIQUE; `serial_number` único parcial | `model_id NOT NULL` + `asset_status_id` + `current_location_id` (puntero actual, ver copias). Nada de tipo/fabricante. |
| `asset_specifications` | `<id>`; `(asset_id, specification_key)` UNIQUE | `specification_value`/`unit` dependen de la pareja. |
| `asset_components` | `asset_component_id` | Tipo por FK, descripción y serie del componente, instalación/retiro. |
| `asset_os_history` | `asset_os_history_id`; `(asset_id) WHERE is_current` único parcial | Historial por filas; `is_current` marca la vigente. |
| `network_interfaces` | `network_interface_id` | Nombre, MAC e IP del activo. |
| `asset_relations` | `asset_relation_id`; `CHECK (primary <> related)` | Tipo por FK. |
| `asset_services` | `asset_service_id`; `(asset_id, service_id)` UNIQUE | Relación pura. |

### Software (4)

| Tabla | Clave | Por qué cumple |
|---|---|---|
| `software` | `software_id`; `(name, vendor)` UNIQUE | `vendor` es texto del programa (deuda de maestro, ver "Fuera de alcance"), no una dependencia transitiva. |
| `asset_software` | `asset_software_id`; `(asset_id, software_id) WHERE is_current` único parcial | Instalación con versión y vigencia. |
| `software_licenses` | `license_id` | Programa, tipo y proveedor por FK; cantidad comprada es un dato, no un conteo. |
| `software_license_assignments` | `license_assignment_id`; `CHECK num_nonnulls(asset_id, user_id) = 1` | Un destino por asignación, con fechas propias. |

### Compras y garantías (4)

| Tabla | Clave | Por qué cumple |
|---|---|---|
| `suppliers` | `supplier_id`; `name` UNIQUE | Datos propios del proveedor. |
| `acquisitions` | `acquisition_id` | `supplier_id` FK; `subtotal` y `tax_amount` son datos; el total no se guarda. |
| `acquisition_assets` | `(acquisition_id, asset_id)` | `unit_cost` del par. |
| `asset_warranties` | `warranty_id` | Única fuente de garantía por activo. |

### Operación: incidentes, mantenimiento, movimientos, bajas y conteos (7)

| Tabla | Clave | Por qué cumple |
|---|---|---|
| `incidents` | `incident_id` | Activo, tipo, prioridad y estado por FK; autores por FK; texto y fechas propios. |
| `maintenance_records` | `maintenance_record_id` | Activo, tipo, incidente opcional y responsable por FK; fechas y costo propios. |
| `asset_assignments` | `asset_assignment_id` | `assigned_to`, tipo y `location_id` del **momento** de la asignación. |
| `asset_movements` | `asset_movement_id` | Origen, destino, motivo y autor son el hecho congelado; no se recalcula del estado actual. |
| `asset_disposals` | `asset_disposal_id`; `asset_id` UNIQUE (una baja por activo); `folio` UNIQUE | Motivo por FK; el acta vive en `documents`. |
| `inventory_sessions` | `inventory_session_id` | Nombre, estado y ubicación de la sesión. |
| `inventory_records` | `inventory_record_id`; `(inventory_session_id, asset_id)` UNIQUE | `found`, `location_found_id`, `expected_location_id`, `adjustment` e `incident_id` dependen del par sesión-activo. |

### Documentos y vales (2)

| Tabla | Clave | Por qué cumple |
|---|---|---|
| `documents` | `document_id`; `(owner_type, owner_id)` indexado | Metadatos del archivo, no una copia del dueño; la existencia del dueño la valida un trigger porque el dueño es polimórfico (6 tablas). |
| `custody_vouchers` | `custody_voucher_id`; vigente único parcial por `asset_assignment_id` | Firma, documento y SHA-256 propios; `content_snapshot` es la foto inmutable del vale. |

### Tickets (2)

| Tabla | Clave | Por qué cumple |
|---|---|---|
| `tickets` | `ticket_id` | Solicitante, asignado, categoría, prioridad, activo y ubicación por FK; resolución y fechas propias. |
| `ticket_comments` | `ticket_comment_id` | Autor, cuerpo e `is_internal` del comentario; inmutable. |

### Auditoría y operación técnica (2)

| Tabla | Clave | Por qué cumple |
|---|---|---|
| `audit_log` | `audit_log_id` | Evento inmutable: `(table_name, record_id)` + snapshots `jsonb`; no es estado consultable. |
| `mail_outbox` | `mail_outbox_id` | Patrón outbox: asunto y cuerpo son el mensaje a enviar, no una plantilla resuelta al leer. |

Las vistas (`v_asset_summary`, `v_location_equipment_summary`, `v_asset_timeline_refs`, `v_incident_timeline_refs`)
y las funciones (`generic_model_id`, `lock_asset_row`, `lock_software_license`) **no almacenan nada**: no entran en
la auditoría y demuestran que los datos derivados se calculan, no se copian.

## Copias que se quedan (y por qué no rompen 3FN)

| Columna | Qué es | Por qué |
|---|---|---|
| `assets.current_location_id` | Puntero a la ubicación actual | Estado actual materializado, escrito en la misma transacción que el movimiento; la fuente de verdad del historial es `asset_movements`. El `COMMENT` lo declara. |
| `assets.asset_status_id` | Estado actual de la máquina de estados | Es el estado de la fila, no un atributo de otro atributo; el historial está en incidentes/mantenimientos. |
| `asset_os_history.is_current`, `asset_software.is_current` | Marca de la versión vigente | Índice único parcial garantiza una sola; evita borrar historial para "actualizar". |
| `inventory_records.expected_location_id` | Dónde debía estar al iniciar el conteo | Foto necesaria: `assets.current_location_id` puede cambiar durante el conteo. |
| `inventory_records.location_found_id` | Dónde se encontró | Hecho del conteo. |
| `asset_movements.from_location_id` | Dónde estaba antes del movimiento | Hecho del evento: se conserva aunque se corrijan movimientos posteriores. |
| `asset_assignments.location_id`, `tickets.location_id` | Ubicación al asignar / del solicitante | Son hechos distintos de la ubicación actual del equipo. |
| `incidents.resolved_at`, `tickets.resolved_at`/`closed_at` | Cuándo ocurrió la transición | Fecha del hecho; `status` no la contiene. |
| `custody_vouchers.content_snapshot`, `file_sha256` | Contenido firmado y su hash | Inmutabilidad legal del vale. |
| `audit_log.old_data`/`new_data` | Foto antes/después | Auditoría inmutable, sin secretos. |
| `user_external_logins.email` | Correo que reportó LoginControl | Atributo del vínculo; puede diferir del correo actual de la cuenta. |
| `mail_outbox.subject`/`body` | Mensaje a enviar | Outbox transaccional. |

Ninguna de estas copias es una dependencia transitiva: **ninguna se calcula a partir de otro atributo no clave de la
misma fila**. Son estado actual, fotos de un evento o datos de integridad.

## Deuda detectada en la auditoría (no son violaciones de forma normal)

- `app_users.password_hash` y `app_users.welcome_seen` no se usan desde LoginControl; `auth_source` es siempre
  `'sso'`. Columnas muertas: no violan 3FN, pero sobran.
- `user_permission_grants` no recibe altas; se conserva mientras la API la lea.
- `documents.storage_key` debería ser `UNIQUE` (integridad, no forma normal).
- `documents.created_by`/`updated_by`/`deleted_by` no declaran FK a `app_users` (hueco de integridad, no de forma
  normal).
- `software.vendor` es texto libre repetido; unificarlo con `manufacturers` es mejora de maestros, no de 3FN.
- `tickets.status` usa `CHECK` en texto mientras `incidents` usa catálogo (`incident_statuses`): inconsistencia de
  estilo, no de normalización.

## Cómo volver a verificar

```sql
-- 56 tablas base, 0 arreglos, 3 jsonb, 2 PK compuestas
SELECT count(*) FROM information_schema.tables
 WHERE table_schema='inventario' AND table_type='BASE TABLE';
SELECT table_name, column_name FROM information_schema.columns
 WHERE table_schema='inventario' AND data_type='jsonb';
SELECT count(*) FROM information_schema.columns
 WHERE table_schema='inventario' AND data_type LIKE '%[]';
SELECT c.relname, string_agg(a.attname, ',' ORDER BY a.attnum)
  FROM pg_index i
  JOIN pg_class c ON c.oid=i.indrelid
  JOIN pg_namespace n ON n.oid=c.relnamespace
  JOIN unnest(i.indkey) WITH ORDINALITY k(attnum,ord) ON true
  JOIN pg_attribute a ON a.attrelid=c.oid AND a.attnum=k.attnum
 WHERE i.indisprimary AND n.nspname='inventario'
 GROUP BY c.relname, i.indexrelid HAVING count(*) > 1;
```
