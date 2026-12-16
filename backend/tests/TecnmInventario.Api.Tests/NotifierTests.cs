using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using TecnmInventario.Api.Common.Behaviors;
using TecnmInventario.Api.Common.Middleware;
using TecnmInventario.Api.Common.Notifications;
using TecnmInventario.Api.Core.Entities;
using TecnmInventario.Api.Data;
using TecnmInventario.Api.Modules.Notifications;

namespace TecnmInventario.Api.Tests;

/// <summary>Notificador, hub, revisor y exención CSRF, con proveedor en memoria. Datos ficticios.</summary>
public class NotifierTests
{
    private const long AdminId = 1;
    private const long TecnicoId = 2;
    private const long GeneralId = 4;
    private const long AssetId = 70;

    private sealed class Env : IDisposable
    {
        public Env(bool activeTransaction = false)
        {
            Db = NotificationRecipientsTests.SeedClean(out var recipients, out _);
            Recipients = recipients;
            Db.Permissions.Add(new Permission { PermissionId = 50, Code = "incidents.view", Name = "Incidentes", CreatedAt = Now, UpdatedAt = Now, Version = 1 });
            Db.SaveChanges();
            Db.Set<Dictionary<string, object>>("RolePermission").Add(new() { ["RoleId"] = 2L, ["PermissionId"] = 50L });
            Db.SaveChanges();
            Notifier = new Notifier(Db, recipients, Hub, Hooks,
                new FakeTransactionScopeFactory { HasActiveTransaction = activeTransaction },
                new FakeCurrentUser(), NullLogger<Notifier>.Instance);
        }

        public static DateTime Now => DateTime.UtcNow;
        public TecnmInventarioDbContext Db { get; }
        public NotificationRecipients Recipients { get; }
        public RecordingHub Hub { get; } = new();
        public TransactionHooks Hooks { get; } = new(NullLogger<TransactionHooks>.Instance);
        public INotifier Notifier { get; }

        public void AddHolder(long userId)
        {
            Db.AssetAssignments.Add(new AssetAssignment { AssetAssignmentId = 1, AssetId = AssetId, AssignedTo = userId, AssignmentTypeId = 1, AssignedAt = Now, CreatedAt = Now, UpdatedAt = Now, Version = 1 });
            Db.SaveChanges();
        }

        public void Dispose() => Db.Dispose();
    }

    private static readonly NotificationContext AssetContext = new(AdminId, AssetId: AssetId);

    [Fact]
    public async Task Texto_mas_largo_que_la_columna_se_recorta()
    {
        using var env = new Env();
        env.AddHolder(GeneralId);

        await env.Notifier.AddAsync(NotificationTypes.AssetAssigned, AssetContext,
            new string('t', 400), new string('b', 4000), null, default);

        var saved = await env.Db.Notifications.SingleAsync();
        Assert.Equal((160, 500), (saved.Title.Length, saved.Body!.Length));
        Assert.EndsWith("…", saved.Body);
    }

    [Fact]
    public void Recortar_no_parte_un_emoji()
    {
        var text = new string('a', 8) + "😀" + new string('b', 10);
        Assert.Equal(new string('a', 8) + "…", Notifier.Fit(text, 10));
        Assert.Equal("corto", Notifier.Fit("corto", 10));
    }

    [Theory]
    [InlineData(GeneralId, "/my-assets")]
    [InlineData(TecnicoId, "/incidents/9")]
    public async Task Enlace_solo_a_pantallas_que_la_persona_puede_abrir(long holder, string expected)
    {
        using var env = new Env();
        env.AddHolder(holder);

        await env.Notifier.AddAsync(NotificationTypes.IncidentCreated, AssetContext, "Incidente", null, "/incidents/9", default);

        Assert.Equal(expected, (await env.Db.Notifications.SingleAsync()).Link);
    }

    [Fact]
    public async Task Toque_sale_solo_despues_del_commit_y_solo_lleva_el_contador()
    {
        using var env = new Env(activeTransaction: true);
        env.AddHolder(GeneralId);

        await env.Notifier.AddAsync(NotificationTypes.AssetAssigned, AssetContext, "Equipo", "Dato que no debe viajar", null, default);
        Assert.Empty(env.Hub.Sent);

        await env.Hooks.RunCommitAsync();

        var (group, method, payload) = Assert.Single(env.Hub.Sent);
        Assert.Equal(("user:4", "unread"), (group, method));
        Assert.Equal("""{"unread":1}""", JsonSerializer.Serialize(payload));
    }

