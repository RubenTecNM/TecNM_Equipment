-- Auditoría completa en TODAS las tablas (salvo audit_log, la bitácora inmutable):
-- created_at, created_by, updated_at, updated_by, is_active, is_deleted, deleted_at,
-- deleted_by y version, con sus triggers. La lógica vive en database.sql
-- (sección 14, ensure_audit_columns()); este paso la repite después de los scripts que
-- crean tablas (documents, custody_vouchers, user_permission_grants…).
-- Idempotente: lo que ya existe no se toca y el relleno de datos previos corre una sola vez.
SET search_path TO inventario, public;

BEGIN;
SELECT ensure_audit_columns();
COMMIT;
