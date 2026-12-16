-- ============================================================
-- SOLO LOGINCONTROL — backend/Modules/Auth/specs/auth.spec.md
-- El inventario entra solo por LoginControl (salvo admin:local, abajo): sin contraseña, sin registro, sin login directo
-- Google/Microsoft, sin administración de roles ni de permisos, sin permisos por usuario.
-- Quedan tres roles con permisos FIJOS (matriz exacta, paso 6):
--   ADMIN            correo en Auth:AdminEmails; la API lo recalcula en CADA login (sube o baja). Todos los permisos.
--   TECNICO          lo asigna un ADMIN desde la app (PUT /api/users/{id}/role); el login lo respeta.
--   USUARIO_GENERAL  todos los demás: tickets.create, locations.view, assistant.use,
--                    assistant.tickets.propose. Sin assets.view: ve "Mis equipos".
--
-- Regla 20 (nada se borra físicamente): los roles retirados, las delegaciones y los permisos de administración
-- retirados se dan de BAJA LÓGICA (is_deleted, deleted_at, deleted_by = cuenta "system") con su fila DELETE en
-- audit_log; los usuarios que cambian de rol o de origen se auditan como UPDATE. Excepciones documentadas:
--   1. password_hash se vacía (credenciales, no historial). El snapshot de auditoría no lleva el hash.
--      Se conserva el de admin:local: es el acceso de respaldo cuando LoginControl falta o no responde (tecnm admin password).
--   2. role_permissions (tabla puente sin is_deleted): se quitan las filas de TECNICO y USUARIO_GENERAL fuera de la
--      matriz fija, cada una con su fila DELETE en audit_log (record_id = role_id). Las de roles o permisos dados de
--      baja se conservan: no otorgan nada (RolePermissionService ignora roles y permisos borrados).
-- Se conservan sin uso: user_external_logins de 'microsoft'/'google' (no hay por dónde usarlos) y la columna
-- welcome_seen.
--
-- Para bases existentes y nuevas. Va al final de los scripts (scripts/README.md). Re-ejecutable: la segunda corrida
-- no cambia ni audita nada y no vuelve a cerrar sesiones. Reiniciar la API después (caché de permisos).
-- Uso: psql ... -v ON_ERROR_STOP=1 -f scripts/solo-logincontrol.sql
-- Requiere: database.sql, add-auth-sessions.sql, add-sso-auth-source.sql, add-user-permission-grants.sql,
-- add-tecnico-role.sql.
-- ============================================================

SET search_path TO inventario, public;

BEGIN;

INSERT INTO roles (code, name, description) VALUES
  ('ADMIN', 'Administrador', 'Control total del sistema (correo en Auth:AdminEmails)'),
  ('USUARIO_GENERAL', 'Usuario General', 'Levanta tickets y consulta sus equipos')
ON CONFLICT (code) DO NOTHING;

-- Quien firma las bajas y la auditoría de esta migración: la cuenta técnica (database.sql §17).
CREATE TEMP TABLE _slc_system ON COMMIT DROP AS
SELECT (SELECT user_id FROM app_users WHERE username = 'system') AS user_id;

-- 1. Forzar re-login, solo la primera vez: hay algo que migrar (un rol vigente fuera de los tres o una cuenta con
--    contraseña). Va antes de cambiar nada para que la condición vea el estado previo.
UPDATE refresh_tokens SET revoked_at = now()
WHERE revoked_at IS NULL
  AND (EXISTS (SELECT 1 FROM roles WHERE NOT is_deleted AND code NOT IN ('ADMIN', 'TECNICO', 'USUARIO_GENERAL'))
       OR EXISTS (SELECT 1 FROM app_users WHERE username <> 'admin:local' AND (auth_source <> 'sso' OR password_hash IS NOT NULL)));

