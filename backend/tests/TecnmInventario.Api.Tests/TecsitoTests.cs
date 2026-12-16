using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TecnmInventario.Api.Common.Ai;
using TecnmInventario.Api.Common.Authorization;
using TecnmInventario.Api.Common.Errors;
using TecnmInventario.Api.Common.Security;
using TecnmInventario.Api.Core.Entities;
using TecnmInventario.Api.Modules.Assistant;

namespace TecnmInventario.Api.Tests;

/// <summary>Tecsito: reparto y failover de las API keys, modelo que respondió, ticket guiado y resumen del admin.</summary>
public class TecsitoTests
{
    private const string Ok = """{"model":"nvidia/nemotron","choices":[{"message":{"role":"assistant","content":"hola"}}]}""";

    private sealed class KeyedHandler(Func<string, HttpStatusCode> statusFor) : HttpMessageHandler
    {
        public List<string> Keys { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var key = request.Headers.Authorization!.Parameter!;
            Keys.Add(key);
            var status = statusFor(key);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(status == HttpStatusCode.OK ? Ok : "{}") });
        }
    }

    private static AiClient Client(KeyedHandler handler, string keys) =>
        new(new HttpClient(handler), Options.Create(new AiOptions { BaseUrl = "http://ia/", ApiKey = keys }),
            new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()),
            NullLogger<AiClient>.Instance);

    private static Task<AiChatReply> Chat(AiClient c) =>
        c.ChatAsync(new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "x" }), null, CancellationToken.None);

    [Fact]
    public void ApiKey_acepta_una_o_varias_separadas_por_coma()
    {
        Assert.Equal(["a"], AiClient.ParseKeys("a"));
        Assert.Equal(["a", "b"], AiClient.ParseKeys(" a , b,,a"));
        Assert.Empty(AiClient.ParseKeys(""));
    }

    [Fact]
    public async Task Las_peticiones_se_reparten_entre_las_dos_keys()
    {
        var handler = new KeyedHandler(_ => HttpStatusCode.OK);
        var client = Client(handler, "k1,k2");

        for (var i = 0; i < 6; i++) await Chat(client);

        Assert.Equal(3, handler.Keys.Count(k => k == "k1"));
        Assert.Equal(3, handler.Keys.Count(k => k == "k2"));
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task Si_una_key_responde_429_o_5xx_se_reintenta_con_la_otra(HttpStatusCode failure)
    {
        var handler = new KeyedHandler(k => k == "mala" ? failure : HttpStatusCode.OK);
        var client = Client(handler, "mala,buena");

        // Sin importar con cuál empiece el reparto, siempre contesta la buena.
        for (var i = 0; i < 4; i++) Assert.Equal("hola", (await Chat(client)).Content);
        Assert.Contains("mala", handler.Keys);
        Assert.Contains("buena", handler.Keys);
    }

    [Fact]
    public async Task Si_las_dos_keys_fallan_es_asistente_no_disponible_y_una_sola_key_no_reintenta()
    {
        var both = new KeyedHandler(_ => HttpStatusCode.TooManyRequests);
        await Assert.ThrowsAsync<AiUnavailableException>(() => Chat(Client(both, "k1,k2")));
        Assert.Equal(2, both.Keys.Count);

        var single = new KeyedHandler(_ => HttpStatusCode.InternalServerError);
        await Assert.ThrowsAsync<AiUnavailableException>(() => Chat(Client(single, "solo")));
        Assert.Single(single.Keys);
    }

    [Fact]
    public async Task La_respuesta_trae_el_modelo_real_del_gateway()
    {
        var reply = await Chat(Client(new KeyedHandler(_ => HttpStatusCode.OK), "k1"));
        Assert.Equal("nvidia/nemotron", reply.Model);
    }

    [Fact]
    public async Task Proponer_ticket_solo_arma_el_borrador_y_no_escribe_nada()
    {
        var db = TestDb.Create();
        var now = DateTime.UtcNow;
        db.TicketCategories.Add(new TicketCategory { TicketCategoryId = 1, Code = "RED", Name = "Red", CreatedAt = now, UpdatedAt = now, Version = 1 });
        db.SaveChanges();
        var catalog = await AiCatalog.LoadAsync(db, CancellationToken.None);
        // Services nulos: cualquier intento de enviar CreateTicket explotaría.
        var ctx = new ToolContext(null!, db, catalog, now, new HashSet<string>());

        var result = await new ProposeTicketTool().ExecuteAsync(
            new ToolArgs(new JsonObject { ["categoria"] = "RED", ["titulo"] = "Sin internet" }), ctx, CancellationToken.None);

        Assert.Equal("Sin internet", (string)result.Data["borrador"]!["titulo"]!);
        Assert.Empty(db.Tickets);
    }

    [Fact]
    public async Task Proponer_ticket_con_uno_abierto_igual_ofrece_ese_y_no_arma_borrador()
    {
        var db = TestDb.Create();
        var now = DateTime.UtcNow;
        db.TicketCategories.Add(new TicketCategory { TicketCategoryId = 1, Code = "RED", Name = "Red", CreatedAt = now, UpdatedAt = now, Version = 1 });
        db.Tickets.Add(new Ticket { TicketId = 7, RequesterId = 3, TicketCategoryId = 1, IncidentPriorityId = 1, Status = Common.Domain.TicketStatusCodes.EnAtencion, Title = "Sin internet", CreatedAt = now, UpdatedAt = now, Version = 1 });
        db.SaveChanges();
        var catalog = await AiCatalog.LoadAsync(db, CancellationToken.None);
        var ctx = new ToolContext(null!, db, catalog, now, new HashSet<string>(), userId: 3);

        var result = await new ProposeTicketTool().ExecuteAsync(
            new ToolArgs(new JsonObject { ["categoria"] = "RED", ["titulo"] = "sin internet" }), ctx, CancellationToken.None);

        Assert.Null(result.Data["borrador"]);
        Assert.Equal(7, (long)result.Data["ticket_existente"]!["ticket_id"]!);
    }

    private static readonly SessionAsset Laptop = new(41, "ZZ-S-01", "Laptop", "Dell", "Latitude", "ASIGNADO", "Lab 1");
    private static readonly SessionAsset Monitor = new(42, "ZZ-S-02", "Monitor", "LG", null, "ASIGNADO", null);

    private static async Task<ToolContext> SessionContextAsync(params SessionAsset[] assets)
    {
        var db = TestDb.Create();
        var now = DateTime.UtcNow;
        db.TicketCategories.Add(new TicketCategory { TicketCategoryId = 1, Code = "HW", Name = "Hardware", CreatedAt = now, UpdatedAt = now, Version = 1 });
        db.SaveChanges();
        var catalog = await AiCatalog.LoadAsync(db, CancellationToken.None);
        // Services nulos: si la herramienta consultara la BD de equipos en vez de la sesión, explotaría.
        return new ToolContext(null!, db, catalog, now, new HashSet<string>(), userId: 3,
            session: new AssistantSession("Ana", "USUARIO_GENERAL", assets, assets.Length));
    }

    [Fact]
    public async Task Proponer_ticket_sin_equipo_y_con_uno_solo_en_la_sesion_lo_liga_sin_preguntar()
    {
        var ctx = await SessionContextAsync(Laptop);
        var result = await new ProposeTicketTool().ExecuteAsync(
            new ToolArgs(new JsonObject { ["categoria"] = "HW", ["titulo"] = "No prende" }), ctx, CancellationToken.None);
        Assert.Equal(41, (long)result.Data["borrador"]!["activo_id"]!);
        Assert.Equal("ZZ-S-01", (string)result.Data["borrador"]!["equipo"]!);
    }

    [Fact]
    public async Task Proponer_ticket_con_varios_equipos_y_sin_decir_cual_no_adivina()
    {
        var ctx = await SessionContextAsync(Laptop, Monitor);
        var result = await new ProposeTicketTool().ExecuteAsync(
            new ToolArgs(new JsonObject { ["categoria"] = "HW", ["titulo"] = "No prende" }), ctx, CancellationToken.None);
        Assert.Null(result.Data["borrador"]!["activo_id"]);
    }

    [Fact]
    public async Task Proponer_ticket_sin_inventario_completo_liga_su_equipo_desde_la_sesion_y_rechaza_uno_ajeno()
    {
        var ctx = await SessionContextAsync(Laptop, Monitor);
        var result = await new ProposeTicketTool().ExecuteAsync(
            new ToolArgs(new JsonObject { ["categoria"] = "HW", ["titulo"] = "Parpadea", ["equipo"] = "zz-s-02" }), ctx, CancellationToken.None);
        Assert.Equal(42, (long)result.Data["borrador"]!["activo_id"]!);
        await Assert.ThrowsAsync<ToolArgumentException>(() => new ProposeTicketTool().ExecuteAsync(
            new ToolArgs(new JsonObject { ["categoria"] = "HW", ["titulo"] = "x", ["equipo"] = "ZZ-AJENO" }), ctx, CancellationToken.None));
    }

    [Fact]
    public void Sesion_en_el_prompt_trae_quien_rol_y_equipos_sin_correo_ni_serie()
    {
        var session = new AssistantSession("Ana", "USUARIO_GENERAL", [Laptop], 1);
        var prompt = session.Prompt();
        Assert.Contains("Ana, rol USUARIO_GENERAL", prompt);
        Assert.Contains("ZZ-S-01: Laptop Dell Latitude, estado ASIGNADO, en Lab 1", prompt);
        Assert.DoesNotContain("@", prompt);
        Assert.Contains("ninguno", new AssistantSession("Ana", "USUARIO_GENERAL", [], 0).Prompt());
        Assert.Contains("primeros 1", new AssistantSession("Ana", "ADMIN", [Laptop], 30).Prompt());
        Assert.Null(new AssistantSession("Ana", "ADMIN", [Laptop], 30).OnlyAsset);

        var router = AssistantRouter.SystemPrompt("USUARIO_GENERAL", [], [], session);
        Assert.Contains("Nunca uses aclarar para preguntar quién es el usuario", router);
        Assert.Contains("tiene 1 equipo(s) asignado(s): ZZ-S-01", router);
    }

    [Fact]
    public void Respuesta_con_un_equipo_de_la_sesion_muestra_la_sesion_como_evidencia()
    {
        var session = new AssistantSession("Ana", "USUARIO_GENERAL", [Laptop, Monitor], 2);
        var step = session.Evidence("Tienes asignada la laptop zz-s-01 y un monitor.");
        Assert.NotNull(step);
        Assert.Equal("sesion", step.Tool);
        Assert.Equal(2, step.Data!["equipos"]!.AsArray().Count);
        Assert.Null(session.Evidence("Hola, soy Tecsito."));
    }

    private static AssistantService NewService(TecnmInventario.Api.Data.TecnmInventarioDbContext db, ICurrentUserService me, IRolePermissionService perms) =>
        new(null!, null!, null!, me, null!, NullLogger<AssistantService>.Instance, db, perms, Options.Create(new AiOptions()), TestRunners.NoValidators);

    private sealed class Perms(bool manager) : IRolePermissionService
    {
        public Task<bool> HasPermissionAsync(string roleCode, string permissionCode, CancellationToken ct) =>
            Task.FromResult(manager);
        public void InvalidateCache(string roleCode) { }
    }

    private sealed class Me(string role) : ICurrentUserService
    {
        public long? UserId => 1;
        public string? Username => "admin";
        public string? RoleCode => role;
        public System.Net.IPAddress? IpAddress => null;
    }

    [Fact]
    public async Task Resumen_del_admin_cuenta_sin_asignar_y_los_creados_con_tecsito()
    {
        var db = TestDb.Create();
        var now = DateTime.UtcNow;
        db.AddRange(
            new Role { RoleId = 1, Code = "ADMIN", Name = "Admin", CreatedAt = now, UpdatedAt = now, Version = 1 },
            new AppUser { UserId = 3, Username = "ana", Email = "ana@test.local", PasswordHash = "x", FirstName = "Ana", LastName = "Prueba", RoleId = 1, Status = "activo", CreatedAt = now, UpdatedAt = now, Version = 1 });
        Ticket T(long id, string? description, long? assigned = null, string status = "ABIERTO", int minutesAgo = 0) => new()
        {
            TicketId = id, RequesterId = 3, AssignedTo = assigned, TicketCategoryId = 1, IncidentPriorityId = 1, Status = status,
            Title = $"t{id}", Description = description, CreatedAt = now.AddMinutes(-minutesAgo), UpdatedAt = now, Version = 1,
        };
        db.AddRange(
            T(1, $"no prende\n{AssistantService.TicketTag}", minutesAgo: 5),
            T(2, "otro", minutesAgo: 30),
            T(3, $"asignado {AssistantService.TicketTag}", assigned: 3),
            T(4, $"cerrado {AssistantService.TicketTag}", status: "CERRADO"));
        db.SaveChanges();

        var response = await NewService(db, new Me("ADMIN"), new Perms(true)).GetBriefingAsync(new GetBriefingQuery(), CancellationToken.None);

        Assert.Equal(2, response.Unassigned);
        Assert.Equal(1, response.FromTecsito);
        Assert.Equal([1L, 2L], response.Latest.Select(t => t.TicketId));
        Assert.True(response.Latest[0].FromTecsito);
        Assert.Equal("Ana Prueba", response.Latest[0].RequesterName);
    }

    [Fact]
    public async Task Resumen_del_admin_se_niega_a_quien_no_atiende_tickets()
    {
        var handler = NewService(TestDb.Create(), new Me("USUARIO_GENERAL"), new Perms(false));
        await Assert.ThrowsAsync<ForbiddenAccessException>(async () => await handler.GetBriefingAsync(new GetBriefingQuery(), CancellationToken.None));
    }
}
