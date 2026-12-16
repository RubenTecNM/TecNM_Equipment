-- ============================================================
-- TEC INVENTARIO - ESQUEMA COMPLETO Y CORREGIDO
-- Reemplaza al par (script base perdido + V2 correcciones).
-- PostgreSQL 18+
-- Ejecutar UNA sola vez sobre una base de datos vacía.
-- ============================================================

CREATE SCHEMA IF NOT EXISTS inventario;
SET search_path TO inventario, public;

-- ============================================================
-- 0. FUNCIONES DE AUDITORIA (se declaran antes que las tablas)
-- ============================================================

-- Incrementa version y refresca updated_at en cada UPDATE.
-- ensure_audit_columns() (sección 14) lo asigna a TODA tabla.
CREATE OR REPLACE FUNCTION touch_version()
RETURNS trigger
LANGUAGE plpgsql
AS $$
BEGIN
  IF TG_OP = 'UPDATE' THEN
    NEW.updated_at := now();
    NEW.version := OLD.version + 1;
  END IF;
  RETURN NEW;
END;
$$;

-- Mantiene consistencia entre is_deleted / deleted_at / deleted_by / is_active:
-- borrar desactiva y restaurar reactiva. ensure_audit_columns() (sección 14) lo asigna a TODA tabla.
CREATE OR REPLACE FUNCTION prevent_invalid_soft_delete()
RETURNS trigger
LANGUAGE plpgsql
AS $$
BEGIN
  IF NEW.is_deleted AND NOT OLD.is_deleted THEN
    NEW.deleted_at := COALESCE(NEW.deleted_at, now());
    NEW.is_active := false;
  ELSIF NOT NEW.is_deleted THEN
    NEW.deleted_at := NULL;
    NEW.deleted_by := NULL;
    IF OLD.is_deleted THEN
      NEW.is_active := true;
    END IF;
  END IF;
  RETURN NEW;
END;
$$;

-- ============================================================
-- 1. SEGURIDAD: ROLES, PERMISOS, USUARIOS
-- ============================================================

CREATE TABLE IF NOT EXISTS roles (
  role_id       bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  code          varchar(40) NOT NULL UNIQUE,
  name          varchar(120) NOT NULL,
  description   text,
  created_at    timestamptz NOT NULL DEFAULT now(),
  created_by    bigint,
  updated_at    timestamptz NOT NULL DEFAULT now(),
  updated_by    bigint,
  is_deleted    boolean NOT NULL DEFAULT false,
  deleted_at    timestamptz,
  deleted_by    bigint,
  version       integer NOT NULL DEFAULT 1
);

CREATE TABLE IF NOT EXISTS permissions (
  permission_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  code          varchar(80) NOT NULL UNIQUE,
  name          varchar(150) NOT NULL,
  description   text,
  created_at    timestamptz NOT NULL DEFAULT now(),
  created_by    bigint,
  updated_at    timestamptz NOT NULL DEFAULT now(),
  updated_by    bigint,
  is_deleted    boolean NOT NULL DEFAULT false,
  deleted_at    timestamptz,
  deleted_by    bigint,
  version       integer NOT NULL DEFAULT 1
);

-- Tabla puente RBAC: un rol tiene muchos permisos (sin auditoría propia,
-- vive y muere con el rol/permiso al que pertenece).
CREATE TABLE IF NOT EXISTS role_permissions (
  role_id       bigint NOT NULL REFERENCES roles(role_id),
  permission_id bigint NOT NULL REFERENCES permissions(permission_id),
  PRIMARY KEY (role_id, permission_id)
);

-- FIX 5: un usuario = un solo rol, vía FK simple NOT NULL.
-- Tres roles (ADMIN, TECNICO, USUARIO_GENERAL): ADMIN lo fija la API en cada login por LoginControl según
-- Auth:AdminEmails; TECNICO lo asigna un ADMIN desde la app (backend/Modules/Users/specs/users.spec.md).
CREATE TABLE IF NOT EXISTS app_users (
  user_id        bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  username       varchar(60) NOT NULL UNIQUE,
  email          varchar(254) NOT NULL UNIQUE,
  -- NULL solo para cuentas de SSO (alta automática por LoginControl); ver app_users_auth_source_hash_chk.
  password_hash  text,
  first_name     varchar(100) NOT NULL,
  last_name      varchar(100) NOT NULL,
  role_id        bigint NOT NULL REFERENCES roles(role_id),
  status         varchar(20) NOT NULL DEFAULT 'activo'
                   CHECK (status IN ('activo','inactivo','suspendido')),
  -- 'sso' (LoginControl, sin contraseña): toda cuenta real. 'password' queda en el CHECK solo por
  -- compatibilidad; scripts/solo-logincontrol.sql pasa las existentes a 'sso'.
  auth_source    varchar(16) NOT NULL DEFAULT 'password',
  -- Sin uso (la pantalla de bienvenida se eliminó); se conserva mientras la API la mapee.
  welcome_seen   boolean NOT NULL DEFAULT true,
  created_at     timestamptz NOT NULL DEFAULT now(),
  created_by     bigint REFERENCES app_users(user_id),
  updated_at     timestamptz NOT NULL DEFAULT now(),
  updated_by     bigint REFERENCES app_users(user_id),
  is_deleted     boolean NOT NULL DEFAULT false,
  deleted_at     timestamptz,
  deleted_by     bigint REFERENCES app_users(user_id),
  version        integer NOT NULL DEFAULT 1,
  -- Coherencia: contraseña <=> tiene hash; sso <=> sin hash.
  CONSTRAINT app_users_auth_source_hash_chk CHECK (
    (auth_source = 'password' AND password_hash IS NOT NULL)
    OR (auth_source = 'sso' AND password_hash IS NULL)
  )
);
-- Una BD anterior ya tiene la tabla sin estas columnas (CREATE TABLE IF NOT EXISTS no las agrega)
-- y el INSERT del usuario 'system' (sección 17) usa auth_source: mismo cambio que scripts/add-sso-auth-source.sql.
ALTER TABLE app_users ADD COLUMN IF NOT EXISTS auth_source varchar(16) NOT NULL DEFAULT 'password';
ALTER TABLE app_users ADD COLUMN IF NOT EXISTS welcome_seen boolean NOT NULL DEFAULT true;
ALTER TABLE app_users ALTER COLUMN password_hash DROP NOT NULL;
DO $$
BEGIN
  IF NOT EXISTS (SELECT 1 FROM pg_constraint
                 WHERE conname = 'app_users_auth_source_hash_chk' AND conrelid = 'app_users'::regclass) THEN
    ALTER TABLE app_users ADD CONSTRAINT app_users_auth_source_hash_chk CHECK (
      (auth_source = 'password' AND password_hash IS NOT NULL)
      OR (auth_source = 'sso' AND password_hash IS NULL)
    );
  END IF;
END $$;

-- Permisos delegados (scripts/add-user-permission-grants.sql): ya no se conceden; las vigentes se dan de baja lógica;
-- se conserva mientras la API la lea.
CREATE TABLE IF NOT EXISTS user_permission_grants (
  user_permission_grant_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  user_id        bigint NOT NULL REFERENCES app_users(user_id),
  permission_id  bigint NOT NULL REFERENCES permissions(permission_id),
  expires_at     timestamptz,
  notes          varchar(300),
  created_at     timestamptz NOT NULL DEFAULT now(), created_by bigint REFERENCES app_users(user_id),
  updated_at     timestamptz NOT NULL DEFAULT now(), updated_by bigint REFERENCES app_users(user_id),
  is_deleted     boolean NOT NULL DEFAULT false, deleted_at timestamptz, deleted_by bigint REFERENCES app_users(user_id),
  version        integer NOT NULL DEFAULT 1
);
CREATE UNIQUE INDEX IF NOT EXISTS ux_user_permission_grants_active
  ON user_permission_grants (user_id, permission_id) WHERE NOT is_deleted;

-- ============================================================
-- 2. CATALOGOS (mismo patrón: code, name, auditoría completa)
-- El admin agrega valores nuevos aquí sin tocar el esquema.
-- ============================================================

CREATE TABLE IF NOT EXISTS asset_types (
  asset_type_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  code varchar(40) NOT NULL UNIQUE, name varchar(120) NOT NULL, description text,
  created_at timestamptz NOT NULL DEFAULT now(), created_by bigint REFERENCES app_users(user_id),
  updated_at timestamptz NOT NULL DEFAULT now(), updated_by bigint REFERENCES app_users(user_id),
  is_deleted boolean NOT NULL DEFAULT false, deleted_at timestamptz, deleted_by bigint REFERENCES app_users(user_id),
  version integer NOT NULL DEFAULT 1
);

