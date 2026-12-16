-- ============================================================
-- VALE DE RESGUARDO (custody_vouchers) — specs/vale-resguardo.design.md
-- Un vale por asignación (y uno nuevo si el equipo sale de mantenimiento con componentes cambiados).
-- Se firma dibujando (DIGITAL: PRESENCIAL o CUENTA_PROPIA) o se sube escaneado (FISICO).
-- Histórico: sin soft delete (como asset_assignments). Vive aquí y no en database.sql porque
-- referencia documents, que crea seed-documents.sql.
-- Idempotente: seguro de re-ejecutar.
-- Uso: psql ... -v ON_ERROR_STOP=1 -f scripts/add-custody-vouchers.sql
-- ============================================================

SET search_path TO inventario, public;

CREATE TABLE IF NOT EXISTS custody_vouchers (
  custody_voucher_id   bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  asset_assignment_id  bigint NOT NULL REFERENCES asset_assignments(asset_assignment_id),
  reason               varchar(30) NOT NULL CHECK (reason IN ('ASIGNACION','CAMBIO_COMPONENTES')),
  status               varchar(20) NOT NULL CHECK (status IN ('PENDIENTE','FIRMADO','CERRADO','CANCELADO')),
  content_snapshot     jsonb NOT NULL,
  previous_voucher_id  bigint REFERENCES custody_vouchers(custody_voucher_id),
  generated_at         timestamptz NOT NULL DEFAULT now(),
  sign_method          varchar(10) CHECK (sign_method IN ('DIGITAL','FISICO')),
  sign_channel         varchar(20) CHECK (sign_channel IN ('PRESENCIAL','CUENTA_PROPIA')),
  witnessed_by         bigint REFERENCES app_users(user_id),
  signed_at            timestamptz,
  document_id          bigint REFERENCES documents(document_id),
  file_sha256          char(64) CHECK (file_sha256 IS NULL OR file_sha256 ~ '^[0-9a-f]{64}$'),
  closed_at            timestamptz,
  created_at           timestamptz NOT NULL DEFAULT now(),
  created_by           bigint REFERENCES app_users(user_id),
  updated_at           timestamptz NOT NULL DEFAULT now(),
  updated_by           bigint REFERENCES app_users(user_id),
  version              integer NOT NULL DEFAULT 1,
  -- Firmado (o cerrado tras firmar) ⇒ todo lo de la firma está; digital ⇒ canal.
  CONSTRAINT ck_custody_vouchers_signed CHECK (
    (signed_at IS NULL AND sign_method IS NULL AND document_id IS NULL AND file_sha256 IS NULL AND status IN ('PENDIENTE','CANCELADO'))
    OR (signed_at IS NOT NULL AND sign_method IS NOT NULL AND document_id IS NOT NULL AND file_sha256 IS NOT NULL
        AND status IN ('FIRMADO','CERRADO'))
  ),
  CONSTRAINT ck_custody_vouchers_channel CHECK (
    (sign_method = 'DIGITAL' AND sign_channel IS NOT NULL) OR (sign_method IS DISTINCT FROM 'DIGITAL' AND sign_channel IS NULL)
  ),
  CONSTRAINT ck_custody_vouchers_closed CHECK ((closed_at IS NOT NULL) = (status IN ('CERRADO','CANCELADO')))
);

COMMENT ON TABLE custody_vouchers IS
'Vale de resguardo de una asignación. Un vale firmado es inmutable (PDF guardado + SHA-256). Histórico, sin soft delete.';
COMMENT ON COLUMN custody_vouchers.content_snapshot IS
'Foto inmutable del documento (equipo, resguardante, cambios de componentes) al generarlo; no son datos operativos.';

-- Un solo vale vigente (PENDIENTE o FIRMADO) por asignación.
CREATE UNIQUE INDEX IF NOT EXISTS ux_custody_vouchers_current
  ON custody_vouchers(asset_assignment_id) WHERE status IN ('PENDIENTE','FIRMADO');
CREATE INDEX IF NOT EXISTS ix_custody_vouchers_assignment ON custody_vouchers(asset_assignment_id);

DROP TRIGGER IF EXISTS trg_custody_vouchers_version ON custody_vouchers;
CREATE TRIGGER trg_custody_vouchers_version
BEFORE UPDATE ON custody_vouchers
FOR EACH ROW EXECUTE FUNCTION touch_version();

-- documents acepta owner_type = 'CUSTODY_VOUCHER' (mismo patrón que add-tickets.sql).
DO $$
DECLARE
  c text;
BEGIN
  FOR c IN
    SELECT con.conname
    FROM pg_constraint con
    JOIN pg_class rel ON rel.oid = con.conrelid
    JOIN pg_namespace ns ON ns.oid = rel.relnamespace
    WHERE ns.nspname = 'inventario' AND rel.relname = 'documents'
      AND con.contype = 'c'
      AND pg_get_constraintdef(con.oid) LIKE '%owner_type%'
  LOOP
    EXECUTE format('ALTER TABLE documents DROP CONSTRAINT %I', c);
  END LOOP;

  ALTER TABLE documents ADD CONSTRAINT ck_documents_owner_type
    CHECK (owner_type IN ('INCIDENT','MAINTENANCE','ASSET_DISPOSAL','ACQUISITION','TICKET','CUSTODY_VOUCHER'));
END $$;

CREATE OR REPLACE FUNCTION validate_document_owner()
RETURNS trigger
LANGUAGE plpgsql
AS $$
DECLARE
  owner_exists boolean;
BEGIN
  CASE NEW.owner_type
    WHEN 'INCIDENT' THEN
      SELECT EXISTS(SELECT 1 FROM inventario.incidents WHERE incident_id = NEW.owner_id) INTO owner_exists;
    WHEN 'MAINTENANCE' THEN
      SELECT EXISTS(SELECT 1 FROM inventario.maintenance_records WHERE maintenance_record_id = NEW.owner_id) INTO owner_exists;
    WHEN 'ASSET_DISPOSAL' THEN
      SELECT EXISTS(SELECT 1 FROM inventario.asset_disposals WHERE asset_disposal_id = NEW.owner_id) INTO owner_exists;
    WHEN 'ACQUISITION' THEN
      SELECT EXISTS(SELECT 1 FROM inventario.acquisitions WHERE acquisition_id = NEW.owner_id) INTO owner_exists;
    WHEN 'TICKET' THEN
      SELECT EXISTS(SELECT 1 FROM inventario.tickets WHERE ticket_id = NEW.owner_id) INTO owner_exists;
    WHEN 'CUSTODY_VOUCHER' THEN
      SELECT EXISTS(SELECT 1 FROM inventario.custody_vouchers WHERE custody_voucher_id = NEW.owner_id) INTO owner_exists;
    ELSE
      owner_exists := false;
  END CASE;

  IF NOT owner_exists THEN
    RAISE EXCEPTION 'documents.owner_id % no existe en la tabla correspondiente a owner_type=%',
      NEW.owner_id, NEW.owner_type;
  END IF;

  RETURN NEW;
END;
$$;
