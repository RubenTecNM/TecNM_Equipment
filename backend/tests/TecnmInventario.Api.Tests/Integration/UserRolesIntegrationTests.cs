using System.Net;
using System.Text.Json;

namespace TecnmInventario.Api.Tests.Integration;

// D2/D4: rol TECNICO con permisos fijos; el ADMIN asigna TECNICO o USUARIO_GENERAL (nunca ADMIN, que lo
// gobierna Auth:AdminEmails); alta previa con users.import. HTTP + PostgreSQL real. Datos ficticios.
[Trait("Category", "Integration")]
public sealed class UserRolesIntegrationTests : MaintenanceTestBase
{
    public UserRolesIntegrationTests(PostgresContainerFixture fixture)
        : base(fixture) { }

    private static readonly string[] TecnicoPermissions =
    [
        "assets.view", "assignments.manage", "assistant.tickets.propose", "assistant.use", "components.manage", "history.view",
        "incidents.create", "incidents.resolve", "incidents.view", "locations.view", "maintenance.manage",
        "maintenance.view", "notifications.use", "software.manage", "tickets.create", "tickets.manage", "users.view",
    ];

    private static Task<HttpResponseMessage> AssignAsync(MaintenanceEnv env, long userId, string role, int expectedVersion, string? token = null)
        => env.SendAsync(HttpMethod.Put, $"/api/users/{userId}/role", new { role, expectedVersion }, token);

    private static Task<int> VersionAsync(MaintenanceEnv env, long userId)
        => env.Db.ScalarAsync<int>($"SELECT version FROM inventario.app_users WHERE user_id = {userId}");

    private static Task<string> RoleAsync(MaintenanceEnv env, long userId)
        => env.Db.ScalarAsync<string>($"SELECT r.code FROM inventario.app_users u JOIN inventario.roles r USING (role_id) WHERE u.user_id = {userId}");

    [DockerFact]
    public async Task Tecnico_TienePermisosFijos_Exactos_Y_Admin_LosNuevos()
    {
        await using var env = await CreateEnvAsync();

        var tecnico = await env.Db.ScalarAsync<string>("""
            SELECT string_agg(p.code, ',' ORDER BY p.code) FROM inventario.role_permissions rp
            JOIN inventario.roles r USING (role_id) JOIN inventario.permissions p USING (permission_id)
            WHERE r.code = 'TECNICO' AND NOT p.is_deleted
            """);
        Assert.Equal(string.Join(',', TecnicoPermissions.Order(StringComparer.Ordinal)), tecnico);

        var admin = await env.Db.ScalarAsync<long>("""
            SELECT count(*) FROM inventario.role_permissions rp
            JOIN inventario.roles r USING (role_id) JOIN inventario.permissions p USING (permission_id)
            WHERE r.code = 'ADMIN' AND p.code IN ('users.import', 'users.roles.assign')
            """);
        Assert.Equal(2, admin);
    }

    [DockerFact]
    public async Task SinUsersRolesAssign_403_EnListaYAsignacion_Y_SinUsersImport_403_EnDirectorio()
    {
        await using var env = await CreateEnvAsync();
        var (tecnicoToken, _) = await env.CreateUserAsync("ur_tec403", "TECNICO");
        var (generalToken, generalId) = await env.CreateUserAsync("ur_gen403", "USUARIO_GENERAL");

        foreach (var token in new[] { tecnicoToken, generalToken })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await AssignAsync(env, generalId, "TECNICO", 1, token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await env.SendAsync(HttpMethod.Get, "/api/users/accounts", null, token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await env.SendAsync(HttpMethod.Get, "/api/users/directory?q=ana", null, token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await env.PostAsync($"/api/users/directory/{Guid.NewGuid()}/import", null, token)).StatusCode);
        }

        Assert.Equal("USUARIO_GENERAL", await RoleAsync(env, generalId));
        // El ADMIN sí pasa la política del directorio (sin LoginControl configurado falla después, no con 403).
        Assert.NotEqual(HttpStatusCode.Forbidden, (await env.SendAsync(HttpMethod.Get, "/api/users/directory?q=ana")).StatusCode);
    }