CREATE TABLE IF NOT EXISTS asset_statuses (
  asset_status_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  code varchar(40) NOT NULL UNIQUE, name varchar(120) NOT NULL, description text,
  created_at timestamptz NOT NULL DEFAULT now(), created_by bigint REFERENCES app_users(user_id),
  updated_at timestamptz NOT NULL DEFAULT now(), updated_by bigint REFERENCES app_users(user_id),
  is_deleted boolean NOT NULL DEFAULT false, deleted_at timestamptz, deleted_by bigint REFERENCES app_users(user_id),
  version integer NOT NULL DEFAULT 1
);

CREATE TABLE IF NOT EXISTS location_types (
  location_type_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  code varchar(40) NOT NULL UNIQUE, name varchar(120) NOT NULL, description text,
  created_at timestamptz NOT NULL DEFAULT now(), created_by bigint REFERENCES app_users(user_id),
  updated_at timestamptz NOT NULL DEFAULT now(), updated_by bigint REFERENCES app_users(user_id),
  is_deleted boolean NOT NULL DEFAULT false, deleted_at timestamptz, deleted_by bigint REFERENCES app_users(user_id),
  version integer NOT NULL DEFAULT 1
);

CREATE TABLE IF NOT EXISTS component_types (
  component_type_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  code varchar(40) NOT NULL UNIQUE, name varchar(120) NOT NULL, description text,
  created_at timestamptz NOT NULL DEFAULT now(), created_by bigint REFERENCES app_users(user_id),
  updated_at timestamptz NOT NULL DEFAULT now(), updated_by bigint REFERENCES app_users(user_id),
  is_deleted boolean NOT NULL DEFAULT false, deleted_at timestamptz, deleted_by bigint REFERENCES app_users(user_id),
  version integer NOT NULL DEFAULT 1
);

CREATE TABLE IF NOT EXISTS incident_types (
  incident_type_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  code varchar(40) NOT NULL UNIQUE, name varchar(120) NOT NULL, description text,
  created_at timestamptz NOT NULL DEFAULT now(), created_by bigint REFERENCES app_users(user_id),
  updated_at timestamptz NOT NULL DEFAULT now(), updated_by bigint REFERENCES app_users(user_id),
  is_deleted boolean NOT NULL DEFAULT false, deleted_at timestamptz, deleted_by bigint REFERENCES app_users(user_id),
  version integer NOT NULL DEFAULT 1
);

CREATE TABLE IF NOT EXISTS incident_priorities (
  incident_priority_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  code varchar(40) NOT NULL UNIQUE, name varchar(120) NOT NULL, description text,
  created_at timestamptz NOT NULL DEFAULT now(), created_by bigint REFERENCES app_users(user_id),
  updated_at timestamptz NOT NULL DEFAULT now(), updated_by bigint REFERENCES app_users(user_id),
  is_deleted boolean NOT NULL DEFAULT false, deleted_at timestamptz, deleted_by bigint REFERENCES app_users(user_id),
  version integer NOT NULL DEFAULT 1
);

CREATE TABLE IF NOT EXISTS incident_statuses (
  incident_status_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  code varchar(40) NOT NULL UNIQUE, name varchar(120) NOT NULL, description text,
  created_at timestamptz NOT NULL DEFAULT now(), created_by bigint REFERENCES app_users(user_id),
  updated_at timestamptz NOT NULL DEFAULT now(), updated_by bigint REFERENCES app_users(user_id),
  is_deleted boolean NOT NULL DEFAULT false, deleted_at timestamptz, deleted_by bigint REFERENCES app_users(user_id),
  version integer NOT NULL DEFAULT 1
);

CREATE TABLE IF NOT EXISTS maintenance_types (
  maintenance_type_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  code varchar(40) NOT NULL UNIQUE, name varchar(120) NOT NULL, description text,
  created_at timestamptz NOT NULL DEFAULT now(), created_by bigint REFERENCES app_users(user_id),
  updated_at timestamptz NOT NULL DEFAULT now(), updated_by bigint REFERENCES app_users(user_id),
  is_deleted boolean NOT NULL DEFAULT false, deleted_at timestamptz, deleted_by bigint REFERENCES app_users(user_id),
  version integer NOT NULL DEFAULT 1
);

CREATE TABLE IF NOT EXISTS relation_types (
  relation_type_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  code varchar(40) NOT NULL UNIQUE, name varchar(120) NOT NULL, description text,
  created_at timestamptz NOT NULL DEFAULT now(), created_by bigint REFERENCES app_users(user_id),
  updated_at timestamptz NOT NULL DEFAULT now(), updated_by bigint REFERENCES app_users(user_id),
  is_deleted boolean NOT NULL DEFAULT false, deleted_at timestamptz, deleted_by bigint REFERENCES app_users(user_id),
  version integer NOT NULL DEFAULT 1
);

CREATE TABLE IF NOT EXISTS assignment_types (
  assignment_type_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  code varchar(40) NOT NULL UNIQUE, name varchar(120) NOT NULL, description text,
  created_at timestamptz NOT NULL DEFAULT now(), created_by bigint REFERENCES app_users(user_id),
  updated_at timestamptz NOT NULL DEFAULT now(), updated_by bigint REFERENCES app_users(user_id),
  is_deleted boolean NOT NULL DEFAULT false, deleted_at timestamptz, deleted_by bigint REFERENCES app_users(user_id),
  version integer NOT NULL DEFAULT 1
);

CREATE TABLE IF NOT EXISTS movement_reasons (
  movement_reason_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  code varchar(40) NOT NULL UNIQUE, name varchar(120) NOT NULL, description text,
  created_at timestamptz NOT NULL DEFAULT now(), created_by bigint REFERENCES app_users(user_id),
  updated_at timestamptz NOT NULL DEFAULT now(), updated_by bigint REFERENCES app_users(user_id),
  is_deleted boolean NOT NULL DEFAULT false, deleted_at timestamptz, deleted_by bigint REFERENCES app_users(user_id),
  version integer NOT NULL DEFAULT 1
);

CREATE TABLE IF NOT EXISTS disposal_reasons (
  disposal_reason_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  code varchar(40) NOT NULL UNIQUE, name varchar(120) NOT NULL, description text,
  created_at timestamptz NOT NULL DEFAULT now(), created_by bigint REFERENCES app_users(user_id),
  updated_at timestamptz NOT NULL DEFAULT now(), updated_by bigint REFERENCES app_users(user_id),
  is_deleted boolean NOT NULL DEFAULT false, deleted_at timestamptz, deleted_by bigint REFERENCES app_users(user_id),
  version integer NOT NULL DEFAULT 1
);

CREATE TABLE IF NOT EXISTS software_types (
  software_type_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  code varchar(40) NOT NULL UNIQUE, name varchar(120) NOT NULL, description text,
  created_at timestamptz NOT NULL DEFAULT now(), created_by bigint REFERENCES app_users(user_id),
  updated_at timestamptz NOT NULL DEFAULT now(), updated_by bigint REFERENCES app_users(user_id),
  is_deleted boolean NOT NULL DEFAULT false, deleted_at timestamptz, deleted_by bigint REFERENCES app_users(user_id),
  version integer NOT NULL DEFAULT 1
);

-- FIX 4: license_type deja de ser varchar libre; ahora es catálogo real.
CREATE TABLE IF NOT EXISTS license_types (
  license_type_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  code varchar(40) NOT NULL UNIQUE, name varchar(120) NOT NULL, description text,
  created_at timestamptz NOT NULL DEFAULT now(), created_by bigint REFERENCES app_users(user_id),
  updated_at timestamptz NOT NULL DEFAULT now(), updated_by bigint REFERENCES app_users(user_id),
  is_deleted boolean NOT NULL DEFAULT false, deleted_at timestamptz, deleted_by bigint REFERENCES app_users(user_id),
  version integer NOT NULL DEFAULT 1
);

-- ============================================================
-- 3. DATOS MAESTROS: FABRICANTES, MODELOS, UBICACIONES
-- ============================================================

CREATE TABLE IF NOT EXISTS manufacturers (
  manufacturer_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  name           varchar(150) NOT NULL UNIQUE,
  created_at     timestamptz NOT NULL DEFAULT now(), created_by bigint REFERENCES app_users(user_id),
  updated_at     timestamptz NOT NULL DEFAULT now(), updated_by bigint REFERENCES app_users(user_id),
  is_deleted     boolean NOT NULL DEFAULT false, deleted_at timestamptz, deleted_by bigint REFERENCES app_users(user_id),
  version        integer NOT NULL DEFAULT 1
);

