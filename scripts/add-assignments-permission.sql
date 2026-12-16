-- ============================================================
-- PERMISO assignments.manage: asignar y devolver equipos y manejar su vale de resguardo
-- (generar, firmar en persona como testigo, subir el vale escaneado). specs/vale-resguardo.design.md
-- ADMIN lo recibe aquí; TECNICO lo recibe en la matriz fija de solo-logincontrol.sql (corre después).
-- Idempotente: seguro de re-ejecutar (ON CONFLICT DO NOTHING).
-- Uso: psql ... -v ON_ERROR_STOP=1 -f scripts/add-assignments-permission.sql
-- ============================================================

SET search_path TO inventario, public;

INSERT INTO permissions (code, name, description) VALUES
  ('assignments.manage', 'Asignar equipos y manejar vales', 'Asignar y devolver equipos; generar, firmar en persona y subir vales de resguardo')
ON CONFLICT (code) DO NOTHING;

INSERT INTO role_permissions (role_id, permission_id)
SELECT r.role_id, p.permission_id
FROM roles r
CROSS JOIN permissions p
WHERE r.code = 'ADMIN'
  AND p.code = 'assignments.manage'
ON CONFLICT DO NOTHING;
