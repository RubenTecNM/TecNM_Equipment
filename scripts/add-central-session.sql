-- ============================================================
-- SESIÓN CENTRAL DE LOGINCONTROL EN refresh_tokens — specs/auth.spec.md ("Validación de sesión central")
-- El canje devuelve user.id y session {id, expiresAt}; la sesión se guarda con cada refresh token (user.id vive en
-- user_external_logins, 3FN: normalize-3nf.sql) para
-- consultar POST /api/modules/validate-session y, si LoginControl la da por cerrada, revocar
-- los refresh tokens de esa sesión. NULL en sesiones que no vienen de LoginControl.
-- Idempotente: seguro de re-ejecutar.
-- Uso: psql ... -v ON_ERROR_STOP=1 -f scripts/add-central-session.sql
-- Requiere: add-auth-sessions.sql.
-- ============================================================

SET search_path TO inventario, public;

ALTER TABLE refresh_tokens ADD COLUMN IF NOT EXISTS central_session_id uuid;
ALTER TABLE refresh_tokens ADD COLUMN IF NOT EXISTS central_session_expires_at timestamptz;

-- Revocar por sesión central (CentralSessionValidator) busca por esta columna.
CREATE INDEX IF NOT EXISTS ix_refresh_tokens_central_session
  ON refresh_tokens(central_session_id) WHERE central_session_id IS NOT NULL;

-- Toda sesión válida viene de LoginControl y trae sesión central. Las que no la tienen son de antes
-- del cambio: nunca se validarían contra LoginControl y se renovarían sin límite. Se cierran.
UPDATE refresh_tokens SET revoked_at = now()
 WHERE central_session_id IS NULL AND revoked_at IS NULL;
