using System.Security.Cryptography;
using System.Text;

namespace TecnmCli;

/// <summary>
/// Sección "Admin" del menú: ver la configuración completa y entrar al sistema como administrador local mientras
/// LoginControl no esté conectado. Con LoginControl conectado la API rechaza ese acceso y la sección pide contraseña.
/// </summary>
internal sealed partial class Deployment
{
    public const string AdminPanelKey = "ADMIN_PANEL_HASH";
    public const int MinAdminPassword = 10;
    public const int MinLocalPassword = 12;

    /// <summary>Misma condición que AuthOptions.LoginControl.IsConfigured de la API: es ella quien hace cumplir el bloqueo.</summary>
    public static bool IsCentralConfigured(IReadOnlyDictionary<string, string> env) =>
        Uri.TryCreate(env.GetValueOrDefault("LOGINCONTROL_BASE_URL"), UriKind.Absolute, out _)
        && Guid.TryParse(env.GetValueOrDefault("LOGINCONTROL_MODULE_ID"), out _)
        && !string.IsNullOrWhiteSpace(env.GetValueOrDefault("LOGINCONTROL_API_KEY"));

    public bool CentralConfigured => IsCentralConfigured(Env);

    public bool HasAdminPassword => !string.IsNullOrEmpty(Env.GetValueOrDefault(AdminPanelKey));

    public void SetAdminPassword(string password)
    {
        RequireInstalled();
        Certificates.WriteSecret(EnvFile, ProdEnv.Set(File.ReadAllText(EnvFile), AdminPanelKey, AdminPassword.Hash(password)));
    }

    public bool CheckAdminPassword(string password) => AdminPassword.Verify(password, Env.GetValueOrDefault(AdminPanelKey));

    /// <summary>Toda la configuración de .env.prod, con sus claves. Solo desde el menú, tras el candado.</summary>
    public void ShowConfiguration()
    {
        RequireInstalled();
        Ui.Title("Configuración y claves (no las compartas)");
        Ui.Info($"Pantallas: {WebUrl}\n");
        var env = Env;
        foreach (var (key, value) in env.Where(p => p.Key != AdminPanelKey))
            Ui.Info($"{key,-26} {(value.Length == 0 ? "(vacío)" : value)}");
        WarnPendingAccess();
    }

    /// <summary>
    /// Crea (la primera vez) la cuenta local y un código de un solo uso que vence en 1 minuto, y los audita.
    /// El usuario lleva ":" a propósito: ninguna cuenta nacida de un correo puede llamarse igual (CentralAccounts.UsernameFormat).
    /// </summary>
    public const string LocalAdminSql = """
        SET search_path TO inventario, public;
        BEGIN;
        WITH created AS (
          INSERT INTO app_users (username, email, auth_source, first_name, last_name, role_id)
          SELECT 'admin:local', 'admin-local@tecnm.invalid', 'sso', 'Administrador', 'local', role_id
          FROM roles WHERE code = 'ADMIN' AND NOT is_deleted
          ON CONFLICT (username) DO NOTHING
          RETURNING user_id, username
        )
        INSERT INTO audit_log (table_name, record_id, action, new_data)
        SELECT 'app_users', user_id, 'INSERT', jsonb_build_object('Username', username, 'Source', 'tecnm cli') FROM created;
        WITH code AS (
          INSERT INTO cli_auth_codes (user_id, code_hash, expires_at)
          SELECT u.user_id, :'h', now() + interval '1 minute'
          FROM app_users u JOIN roles r ON r.role_id = u.role_id
          WHERE u.username = 'admin:local' AND u.status = 'activo' AND NOT u.is_deleted AND r.code = 'ADMIN'
          RETURNING cli_auth_code_id, user_id
        )
        INSERT INTO audit_log (table_name, record_id, action, new_data)
        SELECT 'cli_auth_codes', cli_auth_code_id, 'INSERT', jsonb_build_object('UserId', user_id, 'Source', 'tecnm cli') FROM code
        RETURNING record_id;
        COMMIT;
        """;

