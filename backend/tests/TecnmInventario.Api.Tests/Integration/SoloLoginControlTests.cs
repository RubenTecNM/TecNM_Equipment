using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TecnmInventario.Api.Common.Security;

namespace TecnmInventario.Api.Tests.Integration;

// Solo quedan ADMIN y USUARIO_GENERAL. USUARIO_GENERAL no administra nada y sí crea tickets; el código de la CLI
// lo genera un ADMIN, se canjea una vez y vence a los 5 minutos. HTTP + PostgreSQL real.
[Trait("Category", "Integration")]
public sealed class SoloLoginControlTests : MaintenanceTestBase
{
    public SoloLoginControlTests(PostgresContainerFixture fixture)
        : base(fixture) { }

    [DockerFact]
    public async Task UsuarioGeneral_NoAdministra_403_Y_SiCreaTickets()
    {
        await using var env = await CreateEnvAsync();
        var (token, _) = await env.CreateUserAsync("slc_general", "USUARIO_GENERAL");

        Assert.Equal(HttpStatusCode.Forbidden, (await env.SendAsync(HttpMethod.Get, "/api/users", null, token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await env.PostAsync("/api/assets", new { }, token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await env.PostAsync("/api/cli/codes", null, token)).StatusCode);

        var categoryId = await env.Db.ScalarAsync<long>("SELECT ticket_category_id FROM inventario.ticket_categories ORDER BY 1 LIMIT 1");
        var created = await env.PostAsync("/api/tickets", new { categoryId, title = "No enciende el equipo", description = "Prueba" }, token);
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());

        // Y el ADMIN sí lista usuarios.
        Assert.Equal(HttpStatusCode.OK, (await env.SendAsync(HttpMethod.Get, "/api/users")).StatusCode);
    }

    // En Docker Desktop toda la escuela llega con la misma IP: el límite de altas es por persona, no por IP.
    [DockerFact]
    public async Task LimiteDeTickets_EsPorPersona_NoPorIp()
    {
        await using var env = await CreateEnvAsync(s => s.PostConfigure<RateLimitingOptions>(o => o.TicketCreatePermitLimit = 1));
        var (ana, _) = await env.CreateUserAsync("slc_ana", "USUARIO_GENERAL");
        var (luis, _) = await env.CreateUserAsync("slc_luis", "USUARIO_GENERAL");
        var categoryId = await env.Db.ScalarAsync<long>("SELECT ticket_category_id FROM inventario.ticket_categories ORDER BY 1 LIMIT 1");
        Task<HttpResponseMessage> Create(string title, string token) => env.PostAsync("/api/tickets", new { categoryId, title }, token);

        Assert.Equal(HttpStatusCode.Created, (await Create("Sin red", ana)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Create("Sin proyector", ana)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await Create("Sin audio", luis)).StatusCode);
    }

    [DockerFact]
    public async Task CodigoCli_ValidoUnaVez_ReusadoOVencidoOUsuarioNoAdmin_Rechazado()
    {
        await using var env = await CreateEnvAsync();

        var response = await env.PostAsync("/api/cli/codes");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var code = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("code").GetString()!;
        Assert.Equal(8, code.Length);
        Assert.Equal(1, await env.Db.ScalarAsync<long>("select count(*) from inventario.audit_log where table_name = 'cli_auth_codes' and action = 'INSERT'"));
        Assert.DoesNotContain(code, await env.Db.ScalarAsync<string>("select coalesce(string_agg(new_data::text, ''), '') from inventario.audit_log where table_name = 'cli_auth_codes'"));

        // Lo que hace la CLI (tecnm ai keys …): canje atómico por hash.
        Assert.True(await RedeemAsync(env, code.ToLowerInvariant()));
        Assert.False(await RedeemAsync(env, code), "un código ya usado no vale");
        Assert.Equal(1, await env.Db.ScalarAsync<long>("select count(*) from inventario.audit_log where table_name = 'cli_auth_codes' and action = 'UPDATE'"));

        // Vencido.
        var expired = await NewCodeAsync(env);
        await env.Db.ExecuteAsync("update inventario.cli_auth_codes set expires_at = now() - interval '1 second' where used_at is null");
        Assert.False(await RedeemAsync(env, expired), "un código vencido no vale");

        // Quien lo generó dejó de ser ADMIN (o está inactivo): no vale y no se consume.
        var other = await NewCodeAsync(env);
        await env.Db.ExecuteAsync($"update inventario.app_users set status = 'inactivo' where user_id = {env.AdminId}");
        Assert.False(await RedeemAsync(env, other));
        await env.Db.ExecuteAsync($"update inventario.app_users set status = 'activo' where user_id = {env.AdminId}");
        Assert.True(await RedeemAsync(env, other));

        Assert.False(await RedeemAsync(env, "ZZZZZZZZ"));
    }

    private static async Task<string> NewCodeAsync(MaintenanceEnv env)
    {
        var response = await env.PostAsync("/api/cli/codes");
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("code").GetString()!;
    }

    // El mismo SQL que ejecuta la CLI (TecnmCli.Deployment.RedeemSql); aquí :'h' se sustituye por el literal del hash.
    private static async Task<bool> RedeemAsync(MaintenanceEnv env, string code)
    {
        var sql = TecnmCli.Deployment.RedeemSql.Replace(":'h'", $"'{TecnmCli.Deployment.HashCode(code)}'");
        await using var connection = new NpgsqlConnection(env.Db.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync();
        do
        {
            if (await reader.ReadAsync()) return true;
        } while (await reader.NextResultAsync());
        return false;
    }
}