    [DockerFact]
    public async Task Admin_AsignaTecnico_Audita_Y_LaSesionAbiertaSeInvalida_Y_VuelveAUsuarioGeneral()
    {
        await using var env = await CreateEnvAsync();
        var (token, userId) = await env.CreateUserAsync("ur_asigna", "USUARIO_GENERAL");
        // Sesión abierta con el rol anterior (queda en la caché de validación de sesión).
        Assert.Equal(HttpStatusCode.OK, (await env.SendAsync(HttpMethod.Get, "/api/auth/me", null, token)).StatusCode);

        var response = await AssignAsync(env, userId, "TECNICO", await VersionAsync(env, userId));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await MaintenanceEnv.ReadAsync(response);
        Assert.Equal("TECNICO", body.GetProperty("roleCode").GetString());
        Assert.Equal(await VersionAsync(env, userId), body.GetProperty("version").GetInt32());
        Assert.Equal("TECNICO", await RoleAsync(env, userId));
        Assert.Equal(1, await env.AuditCountAsync("app_users", userId, "UPDATE"));
        Assert.Equal("USUARIO_GENERAL|TECNICO", await env.Db.ScalarAsync<string>($"""
            SELECT (old_data ->> 'Role') || '|' || (new_data ->> 'Role') FROM inventario.audit_log
            WHERE table_name = 'app_users' AND record_id = {userId} AND action = 'UPDATE'
            """));
        // El token con el rol viejo deja de servir de inmediato (sin esperar la caché de 30 s).
        Assert.Equal(HttpStatusCode.Unauthorized, (await env.SendAsync(HttpMethod.Get, "/api/auth/me", null, token)).StatusCode);

        var back = await AssignAsync(env, userId, "USUARIO_GENERAL", await VersionAsync(env, userId));
        Assert.Equal(HttpStatusCode.OK, back.StatusCode);
        Assert.Equal("USUARIO_GENERAL", await RoleAsync(env, userId));
        Assert.Equal(2, await env.AuditCountAsync("app_users", userId, "UPDATE"));
    }

    [DockerFact]
    public async Task MismoRol_NoAudita_Y_VersionVieja_409()
    {
        await using var env = await CreateEnvAsync();
        var (_, userId) = await env.CreateUserAsync("ur_version", "USUARIO_GENERAL");
        var version = await VersionAsync(env, userId);

        Assert.Equal(HttpStatusCode.OK, (await AssignAsync(env, userId, "USUARIO_GENERAL", version)).StatusCode);
        Assert.Equal(0, await env.AuditCountAsync("app_users", userId, "UPDATE"));
        Assert.Equal(version, await VersionAsync(env, userId));

        Assert.Equal(HttpStatusCode.Conflict, (await AssignAsync(env, userId, "USUARIO_GENERAL", version + 5)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await AssignAsync(env, userId, "TECNICO", version + 5)).StatusCode);
        Assert.Equal("USUARIO_GENERAL", await RoleAsync(env, userId));
        Assert.Equal(0, await env.AuditCountAsync("app_users", userId, "UPDATE"));
    }

    [DockerFact]
    public async Task NoSeAsignaAdmin_NiSeTocaAUnAdmin_NiAUnoMismo_400()
    {
        await using var env = await CreateEnvAsync();
        var (_, general) = await env.CreateUserAsync("ur_gen400", "USUARIO_GENERAL");
        var (_, otroAdmin) = await env.CreateUserAsync("ur_adm400", "ADMIN");

        var asAdmin = await AssignAsync(env, general, "ADMIN", await VersionAsync(env, general));
        Assert.Equal(HttpStatusCode.BadRequest, asAdmin.StatusCode);

        var onAdmin = await AssignAsync(env, otroAdmin, "TECNICO", await VersionAsync(env, otroAdmin));
        Assert.Equal(HttpStatusCode.BadRequest, onAdmin.StatusCode);
        Assert.Contains("ADMIN_EMAILS", await onAdmin.Content.ReadAsStringAsync());

        var self = await AssignAsync(env, env.AdminId, "TECNICO", await VersionAsync(env, env.AdminId));
        Assert.Equal(HttpStatusCode.BadRequest, self.StatusCode);
        Assert.Contains("propia cuenta", await self.Content.ReadAsStringAsync());

        Assert.Equal(("USUARIO_GENERAL", "ADMIN", "ADMIN"),
            (await RoleAsync(env, general), await RoleAsync(env, otroAdmin), await RoleAsync(env, env.AdminId)));
        Assert.Equal(0, await env.Db.ScalarAsync<long>("SELECT count(*) FROM inventario.audit_log WHERE table_name = 'app_users' AND action = 'UPDATE'"));
    }

    [DockerFact]
    public async Task UsuarioInexistente_404_Y_Borrado_400()
    {
        await using var env = await CreateEnvAsync();
        var (_, borrado) = await env.CreateUserAsync("ur_borrado", "USUARIO_GENERAL");
        var version = await VersionAsync(env, borrado);
        await env.Db.ExecuteAsync($"UPDATE inventario.app_users SET is_deleted = true, deleted_at = now() WHERE user_id = {borrado}");

        Assert.Equal(HttpStatusCode.NotFound, (await AssignAsync(env, 987654321, "TECNICO", 1)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await AssignAsync(env, borrado, "TECNICO", version + 1)).StatusCode);
    }