    [Fact]
    public async Task Rollback_o_transaccion_propia_no_empujan_por_hook()
    {
        using var env = new Env(activeTransaction: true);
        env.AddHolder(GeneralId);

        await env.Notifier.AddAsync(NotificationTypes.AssetAssigned, AssetContext, "Equipo", null, null, default);
        await env.Hooks.RunRollbackAsync();
        await env.Notifier.AddAsync(NotificationTypes.AssetAssigned, AssetContext, "Equipo", null, null, default, ownTransaction: true);
        await env.Hooks.RunCommitAsync();

        Assert.Empty(env.Hub.Sent);
    }

    [Fact]
    public async Task Hub_caido_no_rompe_la_operacion()
    {
        using var env = new Env();
        env.Hub.Fails = true;
        await env.Notifier.NudgeAsync([GeneralId], default);
    }

    [Fact]
    public async Task Hub_une_a_cada_quien_solo_a_su_grupo()
    {
        var groups = new RecordingGroups();
        using var hub = new NotificationsHub { Context = new FakeHubContext("4"), Groups = groups };
        await hub.OnConnectedAsync();
        Assert.Equal(["user:4"], groups.Joined);
    }

    [Fact]
    public async Task Garantia_por_vencer_enlaza_al_equipo_y_no_se_repite()
    {
        using var env = new Env();
        var now = Env.Now;
        env.Db.Assets.Add(new Asset { AssetId = AssetId, InventoryCode = "TEC-PRUEBA", ModelId = 1, AssetStatusId = 1, CreatedAt = now, UpdatedAt = now, Version = 1 });
        env.Db.AssetWarranties.AddRange(
            new AssetWarranty { WarrantyId = 3, AssetId = AssetId, EndsOn = DateOnly.FromDateTime(now.AddDays(30)), CreatedAt = now, UpdatedAt = now, Version = 1 },
            new AssetWarranty { WarrantyId = 4, AssetId = AssetId, EndsOn = DateOnly.FromDateTime(now.AddDays(31)), CreatedAt = now, UpdatedAt = now, Version = 1 });
        env.Db.SaveChanges();
        var sweep = new NotificationsSweep(env.Db, env.Notifier, env.Recipients, NullLogger<NotificationsSweep>.Instance);

        Assert.Equal(2, await sweep.RunOnceAsync(new DateTimeOffset(now), default)); // dos ADMIN, una garantía
        Assert.Equal(0, await sweep.RunOnceAsync(new DateTimeOffset(now), default));

        Assert.All(await env.Db.Notifications.ToListAsync(), n =>
            Assert.Equal((NotificationTypes.WarrantyExpiring, $"/assets/{AssetId}", 3L), (n.Type, n.Link, n.EntityId!.Value)));
    }

    [Theory]
    [InlineData("/api/hubs/notifications/negotiate", 200)]
    [InlineData("/api/notifications/read-all", 403)]
    public async Task Solo_el_negotiate_queda_exento_de_csrf(string path, int expected)
    {
        var http = new DefaultHttpContext();
        http.Response.Body = new MemoryStream();
        http.Request.Method = "POST";
        http.Request.Path = path;
        http.Request.Headers.Cookie = "tecnm_at=ficticio";

        await new CsrfMiddleware(_ => Task.CompletedTask, NullLogger<CsrfMiddleware>.Instance).InvokeAsync(http);

        Assert.Equal(expected, http.Response.StatusCode);
    }

    private sealed class RecordingHub : IHubContext<NotificationsHub>, IHubClients
    {
        public List<(string Group, string Method, object? Payload)> Sent { get; } = [];
        public bool Fails { get; set; }

        IHubClients IHubContext<NotificationsHub>.Clients => this;
        IGroupManager IHubContext<NotificationsHub>.Groups => throw new NotSupportedException();

        public IClientProxy Group(string groupName) => new Proxy(this, groupName);
        public IClientProxy All => throw new NotSupportedException();
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
        public IClientProxy Client(string connectionId) => throw new NotSupportedException();
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => throw new NotSupportedException();
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => throw new NotSupportedException();
        public IClientProxy User(string userId) => throw new NotSupportedException();
        public IClientProxy Users(IReadOnlyList<string> userIds) => throw new NotSupportedException();

        private sealed class Proxy(RecordingHub hub, string group) : IClientProxy
        {
            public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
            {
                if (hub.Fails)
                    throw new InvalidOperationException("hub caído (simulado)");
                hub.Sent.Add((group, method, args.Single()));
                return Task.CompletedTask;
            }
        }
    }

    private sealed class RecordingGroups : IGroupManager
    {
        public List<string> Joined { get; } = [];

        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
        {
            Joined.Add(groupName);
            return Task.CompletedTask;
        }

        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class FakeHubContext(string sub) : HubCallerContext
    {
        public override string ConnectionId => "conexion";
        public override string? UserIdentifier => sub;
        public override ClaimsPrincipal? User { get; } = new(new ClaimsIdentity([new Claim("sub", sub)], "prueba"));
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        public override CancellationToken ConnectionAborted => default;
        public override void Abort() { }
    }
}
