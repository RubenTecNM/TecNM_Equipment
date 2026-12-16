namespace TecnmInventario.Api.Tests.Integration;

// D5: scripts/solo-logincontrol.sql sobre una BD con datos de antes (roles TECNICO/RESPONSABLE_AREA/uno a mano,
// contraseñas, delegaciones, vínculos Microsoft/Google, permisos de administración retirados). Corre dos veces:
// nada se borra salvo las filas de role_permissions de TECNICO/USUARIO_GENERAL fuera de la matriz fija (excepción
// aprobada, auditada), todo cambio deja su fila en audit_log y la segunda corrida no cambia ni audita nada.
[Trait("Category", "Integration")]
public sealed class SoloLoginControlScriptTests : PostgresTestBase
{
    public SoloLoginControlScriptTests(PostgresContainerFixture fixture)
        : base(fixture) { }

    private static readonly string[] Tables =
        ["app_users", "roles", "permissions", "user_permission_grants", "user_external_logins", "refresh_tokens", "documents"];

    private static Task<string> ScriptAsync()
        => File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Sql", "solo-logincontrol.sql"));

    private static async Task<Dictionary<string, long>> CountsAsync(PostgresDatabase db)
    {
        var counts = new Dictionary<string, long>();
        foreach (var table in Tables) counts[table] = await db.CountAsync(table);
        return counts;
    }

    private static Task<string?> RoleOfAsync(PostgresDatabase db, string username) => db.ScalarAsync<string?>($"""
        SELECT r.code FROM inventario.app_users u JOIN inventario.roles r USING (role_id) WHERE u.username = '{username}'
        """);

    private static Task<string?> MatrixAsync(PostgresDatabase db, string role) => db.ScalarAsync<string?>($"""
        SELECT string_agg(p.code, ',' ORDER BY p.code) FROM inventario.role_permissions rp
        JOIN inventario.roles r USING (role_id) JOIN inventario.permissions p USING (permission_id)
        WHERE r.code = '{role}' AND NOT p.is_deleted
        """);

    /// <summary>Datos como los de una BD de master: lo que solo-logincontrol.sql debe migrar.</summary>
    private static async Task SeedLegacyAsync(PostgresDatabase db)
    {
        await db.ExecuteAsync("""
            SET search_path TO inventario, public;
            INSERT INTO roles (code, name) VALUES ('RESPONSABLE_AREA', 'Responsable de Área'), ('ROL_A_MANO', 'Creado a mano');
            INSERT INTO permissions (code, name) VALUES ('users.manage', 'Usuarios'), ('users.register', 'Alta'), ('roles.manage', 'Roles')
              ON CONFLICT (code) DO NOTHING;
            INSERT INTO role_permissions (role_id, permission_id)
              SELECT r.role_id, p.permission_id FROM roles r, permissions p
              WHERE (r.code = 'ADMIN' AND p.code IN ('users.manage', 'users.register', 'roles.manage'))
                 OR (r.code = 'TECNICO' AND p.code IN ('assets.create', 'assets.update', 'assets.move', 'dashboard.view', 'inventory.manage'))
                 OR (r.code = 'USUARIO_GENERAL' AND p.code IN ('assets.view', 'incidents.create'))
                 OR (r.code = 'RESPONSABLE_AREA' AND p.code IN ('assets.view', 'reports.view'))
              ON CONFLICT DO NOTHING;
            INSERT INTO app_users (username, email, password_hash, first_name, last_name, role_id, status, auth_source, welcome_seen)
              SELECT v.u, v.u || '@test.local', 'hash-de-prueba', 'Prueba', 'Legado', r.role_id, 'activo', 'password', false
              FROM (VALUES ('leg_admin', 'ADMIN'), ('leg_tecnico', 'TECNICO'), ('leg_responsable', 'RESPONSABLE_AREA'),
                           ('leg_amano', 'ROL_A_MANO'), ('leg_general', 'USUARIO_GENERAL')) v(u, role)
              JOIN roles r ON r.code = v.role;
            INSERT INTO user_permission_grants (user_id, permission_id, notes)
              SELECT u.user_id, p.permission_id, 'delegación de prueba' FROM app_users u, permissions p
              WHERE u.username = 'leg_general' AND p.code IN ('reports.view', 'history.view');
            INSERT INTO user_external_logins (user_id, provider, subject, email)
              SELECT user_id, 'microsoft', 'oid-' || username, email FROM app_users WHERE username = 'leg_tecnico'
              UNION ALL SELECT user_id, 'google', 'sub-' || username, email FROM app_users WHERE username = 'leg_general';
            INSERT INTO refresh_tokens (user_id, token_hash, family_id, expires_at)
              SELECT user_id, md5(username), gen_random_uuid(), now() + interval '1 day' FROM app_users WHERE username LIKE 'leg_%';
            """);
    }