CREATE TABLE IF NOT EXISTS models (
  model_id        bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  manufacturer_id bigint REFERENCES manufacturers(manufacturer_id),
  asset_type_id   bigint NOT NULL REFERENCES asset_types(asset_type_id),
  model_name      varchar(150) NOT NULL,
  created_at      timestamptz NOT NULL DEFAULT now(), created_by bigint REFERENCES app_users(user_id),
  updated_at      timestamptz NOT NULL DEFAULT now(), updated_by bigint REFERENCES app_users(user_id),
  is_deleted      boolean NOT NULL DEFAULT false, deleted_at timestamptz, deleted_by bigint REFERENCES app_users(user_id),
  version         integer NOT NULL DEFAULT 1,
  -- 3FN: el modelo define tipo y fabricante del equipo; "Genérico" = modelo desconocido (scripts/normalize-3nf.sql).
  CONSTRAINT uq_models_identity UNIQUE NULLS NOT DISTINCT (manufacturer_id, asset_type_id, model_name)
);

-- Jerarquía: Edificio -> Planta -> Área/Lab/Oficina -> Rack/Sububicación
CREATE TABLE IF NOT EXISTS locations (
  location_id       bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  code              varchar(40) NOT NULL UNIQUE,
  name              varchar(150) NOT NULL,
  location_type_id  bigint NOT NULL REFERENCES location_types(location_type_id),
  parent_location_id bigint REFERENCES locations(location_id),
  created_at        timestamptz NOT NULL DEFAULT now(), created_by bigint REFERENCES app_users(user_id),
  updated_at        timestamptz NOT NULL DEFAULT now(), updated_by bigint REFERENCES app_users(user_id),
  is_deleted        boolean NOT NULL DEFAULT false, deleted_at timestamptz, deleted_by bigint REFERENCES app_users(user_id),
  version           integer NOT NULL DEFAULT 1,
  CHECK (parent_location_id IS NULL OR parent_location_id <> location_id)
);

-- Configuración clave/valor específica de un edificio (pisos, capacidad, etc.)
CREATE TABLE IF NOT EXISTS building_settings (
  building_setting_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  location_id          bigint NOT NULL REFERENCES locations(location_id),
  setting_key           varchar(100) NOT NULL,
  setting_value          text,
  created_at            timestamptz NOT NULL DEFAULT now(), created_by bigint REFERENCES app_users(user_id),
  updated_at            timestamptz NOT NULL DEFAULT now(), updated_by bigint REFERENCES app_users(user_id),
  is_deleted            boolean NOT NULL DEFAULT false, deleted_at timestamptz, deleted_by bigint REFERENCES app_users(user_id),
  version               integer NOT NULL DEFAULT 1,
  UNIQUE (location_id, setting_key)
);

-- ============================================================
-- 4. ACTIVOS (identidad administrativa central)
-- ============================================================

CREATE TABLE IF NOT EXISTS assets (
  asset_id            bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  inventory_code      varchar(40) NOT NULL UNIQUE,
  asset_status_id     bigint NOT NULL REFERENCES asset_statuses(asset_status_id),
  -- Tipo y fabricante salen del modelo (3FN).
  model_id            bigint NOT NULL REFERENCES models(model_id),
  current_location_id bigint REFERENCES locations(location_id),
  serial_number       varchar(150),
  hostname            varchar(150),
  notes               text,
  created_at          timestamptz NOT NULL DEFAULT now(),
  created_by          bigint REFERENCES app_users(user_id),
  updated_at          timestamptz NOT NULL DEFAULT now(),
  updated_by          bigint REFERENCES app_users(user_id),
  is_deleted          boolean NOT NULL DEFAULT false,
  deleted_at          timestamptz,
  deleted_by          bigint REFERENCES app_users(user_id),
  version             integer NOT NULL DEFAULT 1
);

COMMENT ON TABLE assets IS
'Identidad administrativa de cada equipo físico inventariable. No se elimina físicamente.';
COMMENT ON COLUMN assets.inventory_code IS
'Código de inventario estable e independiente de la ubicación (ej. TEC-PC-0001).';
COMMENT ON COLUMN assets.current_location_id IS
'Ubicación actual para consulta rápida; los cambios históricos están en asset_movements.';

CREATE TABLE IF NOT EXISTS asset_specifications (
  asset_specification_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  asset_id              bigint NOT NULL REFERENCES assets(asset_id),
  specification_key     varchar(100) NOT NULL,
  specification_value   text,
  unit                  varchar(30),
  created_at             timestamptz NOT NULL DEFAULT now(), created_by bigint REFERENCES app_users(user_id),
  updated_at             timestamptz NOT NULL DEFAULT now(), updated_by bigint REFERENCES app_users(user_id),
  is_deleted             boolean NOT NULL DEFAULT false, deleted_at timestamptz, deleted_by bigint REFERENCES app_users(user_id),
  version                integer NOT NULL DEFAULT 1,
  UNIQUE(asset_id, specification_key)
);

-- ============================================================
-- 5. COMPONENTES, SISTEMA OPERATIVO, RED
-- ============================================================

CREATE TABLE IF NOT EXISTS asset_components (
  asset_component_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  asset_id            bigint NOT NULL REFERENCES assets(asset_id),
  component_type_id   bigint NOT NULL REFERENCES component_types(component_type_id),
  description          varchar(250),
  serial_number        varchar(150),
  installed_at         timestamptz NOT NULL DEFAULT now(),
  removed_at           timestamptz,
  created_at           timestamptz NOT NULL DEFAULT now(), created_by bigint REFERENCES app_users(user_id),
  updated_at           timestamptz NOT NULL DEFAULT now(), updated_by bigint REFERENCES app_users(user_id),
  is_deleted           boolean NOT NULL DEFAULT false, deleted_at timestamptz, deleted_by bigint REFERENCES app_users(user_id),
  version              integer NOT NULL DEFAULT 1
);
COMMENT ON TABLE asset_components IS
'Componentes internos de un activo; conserva instalación y retiro para historial.';

CREATE TABLE IF NOT EXISTS asset_os_history (
  asset_os_history_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  asset_id             bigint NOT NULL REFERENCES assets(asset_id),
  os_name              varchar(120) NOT NULL,
  os_version           varchar(60),
  installed_at         timestamptz NOT NULL DEFAULT now(),
  is_current           boolean NOT NULL DEFAULT true,
  created_at           timestamptz NOT NULL DEFAULT now(), created_by bigint REFERENCES app_users(user_id),
  updated_at           timestamptz NOT NULL DEFAULT now(), updated_by bigint REFERENCES app_users(user_id),
  is_deleted           boolean NOT NULL DEFAULT false, deleted_at timestamptz, deleted_by bigint REFERENCES app_users(user_id),
  version              integer NOT NULL DEFAULT 1
);
COMMENT ON TABLE asset_os_history IS
'Historial de sistemas operativos instalados por activo.';

CREATE TABLE IF NOT EXISTS software (
  software_id      bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  software_type_id bigint REFERENCES software_types(software_type_id),
  name             varchar(150) NOT NULL,
  vendor           varchar(150),
  created_at       timestamptz NOT NULL DEFAULT now(), created_by bigint REFERENCES app_users(user_id),
  updated_at       timestamptz NOT NULL DEFAULT now(), updated_by bigint REFERENCES app_users(user_id),
  is_deleted       boolean NOT NULL DEFAULT false, deleted_at timestamptz, deleted_by bigint REFERENCES app_users(user_id),
  version          integer NOT NULL DEFAULT 1,
  UNIQUE (name, vendor)
);

CREATE TABLE IF NOT EXISTS asset_software (
  asset_software_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  asset_id           bigint NOT NULL REFERENCES assets(asset_id),
  software_id        bigint NOT NULL REFERENCES software(software_id),
  version_installed  varchar(60),
  installed_at       timestamptz NOT NULL DEFAULT now(),
  is_current         boolean NOT NULL DEFAULT true,
  created_at         timestamptz NOT NULL DEFAULT now(), created_by bigint REFERENCES app_users(user_id),
  updated_at         timestamptz NOT NULL DEFAULT now(), updated_by bigint REFERENCES app_users(user_id),
  is_deleted         boolean NOT NULL DEFAULT false, deleted_at timestamptz, deleted_by bigint REFERENCES app_users(user_id),
  version            integer NOT NULL DEFAULT 1
);
COMMENT ON TABLE asset_software IS
'Historial de software instalado por activo.';

-- FIX 2: network_interfaces queda protegida por el trigger dinámico
-- de soft delete (sección 19) porque ya tiene is_deleted desde su creación.
CREATE TABLE IF NOT EXISTS network_interfaces (
  network_interface_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  asset_id              bigint NOT NULL REFERENCES assets(asset_id),
  interface_name         varchar(60),
  mac_address            macaddr,
  ip_address             inet,
  created_at             timestamptz NOT NULL DEFAULT now(), created_by bigint REFERENCES app_users(user_id),
  updated_at             timestamptz NOT NULL DEFAULT now(), updated_by bigint REFERENCES app_users(user_id),
  is_deleted             boolean NOT NULL DEFAULT false, deleted_at timestamptz, deleted_by bigint REFERENCES app_users(user_id),
  version                integer NOT NULL DEFAULT 1
);