    // La cuenta se crea si falta. :h es "sal.hash" (AdminPassword) o NULL para quitarla; nunca va a la auditoría.
    internal static string LocalPasswordSql(string? hash) => $"""
        SET search_path TO inventario, public;
        BEGIN;
        WITH created AS (
          INSERT INTO app_users (username, email, auth_source, first_name, last_name, role_id)
          SELECT 'admin:local', 'admin-local@tecnm.invalid', 'sso', 'Administrador', 'local', role_id
          FROM roles WHERE code = 'ADMIN' AND NOT is_deleted
          ON CONFLICT (username) DO NOTHING
          RETURNING user_id, username
        )
        INSERT INTO audit_log (table_name, record_id, action, new_data)
        SELECT 'app_users', user_id, 'INSERT', jsonb_build_object('Username', username, 'Source', 'tecnm cli') FROM created;
        UPDATE refresh_tokens SET revoked_at = now()
        WHERE revoked_at IS NULL AND user_id = (SELECT user_id FROM app_users WHERE username = 'admin:local');
        WITH changed AS (
          UPDATE app_users u
          SET password_hash = {(hash is null ? "NULL" : $"'{hash}'")}, auth_source = '{(hash is null ? "sso" : "password")}'
          FROM app_users old JOIN roles r ON r.role_id = old.role_id
          WHERE old.user_id = u.user_id AND u.username = 'admin:local' AND u.status = 'activo' AND NOT u.is_deleted AND r.code = 'ADMIN'
          RETURNING u.user_id, old.password_hash IS NOT NULL AS had
        )
        INSERT INTO audit_log (table_name, record_id, action, old_data, new_data)
        SELECT 'app_users', user_id, 'UPDATE', jsonb_build_object('HasPassword', had),
               jsonb_build_object('HasPassword', {(hash is null ? "false" : "true")}, 'Source', 'tecnm cli') FROM changed
        RETURNING record_id;
        COMMIT;
        """;

    public static string? LocalPasswordProblem(string password) =>
        password.Trim().Length < MinLocalPassword ? $"La contraseña es muy corta: mínimo {MinLocalPassword} caracteres."
        : password.Length > 200 ? "La contraseña es demasiado larga: máximo 200 caracteres." : null;

    /// <summary>Fija (o quita, con null) la contraseña con la que admin:local entra si LoginControl falta o no responde.</summary>
    public bool SetLocalPassword(string? password)
    {
        RequireInstalled();
        Ui.Title("Contraseña del administrador local");
        if (password is not null && LocalPasswordProblem(password) is { } problem) throw CliException.Usage(problem, null);
        // El SQL va por la entrada estándar: el hash no aparece en la lista de procesos.
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(LocalPasswordSql(password is null ? null : AdminPassword.Hash(password))));
        var (exit, output) = Shell.Capture("docker", Psql("-t", "-A"), input);
        if (exit != 0 || !output.Split('\n').Any(l => l.Trim().Length > 0 && l.Trim().All(char.IsDigit)))
        {
            Ui.Error($"No se pudo cambiar la contraseña: {(exit == 0 ? "la cuenta admin:local no está activa o no es ADMIN." : output.Trim())}");
            return false;
        }
        Ui.Ok(password is null ? "Contraseña quitada: admin:local ya no entra con contraseña." : "Contraseña guardada. Las sesiones abiertas de admin:local se cierran en 15 minutos como máximo.");
        if (password is not null) Ui.Info($"Entra en {WebUrl}/login. Solo funciona sin LoginControl conectado o mientras no responda.");
        return true;
    }

    /// <summary>Abre el navegador con la sesión de administrador local. La API lo rechaza si LoginControl ya está conectado.</summary>
    public bool OpenAsLocalAdmin()
    {
        RequireInstalled();
        Ui.Title("Entrar como administrador");
        if (CentralConfigured)
        {
            Ui.Warn("LoginControl ya está conectado: el acceso directo está bloqueado. Entra con tu cuenta institucional.");
            Shell.OpenBrowser(WebUrl);
            return true;
        }
        if (!IsHealthy()) { Ui.Error("La API no responde: inicia el sistema (opción 1) y vuelve a intentarlo."); return false; }

        if (LocalAdminCode() is not { } code) return false;
        var url = $"https://{Host}:{Ports.Api}/api/auth/local-admin?code={code}";
        Shell.OpenBrowser(url);
        Ui.Ok("Abriendo el navegador. Si no se abre, copia este enlace (sirve una vez y vence en 1 minuto):");
        Ui.Info($"  {url}");
        Ui.Info("Este acceso se bloquea solo cuando conectes LoginControl.");
        return true;
    }

    /// <summary>Código de un solo uso para /api/auth/local-admin; null si no se pudo crear (ya avisó).</summary>
    private string? LocalAdminCode()
    {
        var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(LocalAdminSql));
        var (exit, output) = Shell.Capture("docker", Psql("-t", "-A", "-v", $"h={HashCode(code)}"), input);
        if (exit == 0 && output.Split('\n').Any(l => l.Trim().Length > 0 && l.Trim().All(char.IsDigit))) return code;
        Ui.Error($"No se pudo crear el acceso: {output.Trim()}");
        return null;
    }
}

/// <summary>Contraseña de la sección Admin: PBKDF2 con sal; en .env.prod solo queda el hash.</summary>
internal static class AdminPassword
{
    private const int Iterations = 600_000;

    public static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        return $"{Convert.ToHexString(salt)}.{Convert.ToHexString(Derive(password, salt))}";
    }

    public static bool Verify(string password, string? stored)
    {
        if (stored?.Split('.') is not [{ Length: 32 } salt, { Length: 64 } hash]) return false;
        try
        {
            return CryptographicOperations.FixedTimeEquals(Derive(password, Convert.FromHexString(salt)), Convert.FromHexString(hash));
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static byte[] Derive(string password, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);
}