    [DockerFact]
    public async Task Cuentas_PaginadasYBuscables_AdminSinSelector()
    {
        await using var env = await CreateEnvAsync();
        var (_, general) = await env.CreateUserAsync("ur_lista_gen", "USUARIO_GENERAL");
        var (_, admin) = await env.CreateUserAsync("ur_lista_adm", "ADMIN");

        var response = await env.SendAsync(HttpMethod.Get, "/api/users/accounts?search=ur_lista&pageNumber=1&pageSize=1");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = await MaintenanceEnv.ReadAsync(response);
        Assert.Equal(2, page.GetProperty("totalCount").GetInt32());
        Assert.Single(page.GetProperty("items").EnumerateArray());

        var all = await MaintenanceEnv.ReadAsync(await env.SendAsync(HttpMethod.Get, "/api/users/accounts?search=ur_lista"));
        var rows = all.GetProperty("items").EnumerateArray().ToDictionary(r => r.GetProperty("userId").GetInt64());
        Assert.True(rows[general].GetProperty("canAssignRole").GetBoolean());
        Assert.False(rows[admin].GetProperty("canAssignRole").GetBoolean());
        Assert.Equal("ur_lista_gen@test.local", rows[general].GetProperty("email").GetString());

        // También busca por correo.
        var byEmail = await MaintenanceEnv.ReadAsync(await env.SendAsync(HttpMethod.Get, "/api/users/accounts?search=ur_lista_gen@test"));
        Assert.Equal(general, Assert.Single(byEmail.GetProperty("items").EnumerateArray()).GetProperty("userId").GetInt64());
    }

    [DockerFact]
    public async Task Tecnico_VeTicketsAjenos_Y_UsuarioGeneral_NoVeLosDeOtro()
    {
        await using var env = await CreateEnvAsync();
        var (tecnicoToken, _) = await env.CreateUserAsync("ur_tk_tec", "TECNICO");
        var (autorToken, _) = await env.CreateUserAsync("ur_tk_autor", "USUARIO_GENERAL");
        var (otroToken, _) = await env.CreateUserAsync("ur_tk_otro", "USUARIO_GENERAL");
        var categoryId = await env.Db.ScalarAsync<long>("SELECT ticket_category_id FROM inventario.ticket_categories ORDER BY 1 LIMIT 1");

        var created = await env.PostAsync("/api/tickets", new { categoryId, title = "Sin red en el aula", description = "Prueba" }, autorToken);
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
        var ticketId = (await MaintenanceEnv.ReadAsync(created)).GetProperty("ticketId").GetInt64();

        Assert.Equal(HttpStatusCode.OK, (await env.SendAsync(HttpMethod.Get, $"/api/tickets/{ticketId}", null, tecnicoToken)).StatusCode);
        var list = await MaintenanceEnv.ReadAsync(await env.SendAsync(HttpMethod.Get, "/api/tickets?pageSize=100", null, tecnicoToken));
        Assert.Contains(list.GetProperty("items").EnumerateArray(), t => t.GetProperty("ticketId").GetInt64() == ticketId);
        var comment = await env.PostAsync($"/api/tickets/{ticketId}/comments", new { body = "Voy en camino" }, tecnicoToken);
        Assert.True(comment.IsSuccessStatusCode, await comment.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NotFound,
            (await env.PostAsync($"/api/tickets/{ticketId}/comments", new { body = "Hola" }, otroToken)).StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await env.SendAsync(HttpMethod.Get, $"/api/tickets/{ticketId}", null, otroToken)).StatusCode);
        var otherList = await MaintenanceEnv.ReadAsync(await env.SendAsync(HttpMethod.Get, "/api/tickets?pageSize=100", null, otroToken));
        Assert.DoesNotContain(otherList.GetProperty("items").EnumerateArray(), t => t.GetProperty("ticketId").GetInt64() == ticketId);
    }

    [DockerFact]
    public async Task SelectoresDeTecnico_IncluyenAdminYTecnico_NoUsuarioGeneral()
    {
        await using var env = await CreateEnvAsync();
        var (_, tecnico) = await env.CreateUserAsync("ur_sel_tec", "TECNICO");
        var (_, general) = await env.CreateUserAsync("ur_sel_gen", "USUARIO_GENERAL");

        foreach (var permission in new[] { "tickets.manage", "incidents.resolve", "maintenance.manage" })
        {
            var ids = (await MaintenanceEnv.ReadAsync(await env.SendAsync(HttpMethod.Get, $"/api/users?permission={permission}")))
                .EnumerateArray().Select(u => u.GetProperty("userId").GetInt64()).ToHashSet();
            Assert.Contains(tecnico, ids);
            Assert.Contains(env.AdminId, ids);
            Assert.DoesNotContain(general, ids);
        }

        var technicians = (await MaintenanceEnv.ReadAsync(await env.SendAsync(HttpMethod.Get, "/api/maintenance/technicians")))
            .EnumerateArray().Select(u => u.GetProperty("id").GetInt64()).ToHashSet();
        Assert.Contains(tecnico, technicians);
        Assert.DoesNotContain(general, technicians);
    }
}