-- ============================================================
-- 6. SERVICIOS
-- ============================================================

CREATE TABLE IF NOT EXISTS services (
  service_id   bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  name         varchar(150) NOT NULL UNIQUE,
  description  text,
  created_at   timestamptz NOT NULL DEFAULT now(), created_by bigint REFERENCES app_users(user_id),
  updated_at   timestamptz NOT NULL DEFAULT now(), updated_by bigint REFERENCES app_users(user_id),
  is_deleted   boolean NOT NULL DEFAULT false, deleted_at timestamptz, deleted_by bigint REFERENCES app_users(user_id),
  version      integer NOT NULL DEFAULT 1
);

CREATE TABLE IF NOT EXISTS asset_services (
  asset_service_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  asset_id          bigint NOT NULL REFERENCES assets(asset_id),
  service_id        bigint NOT NULL REFERENCES services(service_id),
  created_at        timestamptz NOT NULL DEFAULT now(), created_by bigint REFERENCES app_users(user_id),
  updated_at        timestamptz NOT NULL DEFAULT now(), updated_by bigint REFERENCES app_users(user_id),
  is_deleted        boolean NOT NULL DEFAULT false, deleted_at timestamptz, deleted_by bigint REFERENCES app_users(user_id),
  version           integer NOT NULL DEFAULT 1,
  UNIQUE (asset_id, service_id)
);

-- ============================================================
-- 7. PROVEEDORES, ADQUISICIONES, GARANTÍAS, LICENCIAS
-- ============================================================

CREATE TABLE IF NOT EXISTS suppliers (
  supplier_id    bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  name           varchar(180) NOT NULL UNIQUE,
  tax_id         varchar(30),
  contact_name   varchar(150),
  email          varchar(254),
  phone          varchar(50),
  address        text,
  notes          text,
  created_at     timestamptz NOT NULL DEFAULT now(), created_by bigint REFERENCES app_users(user_id),
  updated_at     timestamptz NOT NULL DEFAULT now(), updated_by bigint REFERENCES app_users(user_id),
  is_deleted     boolean NOT NULL DEFAULT false, deleted_at timestamptz, deleted_by bigint REFERENCES app_users(user_id),
  version        integer NOT NULL DEFAULT 1
);

CREATE TABLE IF NOT EXISTS acquisitions (
  acquisition_id  bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  supplier_id     bigint REFERENCES suppliers(supplier_id),
  purchase_order  varchar(100),
  invoice_number  varchar(100),
  acquired_at     date,
  subtotal        numeric(14,2) CHECK(subtotal IS NULL OR subtotal >= 0),
  tax_amount      numeric(14,2) CHECK(tax_amount IS NULL OR tax_amount >= 0),
  currency_code   char(3) NOT NULL DEFAULT 'MXN',
  notes           text,
  created_at      timestamptz NOT NULL DEFAULT now(), created_by bigint REFERENCES app_users(user_id),
  updated_at      timestamptz NOT NULL DEFAULT now(), updated_by bigint REFERENCES app_users(user_id),
  is_deleted      boolean NOT NULL DEFAULT false, deleted_at timestamptz, deleted_by bigint REFERENCES app_users(user_id),
  version         integer NOT NULL DEFAULT 1
);

CREATE TABLE IF NOT EXISTS acquisition_assets (
  acquisition_id bigint NOT NULL REFERENCES acquisitions(acquisition_id),
  asset_id       bigint NOT NULL REFERENCES assets(asset_id),
  unit_cost      numeric(14,2) CHECK(unit_cost IS NULL OR unit_cost >= 0),
  PRIMARY KEY(acquisition_id, asset_id)
);

CREATE TABLE IF NOT EXISTS asset_warranties (
  warranty_id      bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  asset_id         bigint NOT NULL REFERENCES assets(asset_id),
  supplier_id      bigint REFERENCES suppliers(supplier_id),
  warranty_number  varchar(100),
  starts_on        date,
  ends_on          date,
  coverage         text,
  terms            text,
  created_at       timestamptz NOT NULL DEFAULT now(), created_by bigint REFERENCES app_users(user_id),
  updated_at       timestamptz NOT NULL DEFAULT now(), updated_by bigint REFERENCES app_users(user_id),
  is_deleted       boolean NOT NULL DEFAULT false, deleted_at timestamptz, deleted_by bigint REFERENCES app_users(user_id),
  version          integer NOT NULL DEFAULT 1,
  CHECK(ends_on IS NULL OR starts_on IS NULL OR ends_on >= starts_on)
);

-- FIX 4: license_type_id reemplaza al varchar libre original.
CREATE TABLE IF NOT EXISTS software_licenses (
  license_id          bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  software_id         bigint NOT NULL REFERENCES software(software_id),
  license_type_id     bigint NOT NULL REFERENCES license_types(license_type_id),
  license_key         text,
  quantity_purchased  integer CHECK(quantity_purchased IS NULL OR quantity_purchased >= 0),
  valid_from          date,
  valid_until         date,
  supplier_id         bigint REFERENCES suppliers(supplier_id),
  notes               text,
  created_at          timestamptz NOT NULL DEFAULT now(), created_by bigint REFERENCES app_users(user_id),
  updated_at          timestamptz NOT NULL DEFAULT now(), updated_by bigint REFERENCES app_users(user_id),
  is_deleted          boolean NOT NULL DEFAULT false, deleted_at timestamptz, deleted_by bigint REFERENCES app_users(user_id),
  version             integer NOT NULL DEFAULT 1
);

-- FIX 3: se agregan updated_at / updated_by / version para saber
-- quién y cuándo cerró o modificó una asignación de licencia.
CREATE TABLE IF NOT EXISTS software_license_assignments (
  license_assignment_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  license_id             bigint NOT NULL REFERENCES software_licenses(license_id),
  -- Exactamente uno: un equipo o una persona (scripts/add-license-user-assignments.sql).
  asset_id               bigint REFERENCES assets(asset_id),
  user_id                bigint REFERENCES app_users(user_id),
  assigned_at             timestamptz NOT NULL DEFAULT now(),
  ended_at                timestamptz,
  created_by              bigint REFERENCES app_users(user_id),
  updated_at              timestamptz NOT NULL DEFAULT now(),
  updated_by              bigint REFERENCES app_users(user_id),
  version                 integer NOT NULL DEFAULT 1,
  CHECK(ended_at IS NULL OR ended_at >= assigned_at),
  CONSTRAINT ck_license_assignment_target CHECK (num_nonnulls(asset_id, user_id) = 1)
);
CREATE INDEX IF NOT EXISTS ix_license_assignments_user
  ON software_license_assignments(user_id) WHERE user_id IS NOT NULL;

-- ============================================================
-- 8. INCIDENTES Y MANTENIMIENTO
-- ============================================================