-- 2. RESPONSABLE_AREA y cualquier rol creado a mano → su gente pasa a USUARIO_GENERAL (TECNICO y ADMIN se conservan).
WITH moved AS (
  UPDATE app_users u
  SET role_id = ug.role_id, updated_by = (SELECT user_id FROM _slc_system)
  FROM roles r, (SELECT role_id FROM roles WHERE code = 'USUARIO_GENERAL') ug
  WHERE u.role_id = r.role_id AND r.code NOT IN ('ADMIN', 'TECNICO', 'USUARIO_GENERAL')
  RETURNING u.user_id, r.code AS old_role, u.version
)
INSERT INTO audit_log (table_name, record_id, action, old_data, new_data, performed_by)
SELECT 'app_users', user_id, 'UPDATE', jsonb_build_object('Role', old_role),
       jsonb_build_object('Role', 'USUARIO_GENERAL', 'Version', version), (SELECT user_id FROM _slc_system)
FROM moved;

-- 3. Baja lógica de esos roles (sus filas de role_permissions se conservan sin efecto).
WITH retired AS (
  UPDATE roles
  SET is_deleted = true, deleted_at = now(), deleted_by = (SELECT user_id FROM _slc_system),
      updated_by = (SELECT user_id FROM _slc_system)
  WHERE NOT is_deleted AND code NOT IN ('ADMIN', 'TECNICO', 'USUARIO_GENERAL')
  RETURNING role_id, code, is_deleted, deleted_at, deleted_by, version
)
INSERT INTO audit_log (table_name, record_id, action, old_data, new_data, performed_by)
SELECT 'roles', role_id, 'DELETE', jsonb_build_object('Code', code, 'IsDeleted', false),
       jsonb_build_object('IsDeleted', is_deleted, 'DeletedAt', deleted_at, 'DeletedBy', deleted_by, 'Version', version),
       (SELECT user_id FROM _slc_system)
FROM retired;

-- 4. Sin permisos por usuario: baja lógica de toda delegación vigente.
WITH retired AS (
  UPDATE user_permission_grants g
  SET is_deleted = true, deleted_at = now(), deleted_by = (SELECT user_id FROM _slc_system),
      updated_by = (SELECT user_id FROM _slc_system)
  WHERE NOT g.is_deleted
  RETURNING g.user_permission_grant_id, g.user_id, g.permission_id, g.is_deleted, g.deleted_at, g.deleted_by, g.version
)
INSERT INTO audit_log (table_name, record_id, action, old_data, new_data, performed_by)
SELECT 'user_permission_grants', r.user_permission_grant_id, 'DELETE',
       jsonb_build_object('UserId', r.user_id, 'Permission', p.code, 'IsDeleted', false),
       jsonb_build_object('IsDeleted', r.is_deleted, 'DeletedAt', r.deleted_at, 'DeletedBy', r.deleted_by, 'Version', r.version),
       (SELECT user_id FROM _slc_system)
FROM retired r JOIN permissions p ON p.permission_id = r.permission_id;

-- 5. Permisos de administración de usuarios y roles: ya no hay pantallas ni endpoints. Baja lógica.
--    users.view se queda (GET /api/users: selectores de asignación).
WITH retired AS (
  UPDATE permissions
  SET is_deleted = true, deleted_at = now(), deleted_by = (SELECT user_id FROM _slc_system),
      updated_by = (SELECT user_id FROM _slc_system)
  WHERE NOT is_deleted AND code IN ('users.manage', 'users.register', 'roles.manage')
  RETURNING permission_id, code, is_deleted, deleted_at, deleted_by, version
)
INSERT INTO audit_log (table_name, record_id, action, old_data, new_data, performed_by)
SELECT 'permissions', permission_id, 'DELETE', jsonb_build_object('Code', code, 'IsDeleted', false),
       jsonb_build_object('IsDeleted', is_deleted, 'DeletedAt', deleted_at, 'DeletedBy', deleted_by, 'Version', version),
       (SELECT user_id FROM _slc_system)
FROM retired;