    [DockerFact]
    public async Task DosCorridas_NoBorraNada_AuditaUnaVez_Y_ConservaTecnicos()
    {
        await using var db = await CreateDatabaseAsync();
        await SeedLegacyAsync(db);
        var script = await ScriptAsync();
        var before = await CountsAsync(db);
        var rolePermissionsBefore = await db.CountAsync("role_permissions");

        await db.ExecuteAsync(script);
        var afterFirst = await CountsAsync(db);
        var auditAfterFirst = await db.CountAsync("audit_log");

        // Ninguna fila desaparece (role_permissions es la única excepción, abajo).
        Assert.Equal(before, afterFirst);

        // TECNICO: se conserva el rol y su gente; su matriz queda exacta.
        Assert.Equal("TECNICO", await RoleOfAsync(db, "leg_tecnico"));
        Assert.False(await db.ScalarAsync<bool>("SELECT is_deleted FROM inventario.roles WHERE code = 'TECNICO'"));
        Assert.Equal(
            "assets.view,assignments.manage,assistant.tickets.propose,assistant.use,components.manage,history.view,incidents.create,incidents.resolve,"
            + "incidents.view,locations.view,maintenance.manage,maintenance.view,notifications.use,software.manage,tickets.create,tickets.manage,users.view",
            await MatrixAsync(db, "TECNICO"));
        Assert.Equal("assistant.tickets.propose,assistant.use,locations.view,notifications.use,tickets.create", await MatrixAsync(db, "USUARIO_GENERAL"));

        // role_permissions: solo se quitan las 7 filas sobrantes de TECNICO (5) y USUARIO_GENERAL (2), cada una auditada.
        Assert.Equal(rolePermissionsBefore - 7, await db.CountAsync("role_permissions"));
        Assert.Equal(7, await db.CountAsync("audit_log", "table_name = 'role_permissions' AND action = 'DELETE'"));

        // RESPONSABLE_AREA y el rol a mano: baja lógica (auditada) y su gente pasa a USUARIO_GENERAL (auditado).
        Assert.Equal(2, await db.CountAsync("roles", "code IN ('RESPONSABLE_AREA', 'ROL_A_MANO') AND is_deleted AND deleted_at IS NOT NULL"));
        Assert.Equal(2, await db.CountAsync("audit_log", "table_name = 'roles' AND action = 'DELETE'"));
        Assert.Equal(("USUARIO_GENERAL", "USUARIO_GENERAL"), (await RoleOfAsync(db, "leg_responsable"), await RoleOfAsync(db, "leg_amano")));
        Assert.Equal(1, await db.CountAsync("audit_log", """
            table_name = 'app_users' AND action = 'UPDATE' AND old_data ->> 'Role' = 'RESPONSABLE_AREA' AND new_data ->> 'Role' = 'USUARIO_GENERAL'
            """));

        // Delegaciones y permisos retirados: baja lógica auditada (las filas siguen).
        Assert.Equal(0, await db.CountAsync("user_permission_grants", "NOT is_deleted"));
        Assert.Equal(2, await db.CountAsync("audit_log", "table_name = 'user_permission_grants' AND action = 'DELETE'"));
        Assert.Equal(3, await db.CountAsync("permissions", "code IN ('users.manage', 'users.register', 'roles.manage') AND is_deleted"));
        Assert.Equal(3, await db.CountAsync("audit_log", "table_name = 'permissions' AND action = 'DELETE'"));

        // Contraseñas: excepción documentada (se vacía password_hash), auditada sin el hash.
        Assert.Equal(0, await db.CountAsync("app_users", "password_hash IS NOT NULL OR auth_source <> 'sso' OR NOT welcome_seen"));
        Assert.Equal(5, await db.CountAsync("audit_log", "table_name = 'app_users' AND new_data ->> 'AuthSource' = 'sso'"));
        Assert.Equal(0, await db.CountAsync("audit_log", "old_data::text LIKE '%hash-de-prueba%' OR new_data::text LIKE '%hash-de-prueba%'"));

        // Vínculos Microsoft/Google: se conservan (sin uso).
        Assert.Equal(2, await db.CountAsync("user_external_logins", "provider IN ('microsoft', 'google')"));

        // Sesiones: la primera corrida obliga a volver a entrar.
        Assert.Equal(0, await db.CountAsync("refresh_tokens", "revoked_at IS NULL"));

        // Segunda corrida: nada cambia, nada se audita, no se vuelven a cerrar sesiones nuevas.
        await db.ExecuteAsync("""
            INSERT INTO inventario.refresh_tokens (user_id, token_hash, family_id, expires_at)
            SELECT user_id, md5('nueva-' || username), gen_random_uuid(), now() + interval '1 day'
            FROM inventario.app_users WHERE username = 'leg_tecnico'
            """);
        var rolePermissionsAfterFirst = await db.CountAsync("role_permissions");
        await db.ExecuteAsync(script);

        Assert.Equal(auditAfterFirst, await db.CountAsync("audit_log"));
        Assert.Equal(rolePermissionsAfterFirst, await db.CountAsync("role_permissions"));
        Assert.Equal(1, await db.CountAsync("refresh_tokens", "revoked_at IS NULL"));
        var afterSecond = await CountsAsync(db);
        afterSecond["refresh_tokens"]--;
        Assert.Equal(afterFirst, afterSecond);
        Assert.Equal("TECNICO", await RoleOfAsync(db, "leg_tecnico"));
    }

    [DockerFact]
    public async Task ElScript_NoContieneDeleteFueraDeRolePermissions()
    {
        var statements = (await ScriptAsync()).Split('\n')
            .Where(l => !l.TrimStart().StartsWith("--", StringComparison.Ordinal))
            .Where(l => l.Contains("DELETE FROM", StringComparison.OrdinalIgnoreCase) || l.Contains("TRUNCATE", StringComparison.OrdinalIgnoreCase))
            .ToList();

        Assert.All(statements, l => Assert.Contains("DELETE FROM role_permissions", l, StringComparison.OrdinalIgnoreCase));
        Assert.Single(statements);
    }
}
