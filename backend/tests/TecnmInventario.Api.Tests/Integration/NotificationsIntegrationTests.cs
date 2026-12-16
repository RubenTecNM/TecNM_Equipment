using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TecnmInventario.Api.Common.Behaviors;
using TecnmInventario.Api.Common.Notifications;
using TecnmInventario.Api.Modules.Notifications;

namespace TecnmInventario.Api.Tests.Integration;

/// <summary>
/// Avisos por usuario: esquema/permiso, API propia, emisión desde tickets e incidentes,
/// transacción revertida y revisor horario. HTTP real + PostgreSQL real (Testcontainers).
/// </summary>
[Trait("Category", "Integration")]
public sealed class NotificationsIntegrationTests : MaintenanceTestBase
{
    public NotificationsIntegrationTests(PostgresContainerFixture fixture)
        : base(fixture) { }

    private static async Task<JsonDocument> JsonAsync(HttpResponseMessage response)
        => JsonDocument.Parse(await response.Content.ReadAsStringAsync());

    private static Task<long> CountAsync(MaintenanceEnv env, long userId, string type)
        => env.Db.ScalarAsync<long>(
            $"SELECT count(*) FROM inventario.notifications WHERE user_id = {userId} AND type = '{type}' AND NOT is_deleted");

    [DockerFact]
    public async Task Tabla_tiene_columnas_y_permiso_en_los_tres_roles()
    {
        await using var env = await CreateEnvAsync();

        var columns = await env.Db.ScalarAsync<long>("""
            SELECT count(*) FROM information_schema.columns
            WHERE table_schema = 'inventario' AND table_name = 'notifications'
              AND column_name IN ('notification_id','user_id','type','title','body','link','entity_type','entity_id',
                                  'dedupe_key','read_at','created_at','created_by','updated_at','updated_by',
                                  'is_active','is_deleted','deleted_at','deleted_by','version')
            """);
        Assert.Equal(19, columns);

        var roles = await env.Db.ScalarAsync<long>("""
            SELECT count(DISTINCT r.code) FROM inventario.role_permissions rp
            JOIN inventario.roles r ON r.role_id = rp.role_id
            JOIN inventario.permissions p ON p.permission_id = rp.permission_id
            WHERE p.code = 'notifications.use' AND r.code IN ('ADMIN','TECNICO','USUARIO_GENERAL')
            """);
        Assert.Equal(3, roles);
    }

    [DockerFact]
    public async Task Lista_solo_propias_agrupa_y_marcar_ajena_da_404()
    {
        await using var env = await CreateEnvAsync();
        var (tokenA, userA) = await env.CreateUserAsync("ntf_a", "USUARIO_GENERAL");
        var (_, userB) = await env.CreateUserAsync("ntf_b", "USUARIO_GENERAL");

        var ownId = await env.Db.ScalarAsync<long>($"""
            INSERT INTO inventario.notifications (user_id, type, title, body, created_at, updated_at, version, created_by, updated_by)
            VALUES ({userA}, 'ticket.assigned', 'Ticket asignado', 'Aviso de A', now(), now(), 1, {userA}, {userA})
            RETURNING notification_id
            """);
        var secondId = await env.Db.ScalarAsync<long>($"""
            INSERT INTO inventario.notifications (user_id, type, title, created_at, updated_at, version, created_by, updated_by)
            VALUES ({userA}, 'ticket.resolved', 'Ticket resuelto', now(), now(), 1, {userA}, {userA})
            RETURNING notification_id
            """);
        var foreignId = await env.Db.ScalarAsync<long>($"""
            INSERT INTO inventario.notifications (user_id, type, title, created_at, updated_at, version, created_by, updated_by)
            VALUES ({userB}, 'ticket.assigned', 'Ajeno', now(), now(), 1, {userB}, {userB})
            RETURNING notification_id
            """);

        var list = await env.SendAsync(HttpMethod.Get, "/api/notifications", null, tokenA);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        using var doc = await JsonAsync(list);
        var root = doc.RootElement;
        Assert.Equal(2, root.GetProperty("totalCount").GetInt32());
        Assert.All(root.GetProperty("items").EnumerateArray(),
            i => Assert.NotEqual("Ajeno", i.GetProperty("title").GetString()));
        var groups = root.GetProperty("groups").EnumerateArray().ToList();
        Assert.Equal(2, groups.Count);
        Assert.All(groups, g => Assert.Equal(1, g.GetProperty("unread").GetInt32()));

        var foreign = await env.PostAsync($"/api/notifications/{foreignId}/read", null, tokenA);
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);

