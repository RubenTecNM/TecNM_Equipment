-- ============================================================
-- Normalización a 3FN (specs/normalizacion-3fn.design.md). Idempotente: sobre una BD ya
-- migrada (o recién creada con database.sql) no hace nada.
--   1. assets: el modelo manda. Tipo y fabricante salen de models; model_id obligatorio.
--      Sin modelo -> "Genérico" de (fabricante, tipo). Gana lo que muestra el equipo.
--   2. acquisitions: sin total_amount (= subtotal + tax_amount) ni garantía (vive en asset_warranties).
--   3. asset_disposals: sin act_document_path (el acta vive en documents).
--   4. refresh_tokens: sin central_user_id (sale de user_external_logins, provider logincontrol).
-- Requiere: database.sql, seed-database.sql (tipo OTHER).
-- ============================================================

SET search_path TO inventario, public;

BEGIN;

-- 1a. Todo modelo con tipo: el más usado por sus equipos; si no tiene equipos, OTHER.
DO $$
BEGIN
  IF EXISTS (SELECT 1 FROM information_schema.columns
             WHERE table_schema = 'inventario' AND table_name = 'assets' AND column_name = 'asset_type_id') THEN
    UPDATE models m SET asset_type_id = (
      SELECT a.asset_type_id FROM assets a WHERE a.model_id = m.model_id
      GROUP BY a.asset_type_id ORDER BY count(*) DESC, a.asset_type_id LIMIT 1)
    WHERE m.asset_type_id IS NULL;
  END IF;
END $$;

UPDATE models SET asset_type_id = (SELECT asset_type_id FROM asset_types WHERE code = 'OTHER')
WHERE asset_type_id IS NULL;

-- 1b. Identidad del modelo: (fabricante, tipo, nombre), un modelo sin marca tampoco se repite.
--     Antes se juntan los repetidos que la regla vieja dejaba pasar (fabricante NULL).
WITH dup AS (
  SELECT model_id,
         min(model_id) OVER (PARTITION BY manufacturer_id, asset_type_id, model_name) AS keep_id
  FROM models)
UPDATE assets a SET model_id = dup.keep_id
FROM dup WHERE a.model_id = dup.model_id AND dup.model_id <> dup.keep_id;

DELETE FROM models m
WHERE EXISTS (SELECT 1 FROM models k
              WHERE k.manufacturer_id IS NOT DISTINCT FROM m.manufacturer_id
                AND k.asset_type_id = m.asset_type_id AND k.model_name = m.model_name
                AND k.model_id < m.model_id);

ALTER TABLE models DROP CONSTRAINT IF EXISTS models_manufacturer_id_model_name_key;
DO $$
BEGIN
  IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'uq_models_identity') THEN
    ALTER TABLE models ADD CONSTRAINT uq_models_identity
      UNIQUE NULLS NOT DISTINCT (manufacturer_id, asset_type_id, model_name);
  END IF;
END $$;
ALTER TABLE models ALTER COLUMN asset_type_id SET NOT NULL;

-- 1c. Cada equipo apunta al modelo de SU tipo y SU fabricante (lo que hoy se ve), creado si falta.
DO $$
BEGIN
  IF EXISTS (SELECT 1 FROM information_schema.columns
             WHERE table_schema = 'inventario' AND table_name = 'assets' AND column_name = 'asset_type_id') THEN
    CREATE TEMP TABLE asset_target ON COMMIT DROP AS
    SELECT a.asset_id,
           CASE WHEN m.model_id IS NULL THEN a.manufacturer_id
                ELSE coalesce(a.manufacturer_id, m.manufacturer_id) END AS manufacturer_id,
           a.asset_type_id,
           coalesce(m.model_name, 'Genérico') AS model_name
    FROM assets a LEFT JOIN models m ON m.model_id = a.model_id;

    INSERT INTO models (manufacturer_id, asset_type_id, model_name)
    SELECT DISTINCT t.manufacturer_id, t.asset_type_id, t.model_name
    FROM asset_target t
    WHERE NOT EXISTS (SELECT 1 FROM models m
                      WHERE m.manufacturer_id IS NOT DISTINCT FROM t.manufacturer_id
                        AND m.asset_type_id = t.asset_type_id AND m.model_name = t.model_name);

    UPDATE assets a SET model_id = m.model_id
    FROM asset_target t
    JOIN models m ON m.manufacturer_id IS NOT DISTINCT FROM t.manufacturer_id
                 AND m.asset_type_id = t.asset_type_id AND m.model_name = t.model_name
    WHERE a.asset_id = t.asset_id AND a.model_id IS DISTINCT FROM m.model_id;
  END IF;
END $$;

DROP INDEX IF EXISTS ix_assets_active_type;
ALTER TABLE assets DROP COLUMN IF EXISTS asset_type_id;
ALTER TABLE assets DROP COLUMN IF EXISTS manufacturer_id;
ALTER TABLE assets ALTER COLUMN model_id SET NOT NULL;
CREATE INDEX IF NOT EXISTS ix_assets_active_model ON assets(model_id) WHERE is_deleted = false;

-- 2. Compras: la garantía capturada en la compra pasa a cada equipo de la compra.
DO $$
BEGIN
  IF EXISTS (SELECT 1 FROM information_schema.columns
             WHERE table_schema = 'inventario' AND table_name = 'acquisitions' AND column_name = 'warranty_start') THEN
    INSERT INTO asset_warranties (asset_id, supplier_id, starts_on, ends_on, coverage)
    SELECT x.asset_id, q.supplier_id, q.warranty_start, q.warranty_end, 'Garantía de la compra ' || q.acquisition_id
    FROM acquisitions q JOIN acquisition_assets x ON x.acquisition_id = q.acquisition_id
    WHERE (q.warranty_start IS NOT NULL OR q.warranty_end IS NOT NULL)
      AND NOT EXISTS (SELECT 1 FROM asset_warranties w
                      WHERE w.asset_id = x.asset_id
                        AND w.starts_on IS NOT DISTINCT FROM q.warranty_start
                        AND w.ends_on IS NOT DISTINCT FROM q.warranty_end);
  END IF;
END $$;

ALTER TABLE acquisitions DROP COLUMN IF EXISTS warranty_start;
ALTER TABLE acquisitions DROP COLUMN IF EXISTS warranty_end;
ALTER TABLE acquisitions DROP COLUMN IF EXISTS total_amount;

-- 3 y 4.
ALTER TABLE asset_disposals DROP COLUMN IF EXISTS act_document_path;
ALTER TABLE refresh_tokens DROP COLUMN IF EXISTS central_user_id;

COMMIT;