CREATE TABLE IF NOT EXISTS incidents (
  incident_id           bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  asset_id               bigint NOT NULL REFERENCES assets(asset_id),
  incident_type_id       bigint NOT NULL REFERENCES incident_types(incident_type_id),
  incident_priority_id   bigint NOT NULL REFERENCES incident_priorities(incident_priority_id),
  incident_status_id     bigint NOT NULL REFERENCES incident_statuses(incident_status_id),
  reported_by             bigint NOT NULL REFERENCES app_users(user_id),
  assigned_to             bigint REFERENCES app_users(user_id),
  title                   varchar(200) NOT NULL,
  description             text,
  diagnosis               text,
  solution                text,
  reported_at             timestamptz NOT NULL DEFAULT now(),
  resolved_at             timestamptz,
  created_at              timestamptz NOT NULL DEFAULT now(),
  created_by              bigint REFERENCES app_users(user_id),
  updated_by              bigint REFERENCES app_users(user_id),
  is_deleted              boolean NOT NULL DEFAULT false,
  deleted_at              timestamptz,
  deleted_by              bigint REFERENCES app_users(user_id),
  version                 integer NOT NULL DEFAULT 1,
  updated_at              timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE IF NOT EXISTS maintenance_records (
  maintenance_record_id  bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  asset_id                bigint NOT NULL REFERENCES assets(asset_id),
  maintenance_type_id     bigint NOT NULL REFERENCES maintenance_types(maintenance_type_id),
  performed_by             bigint REFERENCES app_users(user_id),
  scheduled_at             timestamptz,
  performed_at             timestamptz,
  next_maintenance_at      timestamptz,
  description              text,
  parts_used               text,
  -- scripts/add-maintenance-fields.sql
  incident_id              bigint REFERENCES incidents(incident_id),
  cost                     numeric(12,2) CHECK (cost IS NULL OR cost >= 0),
  created_at               timestamptz NOT NULL DEFAULT now(),
  created_by               bigint REFERENCES app_users(user_id),
  updated_at               timestamptz NOT NULL DEFAULT now(),
  updated_by               bigint REFERENCES app_users(user_id),
  is_deleted               boolean NOT NULL DEFAULT false,
  deleted_at               timestamptz,
  deleted_by               bigint REFERENCES app_users(user_id),
  version                  integer NOT NULL DEFAULT 1
);

-- ============================================================
-- 9. RELACIONES / ASIGNACIONES / MOVIMIENTOS (históricas)
-- No llevan soft delete: no se "corrige" borrando el pasado.
-- ============================================================

CREATE TABLE IF NOT EXISTS asset_relations (
  asset_relation_id  bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  primary_asset_id    bigint NOT NULL REFERENCES assets(asset_id),
  related_asset_id     bigint NOT NULL REFERENCES assets(asset_id),
  relation_type_id      bigint NOT NULL REFERENCES relation_types(relation_type_id),
  created_at             timestamptz NOT NULL DEFAULT now(),
  created_by             bigint REFERENCES app_users(user_id),
  updated_at             timestamptz NOT NULL DEFAULT now(),
  updated_by             bigint REFERENCES app_users(user_id),
  version                integer NOT NULL DEFAULT 1,
  CHECK (primary_asset_id <> related_asset_id)
);

CREATE TABLE IF NOT EXISTS asset_assignments (
  asset_assignment_id  bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  asset_id              bigint NOT NULL REFERENCES assets(asset_id),
  assigned_to            bigint NOT NULL REFERENCES app_users(user_id),
  assignment_type_id     bigint NOT NULL REFERENCES assignment_types(assignment_type_id),
  location_id            bigint REFERENCES locations(location_id),
  assigned_at             timestamptz NOT NULL DEFAULT now(),
  returned_at             timestamptz,
  notes                   text,
  created_at              timestamptz NOT NULL DEFAULT now(),
  created_by              bigint REFERENCES app_users(user_id),
  updated_at              timestamptz NOT NULL DEFAULT now(),
  updated_by              bigint REFERENCES app_users(user_id),
  version                 integer NOT NULL DEFAULT 1
);

CREATE TABLE IF NOT EXISTS asset_movements (
  asset_movement_id  bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  asset_id            bigint NOT NULL REFERENCES assets(asset_id),
  from_location_id     bigint REFERENCES locations(location_id),
  to_location_id        bigint NOT NULL REFERENCES locations(location_id),
  movement_reason_id     bigint NOT NULL REFERENCES movement_reasons(movement_reason_id),
  moved_by                bigint NOT NULL REFERENCES app_users(user_id),
  moved_at                 timestamptz NOT NULL DEFAULT now(),
  notes                    text,
  created_at               timestamptz NOT NULL DEFAULT now(),
  created_by               bigint REFERENCES app_users(user_id),
  updated_at               timestamptz NOT NULL DEFAULT now(),
  updated_by               bigint REFERENCES app_users(user_id),
  version                  integer NOT NULL DEFAULT 1
);
COMMENT ON TABLE asset_movements IS
'Historial de movimientos. No debe borrarse para corregir ubicación.';

-- ============================================================
-- 10. BAJA FORMAL DE ACTIVOS
-- ============================================================

CREATE TABLE IF NOT EXISTS asset_disposals (
  asset_disposal_id   bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  asset_id              bigint NOT NULL UNIQUE REFERENCES assets(asset_id),
  disposal_reason_id     bigint NOT NULL REFERENCES disposal_reasons(disposal_reason_id),
  folio                   varchar(100) NOT NULL UNIQUE,
  dictamen                 text,
  disposed_at                date NOT NULL DEFAULT current_date,
  created_at                 timestamptz NOT NULL DEFAULT now(),
  created_by                 bigint REFERENCES app_users(user_id),
  updated_at                 timestamptz NOT NULL DEFAULT now(),
  updated_by                 bigint REFERENCES app_users(user_id),
  version                    integer NOT NULL DEFAULT 1
);
COMMENT ON TABLE asset_disposals IS
'Baja administrativa; el asset original permanece en assets.';

-- ============================================================
-- 11. INVENTARIO FÍSICO
-- ============================================================

CREATE TABLE IF NOT EXISTS inventory_sessions (
  inventory_session_id  bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  name                    varchar(150) NOT NULL,
  started_at               timestamptz NOT NULL DEFAULT now(),
  ended_at                 timestamptz,
  status                   varchar(20) NOT NULL DEFAULT 'abierta'
                             CHECK (status IN ('abierta','cerrada','cancelada')),
  -- scripts/add-inventory-counts.sql
  location_id              bigint REFERENCES locations(location_id),
  created_at               timestamptz NOT NULL DEFAULT now(),
  created_by               bigint REFERENCES app_users(user_id),
  updated_at               timestamptz NOT NULL DEFAULT now(),
  updated_by               bigint REFERENCES app_users(user_id),
  version                  integer NOT NULL DEFAULT 1
);

CREATE TABLE IF NOT EXISTS inventory_records (
  inventory_record_id  bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  inventory_session_id   bigint NOT NULL REFERENCES inventory_sessions(inventory_session_id),
  asset_id                 bigint NOT NULL REFERENCES assets(asset_id),
  found                     boolean NOT NULL DEFAULT false,
  location_found_id          bigint REFERENCES locations(location_id),
  notes                      text,
  -- scripts/add-inventory-counts.sql
  expected_location_id       bigint REFERENCES locations(location_id),
  checked_at                 timestamptz,
  checked_by                 bigint REFERENCES app_users(user_id),
  adjustment                 varchar(20) CHECK (adjustment IS NULL OR adjustment IN ('MOVIMIENTO','INCIDENTE','SIN_CAMBIO')),
  adjusted_at                timestamptz,
  adjusted_by                bigint REFERENCES app_users(user_id),
  incident_id                bigint REFERENCES incidents(incident_id),
  created_at                 timestamptz NOT NULL DEFAULT now(),
  created_by                 bigint REFERENCES app_users(user_id),
  updated_at                 timestamptz NOT NULL DEFAULT now(),
  updated_by                 bigint REFERENCES app_users(user_id),
  version                    integer NOT NULL DEFAULT 1,
  UNIQUE (inventory_session_id, asset_id)
);
COMMENT ON TABLE inventory_records IS
'Resultado de una verificación física contra la información de la BD.';

-- ============================================================
-- 12. AUDITORÍA CENTRAL (inmutable)
-- ============================================================

CREATE TABLE IF NOT EXISTS audit_log (
  audit_log_id  bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  table_name     varchar(120) NOT NULL,
  record_id       bigint NOT NULL,
  action           varchar(20) NOT NULL CHECK (action IN ('INSERT','UPDATE','DELETE')),
  old_data          jsonb,
  new_data          jsonb,
  performed_by       bigint REFERENCES app_users(user_id),
  performed_at        timestamptz NOT NULL DEFAULT now(),
  client_ip            inet
);
COMMENT ON TABLE audit_log IS
'Registro inmutable de auditoría. No debe modificarse ni eliminarse desde la aplicación.';

-- ============================================================
-- 13. UNICIDAD E ÍNDICES
-- ============================================================

CREATE UNIQUE INDEX IF NOT EXISTS ux_assets_serial_nonempty
ON assets (serial_number)
WHERE serial_number IS NOT NULL AND btrim(serial_number) <> '';

CREATE UNIQUE INDEX IF NOT EXISTS ux_current_asset_os_v2
ON asset_os_history(asset_id)
WHERE is_current AND NOT is_deleted;

CREATE UNIQUE INDEX IF NOT EXISTS ux_current_asset_software_v2
ON asset_software(asset_id, software_id)
WHERE is_current AND NOT is_deleted;

CREATE INDEX IF NOT EXISTS ix_assets_active_location ON assets(current_location_id) WHERE is_deleted = false;
CREATE INDEX IF NOT EXISTS ix_assets_active_model    ON assets(model_id)            WHERE is_deleted = false;
CREATE INDEX IF NOT EXISTS ix_locations_active_parent ON locations(parent_location_id) WHERE is_deleted = false;
CREATE INDEX IF NOT EXISTS ix_incidents_active_asset  ON incidents(asset_id)         WHERE is_deleted = false;
CREATE INDEX IF NOT EXISTS ix_maintenance_asset        ON maintenance_records(asset_id);
CREATE INDEX IF NOT EXISTS ix_movements_asset           ON asset_movements(asset_id);
CREATE INDEX IF NOT EXISTS ix_assignments_asset          ON asset_assignments(asset_id);
CREATE INDEX IF NOT EXISTS ix_components_asset            ON asset_components(asset_id);
CREATE INDEX IF NOT EXISTS ix_network_interfaces_asset      ON network_interfaces(asset_id);
CREATE INDEX IF NOT EXISTS ix_audit_log_table_record          ON audit_log(table_name, record_id);

-- ============================================================
-- 13b. NOTIFICACIONES (scripts/add-notifications.sql)
-- Fuente de verdad de los avisos por usuario. SignalR solo empuja
-- { unread } después del commit; el navegador consulta la API.
-- ============================================================
CREATE TABLE IF NOT EXISTS notifications (
  notification_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  user_id         bigint NOT NULL REFERENCES app_users(user_id),
  type            varchar(40) NOT NULL,
  title           varchar(160) NOT NULL,
  body            varchar(500),
  link            varchar(300),
  entity_type     varchar(40),
  entity_id       bigint,
  dedupe_key      varchar(120),
  read_at         timestamptz,
  created_at      timestamptz NOT NULL DEFAULT now(),
  created_by      bigint,
  updated_at      timestamptz NOT NULL DEFAULT now(),
  updated_by      bigint,
  is_active       boolean NOT NULL DEFAULT true,
  is_deleted      boolean NOT NULL DEFAULT false,
  deleted_at      timestamptz,
  deleted_by      bigint,
  version         integer NOT NULL DEFAULT 1
);
CREATE INDEX IF NOT EXISTS ix_notifications_user_read ON notifications(user_id, read_at);
CREATE UNIQUE INDEX IF NOT EXISTS ux_notifications_user_dedupe
  ON notifications(user_id, dedupe_key)
  WHERE dedupe_key IS NOT NULL AND NOT is_deleted;

-- ============================================================
-- 14. AUDITORÍA COMPLETA EN TODAS LAS TABLAS
-- Toda tabla del esquema (salvo audit_log, la bitácora inmutable) lleva:
--   created_at, created_by, updated_at, updated_by,
--   is_active, is_deleted, deleted_at, deleted_by, version.
-- ensure_audit_columns() agrega a cada tabla las que le falten (también a una
-- BD anterior y a las tablas que crean los scripts: scripts/add-audit-columns.sql),
-- rellena una sola vez los datos que ya existían y aplica a TODAS las tablas los
-- triggers touch_version (version + updated_at), prevent_invalid_soft_delete
-- (is_deleted <-> deleted_at/deleted_by/is_active) y, donde el autor sale de la
-- propia fila, fill_created_by. Se llama al final de este archivo; es idempotente.
-- ============================================================

-- created_by cuando la API no lo manda y el autor está en la propia fila
-- (TG_ARGV[0] = columna con el usuario: author_id, user_id).
CREATE OR REPLACE FUNCTION fill_created_by()
RETURNS trigger
LANGUAGE plpgsql
AS $$
BEGIN
  IF NEW.created_by IS NULL THEN
    NEW.created_by := (to_jsonb(NEW) ->> TG_ARGV[0])::bigint;
  END IF;
  RETURN NEW;
END;
$$;

-- acquisition_assets: quien registra la compra registra sus renglones.
CREATE OR REPLACE FUNCTION fill_created_by_from_acquisition()
RETURNS trigger
LANGUAGE plpgsql
AS $$
BEGIN
  IF NEW.created_by IS NULL THEN
    SELECT a.created_by INTO NEW.created_by
    FROM inventario.acquisitions a WHERE a.acquisition_id = NEW.acquisition_id;
  END IF;
  RETURN NEW;
END;
$$;

CREATE OR REPLACE FUNCTION ensure_audit_columns()
RETURNS void
LANGUAGE plpgsql
AS $$
DECLARE
  t text;
  missing text[];
BEGIN
  FOR t IN
    SELECT tb.table_name
    FROM information_schema.tables tb
    WHERE tb.table_schema = 'inventario' AND tb.table_type = 'BASE TABLE'
      AND tb.table_name <> 'audit_log'
    ORDER BY tb.table_name
  LOOP
    SELECT array_agg(c) INTO missing
    FROM unnest(ARRAY['created_at','created_by','updated_at','updated_by',
                      'is_active','is_deleted','deleted_at','deleted_by','version']) AS c
    WHERE NOT EXISTS (SELECT 1 FROM information_schema.columns ic
                      WHERE ic.table_schema = 'inventario' AND ic.table_name = t AND ic.column_name = c);

    IF missing IS NOT NULL THEN
      EXECUTE format('ALTER TABLE inventario.%I
        ADD COLUMN IF NOT EXISTS created_at timestamptz NOT NULL DEFAULT now(),
        ADD COLUMN IF NOT EXISTS created_by bigint REFERENCES inventario.app_users(user_id),
        ADD COLUMN IF NOT EXISTS updated_at timestamptz NOT NULL DEFAULT now(),
        ADD COLUMN IF NOT EXISTS updated_by bigint REFERENCES inventario.app_users(user_id),
        ADD COLUMN IF NOT EXISTS is_active  boolean NOT NULL DEFAULT true,
        ADD COLUMN IF NOT EXISTS is_deleted boolean NOT NULL DEFAULT false,
        ADD COLUMN IF NOT EXISTS deleted_at timestamptz,
        ADD COLUMN IF NOT EXISTS deleted_by bigint REFERENCES inventario.app_users(user_id),
        ADD COLUMN IF NOT EXISTS version    integer NOT NULL DEFAULT 1', t);

      -- Relleno de lo que ya existía, solo la vez que la columna se agrega y sin
      -- disparar touch_version (no cambia version ni updated_at de nadie).
      EXECUTE format('ALTER TABLE inventario.%I DISABLE TRIGGER USER', t);

      IF 'created_at' = ANY(missing) THEN
        CASE t
          WHEN 'software_license_assignments' THEN UPDATE inventario.software_license_assignments SET created_at = assigned_at;
          WHEN 'user_external_logins' THEN UPDATE inventario.user_external_logins SET created_at = linked_at;
          WHEN 'acquisition_assets' THEN
            UPDATE inventario.acquisition_assets aa SET created_at = a.created_at
            FROM inventario.acquisitions a WHERE a.acquisition_id = aa.acquisition_id;
          ELSE NULL;
        END CASE;
      END IF;

      IF 'created_by' = ANY(missing) THEN
        CASE t
          WHEN 'ticket_comments' THEN UPDATE inventario.ticket_comments SET created_by = author_id;
          WHEN 'refresh_tokens' THEN UPDATE inventario.refresh_tokens SET created_by = user_id;
          WHEN 'cli_auth_codes' THEN UPDATE inventario.cli_auth_codes SET created_by = user_id;
          WHEN 'user_external_logins' THEN UPDATE inventario.user_external_logins SET created_by = user_id;
          WHEN 'acquisition_assets' THEN
            UPDATE inventario.acquisition_assets aa SET created_by = a.created_by
            FROM inventario.acquisitions a WHERE a.acquisition_id = aa.acquisition_id;
          ELSE NULL;
        END CASE;
      END IF;

      -- Sin historial de cambios previo: la última modificación conocida es la creación.
      IF 'updated_at' = ANY(missing) THEN
        EXECUTE format('UPDATE inventario.%I SET updated_at = created_at', t);
      END IF;

      -- Lo ya borrado lógicamente nace inactivo.
      IF 'is_active' = ANY(missing) THEN
        EXECUTE format('UPDATE inventario.%I SET is_active = false WHERE is_deleted', t);
      END IF;

      EXECUTE format('ALTER TABLE inventario.%I ENABLE TRIGGER USER', t);
    END IF;

    EXECUTE format('DROP TRIGGER IF EXISTS trg_%I_version ON inventario.%I', t, t);
    EXECUTE format('CREATE TRIGGER trg_%I_version BEFORE UPDATE ON inventario.%I
                    FOR EACH ROW EXECUTE FUNCTION inventario.touch_version()', t, t);
    EXECUTE format('DROP TRIGGER IF EXISTS trg_%I_soft_delete ON inventario.%I', t, t);
    EXECUTE format('CREATE TRIGGER trg_%I_soft_delete BEFORE UPDATE ON inventario.%I
                    FOR EACH ROW EXECUTE FUNCTION inventario.prevent_invalid_soft_delete()', t, t);
  END LOOP;

  -- Autor en la propia fila: el comentario lo crea su autor; la sesión, el código de la
  -- CLI y el vínculo con LoginControl, el usuario que entra.
  DROP TRIGGER IF EXISTS trg_ticket_comments_created_by ON inventario.ticket_comments;
  CREATE TRIGGER trg_ticket_comments_created_by BEFORE INSERT ON inventario.ticket_comments
    FOR EACH ROW EXECUTE FUNCTION inventario.fill_created_by('author_id');
  DROP TRIGGER IF EXISTS trg_refresh_tokens_created_by ON inventario.refresh_tokens;
  CREATE TRIGGER trg_refresh_tokens_created_by BEFORE INSERT ON inventario.refresh_tokens
    FOR EACH ROW EXECUTE FUNCTION inventario.fill_created_by('user_id');
  DROP TRIGGER IF EXISTS trg_cli_auth_codes_created_by ON inventario.cli_auth_codes;
  CREATE TRIGGER trg_cli_auth_codes_created_by BEFORE INSERT ON inventario.cli_auth_codes
    FOR EACH ROW EXECUTE FUNCTION inventario.fill_created_by('user_id');
  DROP TRIGGER IF EXISTS trg_user_external_logins_created_by ON inventario.user_external_logins;
  CREATE TRIGGER trg_user_external_logins_created_by BEFORE INSERT ON inventario.user_external_logins
    FOR EACH ROW EXECUTE FUNCTION inventario.fill_created_by('user_id');
  DROP TRIGGER IF EXISTS trg_acquisition_assets_created_by ON inventario.acquisition_assets;
  CREATE TRIGGER trg_acquisition_assets_created_by BEFORE INSERT ON inventario.acquisition_assets
    FOR EACH ROW EXECUTE FUNCTION inventario.fill_created_by_from_acquisition();
END;
$$;

-- ============================================================
-- 16. VISTAS OPERATIVAS
-- ============================================================

CREATE OR REPLACE VIEW v_asset_summary AS
SELECT
  a.asset_id, a.inventory_code,
  at.code AS asset_type, at.name AS asset_type_name,
  a.serial_number,
  mfr.name AS manufacturer, mdl.model_name,
  ast.code AS status, ast.name AS status_name,
  l.code AS location_code, l.name AS location_name,
  a.hostname, a.created_at, a.updated_at, a.version
FROM assets a
JOIN models mdl ON mdl.model_id = a.model_id
JOIN asset_types at ON at.asset_type_id = mdl.asset_type_id
JOIN asset_statuses ast ON ast.asset_status_id = a.asset_status_id
LEFT JOIN manufacturers mfr ON mfr.manufacturer_id = mdl.manufacturer_id
LEFT JOIN locations l ON l.location_id = a.current_location_id
WHERE a.is_deleted = false;

-- Modelo "Genérico" de (tipo, fabricante): el de un equipo cuyo modelo no se conoce (3FN, normalize-3nf.sql).
-- Lo busca o lo crea; para SQL (datos de prueba, scripts). El backend hace lo mismo con auditoría (AssetModelResolver).
CREATE OR REPLACE FUNCTION generic_model_id(p_asset_type_id bigint, p_manufacturer_id bigint DEFAULT NULL)
RETURNS bigint LANGUAGE plpgsql SET search_path = inventario, public AS $$
DECLARE v_id bigint;
BEGIN
  SELECT model_id INTO v_id FROM models
  WHERE asset_type_id = p_asset_type_id AND manufacturer_id IS NOT DISTINCT FROM p_manufacturer_id
    AND model_name = 'Genérico';
  IF v_id IS NULL THEN
    INSERT INTO models (manufacturer_id, asset_type_id, model_name)
    VALUES (p_manufacturer_id, p_asset_type_id, 'Genérico')
    ON CONFLICT DO NOTHING
    RETURNING model_id INTO v_id;
  END IF;
  IF v_id IS NULL THEN  -- otra sesión lo creó a la vez
    SELECT model_id INTO v_id FROM models
    WHERE asset_type_id = p_asset_type_id AND manufacturer_id IS NOT DISTINCT FROM p_manufacturer_id
      AND model_name = 'Genérico';
  END IF;
  RETURN v_id;
END $$;

CREATE OR REPLACE VIEW v_location_equipment_summary AS
SELECT
  l.location_id, l.code AS location_code, l.name AS location_name,
  COUNT(a.asset_id) AS total_assets
FROM locations l
LEFT JOIN assets a ON a.current_location_id = l.location_id AND a.is_deleted = false
WHERE l.is_deleted = false
GROUP BY l.location_id, l.code, l.name;

-- Referencias de la bitácora a un activo (línea de tiempo del activo): sus propias filas, las que
-- mencionan su AssetId en el snapshot (PascalCase: lo serializa System.Text.Json) y las compras que lo incluyen.
CREATE OR REPLACE VIEW v_asset_timeline_refs AS
SELECT audit_log_id, record_id::text AS asset_key FROM audit_log WHERE table_name = 'assets'
UNION ALL SELECT audit_log_id, new_data ->> 'AssetId' FROM audit_log WHERE new_data ->> 'AssetId' IS NOT NULL
UNION ALL SELECT audit_log_id, old_data ->> 'AssetId' FROM audit_log WHERE old_data ->> 'AssetId' IS NOT NULL
UNION ALL SELECT l.audit_log_id, aa.asset_id::text FROM audit_log l
          JOIN acquisition_assets aa ON aa.acquisition_id = l.record_id WHERE l.table_name = 'acquisitions';

-- Referencias de la bitácora a un incidente (línea de tiempo del incidente).
CREATE OR REPLACE VIEW v_incident_timeline_refs AS
SELECT audit_log_id, record_id::text AS incident_key FROM audit_log WHERE table_name = 'incidents'
UNION ALL SELECT audit_log_id, new_data ->> 'IncidentId' FROM audit_log
          WHERE table_name <> 'incidents' AND new_data ->> 'IncidentId' IS NOT NULL;

-- Bloqueos de fila (SELECT ... FOR UPDATE) para que la API no use SQL directo.
-- Solo tienen efecto dentro de la transacción del llamador.
CREATE OR REPLACE FUNCTION lock_asset_row(p_asset_id bigint)
RETURNS TABLE (asset_id bigint, asset_status_id bigint, asset_status_code text, version integer)
LANGUAGE sql VOLATILE AS $$
  -- Subconsulta y no JOIN: tras esperar el lock, Postgres revalida la fila bloqueada y un JOIN contra el
  -- estado ANTERIOR (que otra transacción acaba de cambiar) la descartaría.
  SELECT a.asset_id, a.asset_status_id,
         (SELECT s.code::text FROM inventario.asset_statuses s WHERE s.asset_status_id = a.asset_status_id),
         a.version
  FROM inventario.assets a WHERE a.asset_id = p_asset_id FOR UPDATE $$;

CREATE OR REPLACE FUNCTION lock_software_license(p_license_id bigint)
RETURNS TABLE (license_id bigint) LANGUAGE sql VOLATILE AS $$
  SELECT l.license_id FROM inventario.software_licenses l WHERE l.license_id = p_license_id FOR UPDATE $$;

-- ============================================================
-- 17. SEMILLA MÍNIMA PARA ARRANCAR EL SISTEMA
-- ============================================================

INSERT INTO roles (code, name, description) VALUES
  ('ADMIN', 'Administrador', 'Control total del sistema (correo en Auth:AdminEmails)'),
  ('USUARIO_GENERAL', 'Usuario General', 'Levanta tickets y consulta sus equipos')
ON CONFLICT (code) DO NOTHING;

-- Máquina de estados de activos (sección 4 de la especificación)
INSERT INTO asset_statuses (code, name) VALUES
  ('DISPONIBLE', 'Disponible'),
  ('ASIGNADO', 'Asignado'),
  ('EN_MANTENIMIENTO', 'En Mantenimiento'),
  ('CON_FALLA', 'Con Falla / En Diagnóstico'),
  ('DADO_DE_BAJA', 'Dado de Baja')
ON CONFLICT (code) DO NOTHING;

INSERT INTO disposal_reasons (code, name) VALUES
  ('OBSOLESCENCIA', 'Obsolescencia'),
  ('DANIO_IRREPARABLE', 'Daño irreparable'),
  ('ROBO', 'Robo'),
  ('EXTRAVIO', 'Extravío')
ON CONFLICT (code) DO NOTHING;

-- Usuario técnico del sistema, para las FK created_by/updated_by iniciales.
-- Inactivo: firma procesos automáticos, nadie inicia sesión con él.
INSERT INTO app_users (username, email, password_hash, first_name, last_name, role_id, status, auth_source)
SELECT 'system', 'system@localhost', NULL, 'Sistema', 'Automático',
       r.role_id, 'inactivo', 'sso'
FROM roles r WHERE r.code = 'ADMIN'
ON CONFLICT (username) DO NOTHING;

-- ============================================================
-- 18. SESIONES Y VÍNCULO CON LOGINCONTROL (scripts/add-auth-sessions.sql)
-- ============================================================

-- Refresh tokens: solo se guarda el SHA-256 del token (nunca el valor).
-- family_id agrupa una cadena de rotaciones; si se reutiliza un token ya
-- rotado se revoca toda la familia (detección de robo).
CREATE TABLE IF NOT EXISTS refresh_tokens (
  refresh_token_id  bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  user_id           bigint NOT NULL REFERENCES app_users(user_id),
  token_hash        char(64) NOT NULL UNIQUE,
  family_id         uuid NOT NULL,
  expires_at        timestamptz NOT NULL,
  created_at        timestamptz NOT NULL DEFAULT now(),
  revoked_at        timestamptz,
  replaced_by_id    bigint REFERENCES refresh_tokens(refresh_token_id),
  created_ip        inet,
  user_agent        varchar(512),
  -- Sesión central de LoginControl (scripts/add-central-session.sql); NULL si no viene de allí.
  central_session_id          uuid,
  central_session_expires_at  timestamptz
);
CREATE INDEX IF NOT EXISTS ix_refresh_tokens_family ON refresh_tokens(family_id);
CREATE INDEX IF NOT EXISTS ix_refresh_tokens_user ON refresh_tokens(user_id);
-- Una BD anterior ya tiene la tabla sin estas columnas (CREATE TABLE IF NOT EXISTS no las agrega).
ALTER TABLE refresh_tokens ADD COLUMN IF NOT EXISTS central_session_id uuid;
ALTER TABLE refresh_tokens ADD COLUMN IF NOT EXISTS central_session_expires_at timestamptz;
CREATE INDEX IF NOT EXISTS ix_refresh_tokens_central_session
  ON refresh_tokens(central_session_id) WHERE central_session_id IS NOT NULL;

-- Identidad de LoginControl vinculada a un usuario (subject = UUID del usuario en LoginControl).
-- 'microsoft' y 'google' quedan en el CHECK solo por compatibilidad (login directo eliminado).
CREATE TABLE IF NOT EXISTS user_external_logins (
  user_external_login_id  bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  user_id                 bigint NOT NULL REFERENCES app_users(user_id),
  provider                varchar(20) NOT NULL CHECK (provider IN ('microsoft','google','logincontrol')),
  subject                 varchar(255) NOT NULL,
  email                   varchar(254) NOT NULL,
  linked_at               timestamptz NOT NULL DEFAULT now(),
  CONSTRAINT uq_user_external_logins_subject UNIQUE (provider, subject),
  CONSTRAINT uq_user_external_logins_user UNIQUE (user_id, provider)
);

-- ============================================================
-- Vales de resguardo (custody_vouchers): viven en scripts/add-custody-vouchers.sql porque
-- referencian documents (seed-documents.sql). specs/vale-resguardo.design.md
-- ============================================================

-- ============================================================
-- 19. TICKETS / MESA DE AYUDA (scripts/add-tickets.sql)
-- Permisos y adjuntos (documents.owner_type='TICKET') viven en el script.
-- ============================================================

-- ------------------------------------------------------------
-- 1. CATÁLOGO DE CATEGORÍAS (mismas columnas que incident_types)
-- ------------------------------------------------------------
CREATE TABLE IF NOT EXISTS ticket_categories (
  ticket_category_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  code varchar(40) NOT NULL UNIQUE, name varchar(120) NOT NULL, description text,
  created_at timestamptz NOT NULL DEFAULT now(), created_by bigint REFERENCES app_users(user_id),
  updated_at timestamptz NOT NULL DEFAULT now(), updated_by bigint REFERENCES app_users(user_id),
  is_deleted boolean NOT NULL DEFAULT false, deleted_at timestamptz, deleted_by bigint REFERENCES app_users(user_id),
  version integer NOT NULL DEFAULT 1
);

INSERT INTO ticket_categories (code, name, description) VALUES
  ('FALLA_EQUIPO',     'Falla de equipo',      'El equipo no enciende, se traba, hace ruido, pantalla dañada…'),
  ('SOFTWARE',         'Software',             'Instalación, actualización o error de un programa'),
  ('CUENTAS_ACCESO',   'Cuentas y accesos',    'Contraseñas, correo institucional, permisos de sistemas'),
  ('RED_INTERNET',     'Red e internet',       'Sin conexión, WiFi lento, cableado'),
  ('SOLICITUD_EQUIPO', 'Solicitud de equipo',  'Préstamo o asignación de proyector, laptop, periféricos'),
  ('OTRO',             'Otro',                 'Cualquier otra solicitud de soporte')
ON CONFLICT (code) DO NOTHING;

-- ------------------------------------------------------------
-- 2. TICKETS
-- Un ticket no se borra, se cancela (is_deleted solo para un registro creado por error).
-- Reutiliza incident_priorities (BAJA/MEDIA/ALTA/CRITICA).
-- ------------------------------------------------------------
CREATE TABLE IF NOT EXISTS tickets (
  ticket_id             bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  requester_id          bigint NOT NULL REFERENCES app_users(user_id),
  assigned_to           bigint REFERENCES app_users(user_id),
  ticket_category_id    bigint NOT NULL REFERENCES ticket_categories(ticket_category_id),
  incident_priority_id  bigint NOT NULL REFERENCES incident_priorities(incident_priority_id),
  status                varchar(20) NOT NULL DEFAULT 'ABIERTO'
                          CHECK (status IN ('ABIERTO','EN_ATENCION','ESPERANDO_USUARIO',
                                            'RESUELTO','CERRADO','CANCELADO')),
  asset_id              bigint REFERENCES assets(asset_id),
  location_id           bigint REFERENCES locations(location_id),
  incident_id           bigint REFERENCES incidents(incident_id),
  title                 varchar(200) NOT NULL,
  description           text,
  resolution            text,
  resolved_at           timestamptz,
  closed_at             timestamptz,
  created_at            timestamptz NOT NULL DEFAULT now(),
  created_by            bigint REFERENCES app_users(user_id),
  updated_at            timestamptz NOT NULL DEFAULT now(),
  updated_by            bigint REFERENCES app_users(user_id),
  version               integer NOT NULL DEFAULT 1
);
COMMENT ON TABLE tickets IS
'Mesa de ayuda: conversación con el usuario. No cambia el estado del activo; las fallas técnicas se registran en incidents y se vinculan por incident_id.';

CREATE INDEX IF NOT EXISTS ix_tickets_requester ON tickets(requester_id);
CREATE INDEX IF NOT EXISTS ix_tickets_status ON tickets(status);
-- Cierre automático: busca RESUELTO por fecha de resolución.
CREATE INDEX IF NOT EXISTS ix_tickets_resolved ON tickets(resolved_at) WHERE status = 'RESUELTO';

-- ------------------------------------------------------------
-- 3. COMENTARIOS (la API no los edita; auditoría completa como toda tabla)
-- is_internal = nota del técnico, nunca visible para el solicitante.
-- ------------------------------------------------------------
CREATE TABLE IF NOT EXISTS ticket_comments (
  ticket_comment_id  bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  ticket_id          bigint NOT NULL REFERENCES tickets(ticket_id),
  author_id          bigint NOT NULL REFERENCES app_users(user_id),
  body               text NOT NULL,
  is_internal        boolean NOT NULL DEFAULT false,
  created_at         timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX IF NOT EXISTS ix_ticket_comments_ticket ON ticket_comments(ticket_id);

-- ------------------------------------------------------------
-- 4. VERSIONADO (touch_version, igual que el resto de tablas)
-- ------------------------------------------------------------
DROP TRIGGER IF EXISTS trg_ticket_categories_version ON ticket_categories;
CREATE TRIGGER trg_ticket_categories_version
BEFORE UPDATE ON ticket_categories
FOR EACH ROW EXECUTE FUNCTION touch_version();

DROP TRIGGER IF EXISTS trg_tickets_version ON tickets;
CREATE TRIGGER trg_tickets_version
BEFORE UPDATE ON tickets
FOR EACH ROW EXECUTE FUNCTION touch_version();

-- ============================================================
-- FIN DEL ESQUEMA
-- ============================================================

-- ============================================================
-- 19. CÓDIGOS DE UN SOLO USO PARA LA CLI (scripts/add-cli-auth-codes.sql)
-- ============================================================

CREATE TABLE IF NOT EXISTS cli_auth_codes (
  cli_auth_code_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  user_id          bigint NOT NULL REFERENCES app_users(user_id),
  code_hash        char(64) NOT NULL UNIQUE,
  expires_at       timestamptz NOT NULL,
  used_at          timestamptz,
  created_at       timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX IF NOT EXISTS ix_cli_auth_codes_user ON cli_auth_codes(user_id);

-- ============================================================
-- 20. BANDEJA DE SALIDA DE CORREO (scripts/add-mail-outbox.sql)
-- ============================================================

CREATE TABLE IF NOT EXISTS mail_outbox (
  mail_outbox_id  bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  to_address      varchar(254) NOT NULL,
  subject         varchar(200) NOT NULL,
  body            text NOT NULL,
  attempts        int NOT NULL DEFAULT 0,
  next_attempt_at timestamptz NOT NULL DEFAULT now(),
  sent_at         timestamptz,
  last_error      varchar(500),
  created_at      timestamptz NOT NULL DEFAULT now()
);
-- Lo que el proceso busca en cada pasada: pendientes cuyo turno ya llegó.
CREATE INDEX IF NOT EXISTS ix_mail_outbox_pending ON mail_outbox(next_attempt_at) WHERE sent_at IS NULL;

-- Auditoría completa (sección 14) sobre todas las tablas de este archivo.
SELECT ensure_audit_columns();
