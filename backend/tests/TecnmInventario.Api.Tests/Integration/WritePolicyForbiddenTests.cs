using System.Net;
using System.Text.Json;

namespace TecnmInventario.Api.Tests.Integration;

// ═══════════════════════════════════════════════════════════════════════════
// Regla 21: todo endpoint de escritura con [Authorize(Policy = ...)] responde
// 403 genérico a quien no tiene el permiso. USUARIO_GENERAL solo tiene
// tickets.create, locations.view y los permisos del asistente. La autorización corre antes del
// binding, así que ids y cuerpos son de relleno. HTTP + PostgreSQL real.
// ═══════════════════════════════════════════════════════════════════════════

[Trait("Category", "Integration")]
public sealed class WritePolicyForbiddenTests : MaintenanceTestBase
{
    public WritePolicyForbiddenTests(PostgresContainerFixture fixture)
        : base(fixture) { }

    public static TheoryData<string, string> WriteEndpoints() => new()
    {
        // Tickets (tickets.manage; los de tickets.create los tiene todo rol y se validan en el handler)
        { "PUT", "/api/tickets/1/assignment" },
        { "PATCH", "/api/tickets/1/priority" },
        { "POST", "/api/tickets/1/resolve" },
        { "PUT", "/api/tickets/1/incident" },
        // Software (software.manage)
        { "POST", "/api/assets/1/software" },
        { "POST", "/api/assets/1/software/1/uninstall" },
        { "POST", "/api/assets/1/os" },
        { "POST", "/api/software" },
        { "PUT", "/api/software/1" },
        { "DELETE", "/api/software/1" },
        { "POST", "/api/software/licenses" },
        { "PUT", "/api/software/licenses/1" },
        { "DELETE", "/api/software/licenses/1" },
        { "POST", "/api/software/licenses/1/assignments" },
        { "POST", "/api/software/licenses/assignments/1/end" },
        // Components (components.manage)
        { "POST", "/api/assets/1/components" },
        { "POST", "/api/assets/1/components/1/replace" },
        { "POST", "/api/assets/1/components/1/remove" },
        { "PUT", "/api/assets/1/components/1" },
        { "DELETE", "/api/assets/1/components/1" },
        // Inventory (inventory.manage)
        { "POST", "/api/inventory-sessions" },
        { "POST", "/api/inventory-sessions/1/scan" },
        { "POST", "/api/inventory-sessions/1/records/1/not-found" },
        { "POST", "/api/inventory-sessions/1/close" },
        { "POST", "/api/inventory-sessions/1/cancel" },
        { "PUT", "/api/inventory-sessions/1/records/1/adjustment" },
        // Códigos de la CLI y listado de usuarios (solo ADMIN: users.view)
        { "POST", "/api/cli/codes" },
        // Asignaciones y vales de resguardo (assignments.manage)
        { "POST", "/api/assets/1/assignments" },
        { "POST", "/api/assets/1/assignments/1/return" },
        { "POST", "/api/assets/1/assignments/1/vouchers" },
        { "POST", "/api/custody-vouchers/1/scan" },
        // Disposals (assets.delete)
        { "POST", "/api/disposals" },
        // BulkImport (assets.create)
        { "POST", "/api/bulk-import/assets/preview" },
        { "POST", "/api/bulk-import/assets/commit" },
        { "POST", "/api/bulk-import/assets/ai/jobs" },
    };

    [DockerTheory]
    [InlineData("/api/assets/1/assignments")]
    [InlineData("/api/assets/1/assignments/1/return")]
    public async Task Tecnico_tiene_assignments_manage_para_asignar_y_devolver(string path)
    {
        await using var env = await CreateEnvAsync();
        var (token, _) = await env.CreateUserAsync("wpf_tecnico", "TECNICO");

        var response = await env.SendAsync(HttpMethod.Post, path, new { }, token);

        Assert.NotEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [DockerTheory]
    [MemberData(nameof(WriteEndpoints))]
    public async Task Escritura_SinPermiso_403Generico(string method, string path)
    {
        await using var env = await CreateEnvAsync();
        var (token, _) = await env.CreateUserAsync("wpf_general", "USUARIO_GENERAL");

        HttpResponseMessage response;
        if (path.StartsWith("/api/bulk-import/", StringComparison.Ordinal))
        {
            // IFormFile implica multipart: con JSON la ruta ni siquiera coincide (404).
            using var request = new HttpRequestMessage(HttpMethod.Post, path)
            {
                Content = new MultipartFormDataContent { { new ByteArrayContent([1, 2, 3]), "file", "activos.xlsx" } },
            };
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            response = await env.Client.SendAsync(request);
        }
        else
        {
            response = await env.SendAsync(new HttpMethod(method), path, new { }, token);
        }

        var body = await response.Content.ReadAsStringAsync();

        Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{method} {path} → {(int)response.StatusCode}: {body}");
        Assert.Equal(
            "No tienes permiso para realizar esta acción.",
            JsonDocument.Parse(body).RootElement.GetProperty("detail").GetString());
    }
}