-- 6. Matriz exacta. ADMIN = todos los permisos vigentes. TECNICO y USUARIO_GENERAL = su lista fija.
CREATE TEMP TABLE _slc_matrix (role_code text, permission_code text) ON COMMIT DROP;
INSERT INTO _slc_matrix (role_code, permission_code) VALUES
  ('USUARIO_GENERAL', 'tickets.create'), ('USUARIO_GENERAL', 'locations.view'),
  ('USUARIO_GENERAL', 'assistant.use'), ('USUARIO_GENERAL', 'assistant.tickets.propose'),
  ('USUARIO_GENERAL', 'notifications.use'),
  ('TECNICO', 'tickets.create'), ('TECNICO', 'tickets.manage'),
  ('TECNICO', 'incidents.view'), ('TECNICO', 'incidents.create'), ('TECNICO', 'incidents.resolve'),
  ('TECNICO', 'maintenance.view'), ('TECNICO', 'maintenance.manage'),
  ('TECNICO', 'assets.view'), ('TECNICO', 'assignments.manage'), ('TECNICO', 'components.manage'), ('TECNICO', 'software.manage'),
  ('TECNICO', 'history.view'), ('TECNICO', 'locations.view'), ('TECNICO', 'users.view'),
  ('TECNICO', 'assistant.use'), ('TECNICO', 'assistant.tickets.propose'),
  ('TECNICO', 'notifications.use');

INSERT INTO role_permissions (role_id, permission_id)
SELECT r.role_id, p.permission_id
FROM roles r CROSS JOIN permissions p
WHERE r.code = 'ADMIN' AND NOT p.is_deleted
ON CONFLICT DO NOTHING;

INSERT INTO role_permissions (role_id, permission_id)
SELECT r.role_id, p.permission_id
FROM _slc_matrix m
JOIN roles r ON r.code = m.role_code
JOIN permissions p ON p.code = m.permission_code
ON CONFLICT DO NOTHING;

-- Excepción 2 (regla 20): sobrantes de TECNICO y USUARIO_GENERAL, auditados uno por uno.
WITH removed AS (
  DELETE FROM role_permissions rp USING roles r, permissions p
  WHERE rp.role_id = r.role_id AND rp.permission_id = p.permission_id
    AND r.code IN ('TECNICO', 'USUARIO_GENERAL')
    AND NOT EXISTS (SELECT 1 FROM _slc_matrix m WHERE m.role_code = r.code AND m.permission_code = p.code)
  RETURNING rp.role_id, r.code AS role_code, p.code AS permission_code
)
INSERT INTO audit_log (table_name, record_id, action, old_data, new_data, performed_by)
SELECT 'role_permissions', role_id, 'DELETE', jsonb_build_object('Role', role_code, 'Permission', permission_code), NULL,
       (SELECT user_id FROM _slc_system)
FROM removed;

-- 7. Excepción 1 (regla 20): toda cuenta, menos admin:local, es de SSO, sin contraseña (un solo UPDATE cumple
--    app_users_auth_source_hash_chk). welcome_seen = true: la pantalla de bienvenida ya no existe.
--    El snapshot no lleva el hash (regla 16).
WITH migrated AS (
  UPDATE app_users u
  SET auth_source = 'sso', password_hash = NULL, welcome_seen = true, updated_by = (SELECT user_id FROM _slc_system)
  FROM app_users old
  WHERE old.user_id = u.user_id AND u.username <> 'admin:local'
    AND (u.auth_source <> 'sso' OR u.password_hash IS NOT NULL OR NOT u.welcome_seen)
  RETURNING u.user_id, old.auth_source AS old_source, old.password_hash IS NOT NULL AS had_password,
            old.welcome_seen AS old_welcome, u.version
)
INSERT INTO audit_log (table_name, record_id, action, old_data, new_data, performed_by)
SELECT 'app_users', user_id, 'UPDATE',
       jsonb_build_object('AuthSource', old_source, 'HasPassword', had_password, 'WelcomeSeen', old_welcome),
       jsonb_build_object('AuthSource', 'sso', 'HasPassword', false, 'WelcomeSeen', true, 'Version', version),
       (SELECT user_id FROM _slc_system)
FROM migrated;

COMMIT;
