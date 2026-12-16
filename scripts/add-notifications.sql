-- ============================================================
-- NOTIFICACIONES: tabla notifications + permiso notifications.use
-- Idempotente: seguro de re-ejecutar (ON CONFLICT DO NOTHING / IF NOT EXISTS).
-- Uso: psql ... -v ON_ERROR_STOP=1 -f scripts/add-notifications.sql
-- ============================================================

SET search_path TO inventario, public;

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

-- Permiso nuevo para los tres roles (TECNICO y USUARIO_GENERAL lo mantienen en la
-- matriz fija de solo-logincontrol.sql).
INSERT INTO permissions (code, name, description) VALUES
  ('notifications.use', 'Usar notificaciones', 'Ver y marcar sus propias notificaciones')
ON CONFLICT (code) DO NOTHING;

INSERT INTO role_permissions (role_id, permission_id)
SELECT r.role_id, p.permission_id
FROM roles r
CROSS JOIN permissions p
WHERE r.code IN ('ADMIN', 'TECNICO', 'USUARIO_GENERAL')
  AND p.code = 'notifications.use'
ON CONFLICT DO NOTHING;

-- Auditoría completa (sección 14 de database.sql).
SELECT ensure_audit_columns();