        var own = await env.PostAsync($"/api/notifications/{ownId}/read", null, tokenA);
        Assert.Equal(HttpStatusCode.NoContent, own.StatusCode);

        var count = await env.SendAsync(HttpMethod.Get, "/api/notifications/unread-count", null, tokenA);
        using var countDoc = await JsonAsync(count);
        Assert.Equal(1, countDoc.RootElement.GetProperty("unread").GetInt32());

        var readAll = await env.PostAsync("/api/notifications/read-all?type=ticket.resolved", null, tokenA);
        Assert.Equal(HttpStatusCode.OK, readAll.StatusCode);
        using var allDoc = await JsonAsync(readAll);
        Assert.Equal(1, allDoc.RootElement.GetProperty("marked").GetInt32());
        Assert.Equal(2, await env.Db.ScalarAsync<long>($"SELECT count(*) FROM inventario.notifications WHERE notification_id IN ({ownId}, {secondId}) AND read_at IS NOT NULL"));
    }

    [DockerFact]
    public async Task Sin_permiso_403_generico_y_sin_sesion_401()
    {
        await using var env = await CreateEnvAsync();
        await env.Db.ExecuteAsync("INSERT INTO inventario.roles (code, name) VALUES ('SIN_AVISOS', 'Sin avisos') ON CONFLICT (code) DO NOTHING");
        var (token, _) = await env.CreateUserAsync("ntf_sin", "SIN_AVISOS");

        var forbidden = await env.SendAsync(HttpMethod.Get, "/api/notifications", null, token);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        var body = await forbidden.Content.ReadAsStringAsync();
        Assert.Contains("No tienes permiso para realizar esta acción.", body);
        Assert.DoesNotContain("notifications.use", body);

        var anonymous = await env.Client.GetAsync("/api/notifications");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
    }

    [DockerFact]
    public async Task Emite_avisos_de_ticket_a_los_destinatarios_correctos()
    {
        await using var env = await CreateEnvAsync();
        var (generalToken, generalId) = await env.CreateUserAsync("ntf_cuenta", "USUARIO_GENERAL");
        var (techToken, techId) = await env.CreateUserAsync("ntf_tecnico", "TECNICO");
        var categoryId = await env.Db.ScalarAsync<long>("SELECT ticket_category_id FROM inventario.ticket_categories ORDER BY 1 LIMIT 1");

        var created = await env.PostAsync("/api/tickets", new { categoryId, title = "Sin red en el aula" }, generalToken);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var createdDoc = await JsonAsync(created);
        var ticketId = createdDoc.RootElement.GetProperty("ticketId").GetInt64();

        // ticket.created: al técnico con tickets.manage, no al ADMIN ni al solicitante.
        Assert.Equal(1, await CountAsync(env, techId, NotificationTypes.TicketCreated));
        Assert.Equal(0, await CountAsync(env, env.AdminId, NotificationTypes.TicketCreated));
        Assert.Equal(0, await CountAsync(env, generalId, NotificationTypes.TicketCreated));

        var assigned = await env.SendAsync(HttpMethod.Put, $"/api/tickets/{ticketId}/assignment?expectedVersion=1",
            new { assignedToUserId = techId });
        Assert.Equal(HttpStatusCode.OK, assigned.StatusCode);
        Assert.Equal(1, await CountAsync(env, techId, NotificationTypes.TicketAssigned));
        Assert.Equal(1, await CountAsync(env, generalId, NotificationTypes.TicketAssigned));

        // Comentario interno del técnico: no avisa al solicitante ni a sí mismo.
        var internalComment = await env.PostAsync($"/api/tickets/{ticketId}/comments",
            new { body = "Nota interna del técnico", isInternal = true }, techToken);
        Assert.Equal(HttpStatusCode.OK, internalComment.StatusCode);
        Assert.Equal(0, await CountAsync(env, generalId, NotificationTypes.TicketCommented));

        // Comentario normal del solicitante: avisa al asignado.
        var comment = await env.PostAsync($"/api/tickets/{ticketId}/comments",
            new { body = "Sigo sin conexión", isInternal = false }, generalToken);
        Assert.Equal(HttpStatusCode.OK, comment.StatusCode);
        Assert.Equal(1, await CountAsync(env, techId, NotificationTypes.TicketCommented));

        var resolve = await env.SendAsync(HttpMethod.Post, $"/api/tickets/{ticketId}/resolve?expectedVersion=2",
            new { resolution = "Se cambió el cable de red" }, techToken);
        Assert.Equal(HttpStatusCode.OK, resolve.StatusCode);
        Assert.Equal(1, await CountAsync(env, generalId, NotificationTypes.TicketResolved));
        Assert.Equal(0, await CountAsync(env, techId, NotificationTypes.TicketResolved));
    }

    [DockerFact]
    public async Task Incidente_avisa_al_portador_del_equipo()
    {
        await using var env = await CreateEnvAsync();
        var (_, holderId) = await env.CreateUserAsync("ntf_portador", "USUARIO_GENERAL");
        var assetId = await env.InsertAssetAsync("ASIGNADO");
        await env.Db.ExecuteAsync($"""
            INSERT INTO inventario.asset_assignments (asset_id, assigned_to, assignment_type_id)
            SELECT {assetId}, {holderId}, assignment_type_id FROM inventario.assignment_types WHERE code = 'PERSONAL'
            """);

        var incident = await env.CreateIncidentAsync(assetId);

        Assert.True(incident > 0);
        Assert.Equal(1, await CountAsync(env, holderId, NotificationTypes.IncidentCreated));
        Assert.Equal(0, await CountAsync(env, env.AdminId, NotificationTypes.IncidentCreated));
    }

    [DockerFact]
    public async Task Aviso_en_transaccion_revertida_no_queda()
    {
        await using var env = await CreateEnvAsync();
        var (_, holderId) = await env.CreateUserAsync("ntf_rollback", "USUARIO_GENERAL");
        var assetId = await env.InsertAssetAsync("ASIGNADO");
        await env.Db.ExecuteAsync($"""
            INSERT INTO inventario.asset_assignments (asset_id, assigned_to, assignment_type_id)
            SELECT {assetId}, {holderId}, assignment_type_id FROM inventario.assignment_types WHERE code = 'PERSONAL'
            """);

        await using var scope = env.Services.CreateAsyncScope();
        var runner = scope.ServiceProvider.GetRequiredService<ITransactionRunner>();
        var notifier = scope.ServiceProvider.GetRequiredService<INotifier>();

        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(async () =>
        {
            await notifier.AddAsync(
                NotificationTypes.AssetAssigned,
                new NotificationContext(null, AssetId: assetId),
                "Se te asignó un equipo", "Rollback", "/my-assets", default);
            throw new InvalidOperationException("fallo simulado después del aviso");
        }, default));

        Assert.Equal(0, await env.Db.ScalarAsync<long>(
            $"SELECT count(*) FROM inventario.notifications WHERE user_id = {holderId} AND type = '{NotificationTypes.AssetAssigned}'"));
    }

    [DockerFact]
    public async Task Revisor_genera_avisos_sin_duplicar_y_oculta_leidos_viejos()
    {
        await using var env = await CreateEnvAsync();
        var (_, requesterId) = await env.CreateUserAsync("ntf_revisor", "USUARIO_GENERAL");
        var categoryId = await env.Db.ScalarAsync<long>("SELECT ticket_category_id FROM inventario.ticket_categories ORDER BY 1 LIMIT 1");
        var priorityId = await env.Db.ScalarAsync<long>("SELECT incident_priority_id FROM inventario.incident_priorities WHERE code = 'MEDIA'");

        var ticketId = await env.Db.ScalarAsync<long>($"""
            INSERT INTO inventario.tickets (requester_id, ticket_category_id, incident_priority_id, status, title, created_at, updated_at, version)
            VALUES ({requesterId}, {categoryId}, {priorityId}, 'ABIERTO', 'Ticket viejo sin asignar', now() - interval '5 hours', now() - interval '5 hours', 1)
            RETURNING ticket_id
            """);

        var oldRead = await env.Db.ScalarAsync<long>($"""
            INSERT INTO inventario.notifications (user_id, type, title, read_at, created_at, updated_at, version, created_by, updated_by)
            VALUES ({env.AdminId}, 'ticket.assigned', 'Leído viejo', now() - interval '100 days', now() - interval '100 days', now() - interval '100 days', 1, {env.AdminId}, {env.AdminId})
            RETURNING notification_id
            """);
        var oldUnread = await env.Db.ScalarAsync<long>($"""
            INSERT INTO inventario.notifications (user_id, type, title, created_at, updated_at, version, created_by, updated_by)
            VALUES ({env.AdminId}, 'ticket.assigned', 'Sin leer viejo', now() - interval '100 days', now() - interval '100 days', 1, {env.AdminId}, {env.AdminId})
            RETURNING notification_id
            """);

        await using var scope = env.Services.CreateAsyncScope();
        var sweep = scope.ServiceProvider.GetRequiredService<NotificationsSweep>();
        var now = DateTimeOffset.UtcNow;

        var first = await sweep.RunOnceAsync(now, default);
        Assert.True(first >= 1, "Debe crear al menos el aviso de ticket sin asignar");
        Assert.Equal(1, await env.Db.ScalarAsync<long>(
            $"SELECT count(*) FROM inventario.notifications WHERE type = '{NotificationTypes.TicketUnassigned}' AND entity_id = {ticketId} AND user_id = {env.AdminId}"));

        var second = await sweep.RunOnceAsync(now, default);
        Assert.Equal(0, second);
        Assert.Equal(1, await env.Db.ScalarAsync<long>(
            $"SELECT count(*) FROM inventario.notifications WHERE type = '{NotificationTypes.TicketUnassigned}' AND entity_id = {ticketId} AND user_id = {env.AdminId}"));

        Assert.True(await env.Db.ScalarAsync<bool>($"SELECT is_deleted FROM inventario.notifications WHERE notification_id = {oldRead}"));
        Assert.False(await env.Db.ScalarAsync<bool>($"SELECT is_deleted FROM inventario.notifications WHERE notification_id = {oldUnread}"));
    }

    private static async Task<long> InsertAssignedAssetAsync(MaintenanceEnv env, long holderId)
    {
        var assetId = await env.InsertAssetAsync("ASIGNADO");
        await env.Db.ExecuteAsync($"""
            INSERT INTO inventario.asset_assignments (asset_id, assigned_to, assignment_type_id)
            SELECT {assetId}, {holderId}, assignment_type_id FROM inventario.assignment_types WHERE code = 'PERSONAL'
            """);
        return assetId;
    }

    [DockerFact]
    public async Task Asignar_avisa_equipo_y_vale_pendiente_con_enlace_permitido()
    {
        await using var env = await CreateEnvAsync();
        var (_, holderId) = await env.CreateUserAsync("ntf_asignado", "USUARIO_GENERAL");
        var assetId = await env.InsertAssetAsync();

        var response = await env.PostAsync(
            $"/api/assets/{assetId}/assignments?expectedVersion={await env.AssetVersionAsync(assetId)}",
            new
            {
                assignedTo = holderId,
                assignmentTypeId = await env.Db.ScalarAsync<long>(
                    "SELECT assignment_type_id FROM inventario.assignment_types WHERE code = 'PERSONAL'")
            });

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Equal(1, await CountAsync(env, holderId, NotificationTypes.AssetAssigned));
        Assert.Equal(1, await CountAsync(env, holderId, NotificationTypes.VoucherPending));
        Assert.Equal(2, await env.Db.ScalarAsync<long>(
            $"SELECT count(*) FROM inventario.notifications WHERE user_id = {holderId} AND link = '/my-assets'"));
    }

    [DockerFact]
    public async Task Mantenimiento_con_descripcion_larga_no_falla_por_el_aviso()
    {
        await using var env = await CreateEnvAsync();
        var (_, holderId) = await env.CreateUserAsync("ntf_mant", "USUARIO_GENERAL");
        var assetId = await InsertAssignedAssetAsync(env, holderId);

        var response = await env.PostAsync("/api/maintenance", new
        {
            assetId,
            maintenanceTypeId = env.TypeId,
            scheduledAt = DateTime.UtcNow.AddDays(7),
            description = new string('x', 4000)
        });

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Equal(500, await env.Db.ScalarAsync<int>(
            $"SELECT length(body) FROM inventario.notifications WHERE user_id = {holderId} AND type = '{NotificationTypes.MaintenanceScheduled}'"));
    }

    [DockerFact]
    public async Task Cambio_de_piezas_avisa_vale_pendiente_al_completar()
    {
        await using var env = await CreateEnvAsync();
        var (_, holderId) = await env.CreateUserAsync("ntf_piezas", "USUARIO_GENERAL");
        var assetId = await InsertAssignedAssetAsync(env, holderId);
        var assignmentId = await env.Db.ScalarAsync<long>(
            $"SELECT asset_assignment_id FROM inventario.asset_assignments WHERE asset_id = {assetId}");
        var issued = await env.PostAsync($"/api/assets/{assetId}/assignments/{assignmentId}/vouchers");
        Assert.True(issued.IsSuccessStatusCode, await issued.Content.ReadAsStringAsync());
        Assert.Equal(1, await CountAsync(env, holderId, NotificationTypes.VoucherPending));

        var started = await env.StartDirectAsync(assetId);
        Assert.True(started.IsSuccessStatusCode, await started.Content.ReadAsStringAsync());
        var recordId = (await MaintenanceEnv.ReadAsync(started)).GetProperty("maintenanceRecordId").GetInt64();
        await env.Db.ExecuteAsync($"""
            INSERT INTO inventario.asset_components (asset_id, component_type_id, description, installed_at)
            SELECT {assetId}, component_type_id, '16 GB DDR4', now() FROM inventario.component_types WHERE code = 'RAM'
            """);

        var completed = await env.CompleteAsync(recordId, 0, new
        {
            expectedVersion = await env.RecordVersionAsync(recordId),
            description = "Se agregó RAM"
        });
        Assert.True(completed.IsSuccessStatusCode, await completed.Content.ReadAsStringAsync());
        Assert.Equal(2, await CountAsync(env, holderId, NotificationTypes.VoucherPending));
        Assert.Equal(1, await CountAsync(env, holderId, NotificationTypes.MaintenanceCompleted));
    }

    [DockerFact]
    public async Task Cerrar_conteo_manda_resumen_a_ADMIN_y_a_cada_quien_lo_suyo()
    {
        await using var env = await CreateEnvAsync();
        var (_, counterId) = await env.CreateUserAsync("ntf_conteo", "TECNICO");
        var (_, otherAdminId) = await env.CreateUserAsync("ntf_admin2", "ADMIN");
        var sessionId = await env.Db.ScalarAsync<long>($"""
            INSERT INTO inventario.inventory_sessions (name, status, created_by)
            VALUES ('Conteo ficticio', 'abierta', {env.AdminId})
            RETURNING inventory_session_id
            """);
        // Dos faltantes que revisó la persona contadora y uno sin revisar (lo marca el cierre).
        foreach (var seen in new[] { true, true, false })
        {
            var assetId = await env.InsertAssetAsync();
            await env.Db.ExecuteAsync($"""
                INSERT INTO inventario.inventory_records (inventory_session_id, asset_id, found, checked_by, checked_at)
                VALUES ({sessionId}, {assetId}, false, {(seen ? counterId.ToString() : "NULL")}, {(seen ? "now()" : "NULL")})
                """);
        }

        var version = await env.Db.ScalarAsync<int>(
            $"SELECT version FROM inventario.inventory_sessions WHERE inventory_session_id = {sessionId}");
        var closed = await env.PostAsync($"/api/inventory-sessions/{sessionId}/close?expectedVersion={version}", new { expectedVersion = version });
        Assert.True(closed.IsSuccessStatusCode, await closed.Content.ReadAsStringAsync());

        Task<string> BodyAsync(long userId) => env.Db.ScalarAsync<string>(
            $"SELECT body FROM inventario.notifications WHERE user_id = {userId} AND type = '{NotificationTypes.InventoryDifferences}'");
        Assert.Contains(": 3 equipo(s)", await BodyAsync(otherAdminId));
        Assert.Contains(": 2 equipo(s)", await BodyAsync(counterId));
        Assert.Equal(0, await CountAsync(env, env.AdminId, NotificationTypes.InventoryDifferences));
    }

    [DockerFact]
    public async Task Ciclo_de_incidente_avisa_a_tecnico_y_portador()
    {
        await using var env = await CreateEnvAsync();
        var (_, holderId) = await env.CreateUserAsync("ntf_inc_portador", "USUARIO_GENERAL");
        var (_, techId) = await env.CreateUserAsync("ntf_inc_tecnico", "TECNICO");
        var assetId = await InsertAssignedAssetAsync(env, holderId);
        var incidentId = await env.CreateIncidentAsync(assetId);

        var assigned = await env.SendAsync(HttpMethod.Put,
            $"/api/incidents/{incidentId}/assignment?expectedVersion={await env.IncidentVersionAsync(incidentId)}",
            new { assignedToUserId = techId });
        Assert.True(assigned.IsSuccessStatusCode, await assigned.Content.ReadAsStringAsync());
        Assert.Equal(1, await CountAsync(env, techId, NotificationTypes.IncidentAssigned));
        Assert.Equal(0, await CountAsync(env, holderId, NotificationTypes.IncidentAssigned));

        await env.IncidentToRepairAsync(incidentId);
        Assert.Equal(1, await CountAsync(env, holderId, NotificationTypes.IncidentStatus));

        Assert.True((await env.ResolveIncidentAsync(incidentId)).IsSuccessStatusCode);
        Assert.Equal(1, await CountAsync(env, holderId, NotificationTypes.IncidentResolved));
        Assert.Equal(1, await CountAsync(env, techId, NotificationTypes.IncidentResolved));

        // Cada quien recibe un enlace que sí puede abrir.
        Assert.Equal("/my-assets", await env.Db.ScalarAsync<string>(
            $"SELECT DISTINCT link FROM inventario.notifications WHERE user_id = {holderId}"));
        Assert.Equal($"/incidents/{incidentId}", await env.Db.ScalarAsync<string>(
            $"SELECT DISTINCT link FROM inventario.notifications WHERE user_id = {techId}"));
    }

    [DockerFact]
    public async Task Firmar_vale_avisa_a_quien_lo_emitio()
    {
        await using var env = await CreateEnvAsync();
        var (holderToken, holderId) = await env.CreateUserAsync("ntf_firma", "USUARIO_GENERAL");
        var assetId = await InsertAssignedAssetAsync(env, holderId);
        var assignmentId = await env.Db.ScalarAsync<long>(
            $"SELECT asset_assignment_id FROM inventario.asset_assignments WHERE asset_id = {assetId}");
        Assert.True((await env.PostAsync($"/api/assets/{assetId}/assignments/{assignmentId}/vouchers")).IsSuccessStatusCode);
        var voucherId = await env.Db.ScalarAsync<long>("SELECT custody_voucher_id FROM inventario.custody_vouchers");
        var version = await env.Db.ScalarAsync<int>("SELECT version FROM inventario.custody_vouchers");

        var signed = await env.PostAsync($"/api/custody-vouchers/{voucherId}/sign", new
        {
            expectedVersion = version,
            signaturePngBase64 = Convert.ToBase64String(TestPng.Create(200, 80, stroke: true))
        }, holderToken);

        Assert.True(signed.IsSuccessStatusCode, await signed.Content.ReadAsStringAsync());
        Assert.Equal($"/assets/{assetId}", await env.Db.ScalarAsync<string>(
            $"SELECT link FROM inventario.notifications WHERE user_id = {env.AdminId} AND type = '{NotificationTypes.VoucherSigned}'"));
        Assert.Equal(0, await CountAsync(env, holderId, NotificationTypes.VoucherSigned));
    }

    [DockerFact]
    public async Task Cambio_de_rol_avisa_a_los_demas_ADMIN()
    {
        await using var env = await CreateEnvAsync();
        var (_, userId) = await env.CreateUserAsync("ntf_rol", "USUARIO_GENERAL");
        var (_, otherAdminId) = await env.CreateUserAsync("ntf_rol_admin", "ADMIN");
        var version = await env.Db.ScalarAsync<int>($"SELECT version FROM inventario.app_users WHERE user_id = {userId}");

        var changed = await env.SendAsync(HttpMethod.Put, $"/api/users/{userId}/role",
            new { role = "TECNICO", expectedVersion = version });

        Assert.True(changed.IsSuccessStatusCode, await changed.Content.ReadAsStringAsync());
        Assert.Equal(1, await CountAsync(env, otherAdminId, NotificationTypes.UserRoleChanged));
        Assert.Equal(0, await CountAsync(env, env.AdminId, NotificationTypes.UserRoleChanged));
    }

    /// <summary>
    /// Como el navegador: solo se mandan al hub las cookies cuyo Path lo cubre. WebSocket real contra la API en
    /// memoria; el toque llega a la persona con solo el contador.
    /// </summary>
    [DockerFact]
    public async Task Hub_acepta_la_cookie_de_sesion_y_entrega_el_toque()
    {
        await using var env = await CreateEnvAsync();
        var (_, holderId) = await env.CreateUserAsync("ntf_vivo", "USUARIO_GENERAL");
        var assetId = await InsertAssignedAssetAsync(env, holderId);
        var login = await env.Client.PostAsJsonAsync("/api/auth/login",
            new { usernameOrEmail = "ntf_vivo", password = MaintenanceEnv.Password });
        var origin = new Uri("https://localhost");
        var jar = new CookieContainer();
        foreach (var cookie in login.Headers.GetValues("Set-Cookie"))
            jar.SetCookies(origin, cookie);
        var cookies = jar.GetCookieHeader(new Uri(origin, NotificationsHub.Path));

        using var negotiate = new HttpRequestMessage(HttpMethod.Post, $"{NotificationsHub.Path}/negotiate?negotiateVersion=1");
        negotiate.Headers.Add("Cookie", cookies);
        Assert.Equal(HttpStatusCode.OK, (await env.Client.SendAsync(negotiate)).StatusCode);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var server = (TestServer)env.Services.GetRequiredService<IServer>();
        var ws = server.CreateWebSocketClient();
        ws.ConfigureRequest = r => r.Headers.Cookie = cookies;
        using var socket = await ws.ConnectAsync(new Uri($"wss://localhost{NotificationsHub.Path}"), timeout.Token);
        await socket.SendAsync(Encoding.UTF8.GetBytes("{\"protocol\":\"json\",\"version\":1}\u001e"),
            WebSocketMessageType.Text, true, timeout.Token);
        Assert.Equal("{}\u001e", await ReceiveAsync()); // saludo aceptado: ya está en su grupo

        await env.CreateIncidentAsync(assetId);

        string message;
        do message = await ReceiveAsync();
        while (!message.Contains("unread", StringComparison.Ordinal)); // salta los ping
        Assert.Equal("{\"type\":1,\"target\":\"unread\",\"arguments\":[{\"unread\":1}]}\u001e", message);

        async Task<string> ReceiveAsync()
        {
            var buffer = new byte[4096];
            var result = await socket.ReceiveAsync(buffer.AsMemory(), timeout.Token);
            return Encoding.UTF8.GetString(buffer, 0, result.Count);
        }
    }
}
