-- ============================================================
-- SEED: Catálogo de permisos + asignación inicial (ADMIN: todos).
-- USUARIO_GENERAL recibe su conjunto exacto en solo-logincontrol.sql.
-- Idempotente: seguro de re-ejecutar (ON CONFLICT DO NOTHING)
-- ============================================================

SET search_path TO inventario, public;

INSERT INTO permissions (code, name, description) VALUES
  ('assets.view',        'Ver activos',                    'Consultar el inventario de activos'),
  ('assets.create',      'Registrar activos',               'Dar de alta nuevos activos'),
  ('assets.update',      'Editar activos',                  'Modificar datos de activos existentes'),
  ('assets.delete',      'Dar de baja activos',              'Ejecutar el flujo formal de baja de activos'),
  ('assets.move',        'Reubicar activos',                'Registrar movimientos de ubicación'),
  ('locations.manage',   'Administrar ubicaciones',          'Alta, edición y baja del árbol de ubicaciones'),
  ('components.manage',  'Administrar componentes internos', 'Gestionar componentes y su historial de reemplazo'),
  ('software.manage',    'Administrar software/licencias',   'Gestionar software instalado y licencias'),
  ('incidents.create',   'Reportar incidentes',              'Registrar nuevos incidentes'),
  ('incidents.resolve',  'Diagnosticar/resolver incidentes', 'Atender y cerrar incidentes'),
  ('maintenance.manage', 'Administrar mantenimientos',       'Registrar y programar mantenimientos'),
  ('reports.view',       'Ver/exportar reportes',            'Acceso a reportes exportables'),
  ('dashboard.view',     'Ver dashboard',                    'Acceso al dashboard de métricas'),
  ('notifications.use',  'Usar notificaciones',              'Ver y marcar sus propias notificaciones')
ON CONFLICT (code) DO NOTHING;

-- ADMIN: todos los permisos
INSERT INTO role_permissions (role_id, permission_id)
SELECT r.role_id, p.permission_id
FROM roles r
CROSS JOIN permissions p
WHERE r.code = 'ADMIN'
ON CONFLICT DO NOTHING;
