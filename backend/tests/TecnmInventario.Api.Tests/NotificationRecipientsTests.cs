using Microsoft.EntityFrameworkCore;
using TecnmInventario.Api.Common.Domain;
using TecnmInventario.Api.Common.Notifications;
using TecnmInventario.Api.Core.Entities;
using TecnmInventario.Api.Data;

namespace TecnmInventario.Api.Tests;

/// <summary>
/// Reglas de destinatarios de avisos (NotificationRecipients), con proveedor en memoria.
/// Datos ficticios.
/// </summary>
public class NotificationRecipientsTests
{
    private const long AdminId = 1;
    private const long TecnicoId = 2;
    private const long TecnicoSinPermisoId = 3;
    private const long GeneralId = 4;
    private const long SystemId = 5;
    private const long InactivoId = 6;
    private const long BorradoId = 7;
    private const long Admin2Id = 8;

    internal static TecnmInventarioDbContext SeedClean(out NotificationRecipients recipients, out long tecnico2Id)
    {
        var db = TestDb.Create();
        var now = DateTime.UtcNow;

        db.Roles.AddRange(
            new Role { RoleId = 1, Code = "ADMIN", Name = "Administrador", CreatedAt = now, UpdatedAt = now, Version = 1 },
            new Role { RoleId = 2, Code = "TECNICO", Name = "Técnico", CreatedAt = now, UpdatedAt = now, Version = 1 },
            new Role { RoleId = 3, Code = "USUARIO_GENERAL", Name = "Usuario general", CreatedAt = now, UpdatedAt = now, Version = 1 });
        db.Permissions.AddRange(
            new Permission { PermissionId = 1, Code = "tickets.manage", Name = "Tickets", CreatedAt = now, UpdatedAt = now, Version = 1 },
            new Permission { PermissionId = 2, Code = "notifications.use", Name = "Avisos", CreatedAt = now, UpdatedAt = now, Version = 1 });
        db.SaveChanges();

        var joins = db.Set<Dictionary<string, object>>("RolePermission");
        joins.Add(new() { ["RoleId"] = 1L, ["PermissionId"] = 1L });
        joins.Add(new() { ["RoleId"] = 2L, ["PermissionId"] = 1L });
        joins.Add(new() { ["RoleId"] = 3L, ["PermissionId"] = 2L });
        db.SaveChanges();

        AppUser User(long id, string username, long roleId, string status = "activo", bool deleted = false) => new()
        {
            UserId = id, Username = username, Email = $"{username}@test.local",
            FirstName = "Prueba", LastName = "Ficticio", RoleId = roleId, Status = status,
            IsDeleted = deleted, CreatedAt = now, UpdatedAt = now, Version = 1
        };

        db.AppUsers.AddRange(
            User(AdminId, "admin", 1),
            User(Admin2Id, "admin2", 1),
            User(TecnicoId, "tecnico", 2),
            User(GeneralId, "usuario", 3),
            User(SystemId, "system", 1, status: "inactivo"),
            User(InactivoId, "inactivo", 2, status: "inactivo"),
            User(BorradoId, "borrado", 2, deleted: true));

        // Rol TECNICO_SIN sin tickets.manage: se crea un rol extra sin permisos.
        db.Roles.Add(new Role { RoleId = 4, Code = "TECNICO_SIN", Name = "Técnico sin permiso", CreatedAt = now, UpdatedAt = now, Version = 1 });
        db.SaveChanges();
        db.AppUsers.Add(User(TecnicoSinPermisoId, "tecnico_sin", 4));

        db.SaveChanges();
        tecnico2Id = TecnicoSinPermisoId;
        recipients = new NotificationRecipients(db);
        return db;
    }

    private static readonly NotificationContext NoContext = new((long?)null);

    [Fact]
    public async Task Ticket_created_avisa_a_quienes_tienen_tickets_manage_y_no_a_ADMIN()
    {
        using var db = SeedClean(out var recipients, out _);
        var ids = await recipients.ForAsync(NotificationTypes.TicketCreated, new NotificationContext(GeneralId, TicketId: 99), default);
        Assert.Contains(TecnicoId, ids);
        Assert.DoesNotContain(AdminId, ids);
        Assert.DoesNotContain(Admin2Id, ids);
        Assert.DoesNotContain(TecnicoSinPermisoId, ids);
        Assert.DoesNotContain(SystemId, ids);
        Assert.DoesNotContain(InactivoId, ids);
        Assert.DoesNotContain(BorradoId, ids);
        Assert.DoesNotContain(GeneralId, ids);
    }

    [Fact]
    public async Task Excluye_al_actor()
    {
        using var db = SeedClean(out var recipients, out _);
        var ids = await recipients.ForAsync(NotificationTypes.TicketUnassigned, new NotificationContext(AdminId), default);
        Assert.Contains(Admin2Id, ids);
        Assert.DoesNotContain(AdminId, ids);
    }

    [Fact]
    public async Task Ticket_assigned_avisa_a_asignado_y_solicitante()
    {
        using var db = SeedClean(out var recipients, out _);
        db.Tickets.Add(new Ticket { TicketId = 1, RequesterId = GeneralId, AssignedTo = TecnicoId, TicketCategoryId = 1, IncidentPriorityId = 1, Status = TicketStatusCodes.EnAtencion, Title = "Ticket", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, Version = 1 });
        db.SaveChanges();
        var ids = await recipients.ForAsync(NotificationTypes.TicketAssigned, new NotificationContext(AdminId, TicketId: 1), default);
        Assert.Equal(new[] { GeneralId, TecnicoId }.OrderBy(x => x), ids.OrderBy(x => x));
    }

    [Fact]
    public async Task Comentario_interno_no_avisa_al_solicitante()
    {
        using var db = SeedClean(out var recipients, out _);
        db.Tickets.Add(new Ticket { TicketId = 2, RequesterId = GeneralId, AssignedTo = TecnicoId, TicketCategoryId = 1, IncidentPriorityId = 1, Status = TicketStatusCodes.EnAtencion, Title = "Ticket", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, Version = 1 });
        db.SaveChanges();
        var ids = await recipients.ForAsync(NotificationTypes.TicketCommented, new NotificationContext(AdminId, TicketId: 2, InternalComment: true), default);
        Assert.Equal(new long[] { TecnicoId }, ids);
    }

    [Fact]
    public async Task Ticket_comentado_normal_avisa_a_solicitante_y_asignado()
    {
        using var db = SeedClean(out var recipients, out _);
        db.Tickets.Add(new Ticket { TicketId = 3, RequesterId = GeneralId, AssignedTo = TecnicoId, TicketCategoryId = 1, IncidentPriorityId = 1, Status = TicketStatusCodes.EnAtencion, Title = "Ticket", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, Version = 1 });
        db.SaveChanges();
        var ids = await recipients.ForAsync(NotificationTypes.TicketCommented, new NotificationContext(AdminId, TicketId: 3), default);
        Assert.Equal(new[] { GeneralId, TecnicoId }.OrderBy(x => x), ids.OrderBy(x => x));
    }

    [Fact]
    public async Task Cuenta_system_nunca_es_destinatario()
    {
        using var db = SeedClean(out var recipients, out _);
        var ids = await recipients.ForAsync(NotificationTypes.UserImported, new NotificationContext(null), default);
        Assert.DoesNotContain(SystemId, ids);
    }

    [Fact]
    public async Task Usuario_inactivo_o_borrado_no_recibe()
    {
        using var db = SeedClean(out var recipients, out _);
        var ids = await recipients.ForAsync(NotificationTypes.TicketCreated, new NotificationContext(null), default);
        Assert.DoesNotContain(InactivoId, ids);
        Assert.DoesNotContain(BorradoId, ids);
    }

    [Fact]
    public async Task Equipo_sin_portador_no_falla()
    {
        using var db = SeedClean(out var recipients, out _);
        var ids = await recipients.ForAsync(NotificationTypes.IncidentCreated, new NotificationContext(AdminId, IncidentId: 77, AssetId: 55), default);
        Assert.Empty(ids);
    }

    [Fact]
    public async Task Asset_assigned_avisa_al_portador_activo()
    {
        using var db = SeedClean(out var recipients, out _);
        db.AssetAssignments.Add(new AssetAssignment { AssetAssignmentId = 1, AssetId = 10, AssignedTo = GeneralId, AssignmentTypeId = 1, AssignedAt = DateTime.UtcNow, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, Version = 1 });
        db.SaveChanges();
        var ids = await recipients.ForAsync(NotificationTypes.AssetAssigned, new NotificationContext(AdminId, AssetId: 10), default);
        Assert.Equal(new long[] { GeneralId }, ids);
    }

    [Fact]
    public async Task Maintenance_overdue_avisa_al_asignado_o_a_ADMIN_si_no_hay()
    {
        using var db = SeedClean(out var recipients, out _);
        db.MaintenanceRecords.AddRange(
            new MaintenanceRecord { MaintenanceRecordId = 1, AssetId = 10, MaintenanceTypeId = 1, Status = "PROGRAMADO", PerformedBy = TecnicoId, ScheduledAt = DateTime.UtcNow.AddDays(-1), CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, Version = 1 },
            new MaintenanceRecord { MaintenanceRecordId = 2, AssetId = 10, MaintenanceTypeId = 1, Status = "PROGRAMADO", PerformedBy = null, ScheduledAt = DateTime.UtcNow.AddDays(-1), CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, Version = 1 });
        db.SaveChanges();

        var assigned = await recipients.ForAsync(NotificationTypes.MaintenanceOverdue, new NotificationContext(null, MaintenanceId: 1), default);
        Assert.Equal(new long[] { TecnicoId }, assigned);

        var admins = await recipients.ForAsync(NotificationTypes.MaintenanceOverdue, new NotificationContext(null, MaintenanceId: 2), default);
        Assert.Equal(new[] { AdminId, Admin2Id }.OrderBy(x => x), admins.OrderBy(x => x));
    }

    [Fact]
    public async Task Voucher_pending_y_signed_avisan_a_quien_corresponde()
    {
        using var db = SeedClean(out var recipients, out _);
        db.AssetAssignments.Add(new AssetAssignment { AssetAssignmentId = 5, AssetId = 10, AssignedTo = GeneralId, AssignmentTypeId = 1, AssignedAt = DateTime.UtcNow, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, Version = 1 });
        db.CustodyVouchers.Add(new CustodyVoucher { CustodyVoucherId = 9, AssetAssignmentId = 5, Reason = "ASIGNACION", Status = "PENDIENTE", ContentSnapshot = "{}", GeneratedAt = DateTime.UtcNow, CreatedBy = TecnicoId, WitnessedBy = Admin2Id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, Version = 1 });
        db.SaveChanges();

        Assert.Equal(new long[] { GeneralId }, await recipients.ForAsync(NotificationTypes.VoucherPending, new NotificationContext(TecnicoId, VoucherId: 9), default));
        // El creador que firma es el actor: no se avisa a sí mismo; el testigo sí recibe.
        var signed = await recipients.ForAsync(NotificationTypes.VoucherSigned, new NotificationContext(TecnicoId, VoucherId: 9), default);
        Assert.Equal(new long[] { Admin2Id }, signed);
        var signedByOtro = await recipients.ForAsync(NotificationTypes.VoucherSigned, new NotificationContext(GeneralId, VoucherId: 9), default);
        Assert.Equal(new[] { TecnicoId, Admin2Id }.OrderBy(x => x), signedByOtro.OrderBy(x => x));
    }

    [Fact]
    public async Task Inventory_differences_resumen_a_ADMIN_y_lo_suyo_al_contador()
    {
        using var db = SeedClean(out var recipients, out _);
        var summary = await recipients.ForAsync(NotificationTypes.InventoryDifferences, new NotificationContext(TecnicoId), default);
        Assert.Equal(new[] { AdminId, Admin2Id }, summary.OrderBy(x => x));

        var own = await recipients.ForAsync(NotificationTypes.InventoryDifferences, new NotificationContext(TecnicoId, CheckedById: GeneralId), default);
        Assert.Equal(new long[] { GeneralId }, own);

        // Quien cierra el conteo no recibe aviso de su propia acción.
        Assert.Empty(await recipients.ForAsync(NotificationTypes.InventoryDifferences, new NotificationContext(TecnicoId, CheckedById: TecnicoId), default));
    }

    [Fact]
    public async Task Tipo_desconocido_no_avisa_a_nadie()
    {
        using var db = SeedClean(out var recipients, out _);
        Assert.Empty(await recipients.ForAsync("evento.inexistente", NoContext, default));
    }

    private static TecnmInventarioDbContext Seed(out NotificationRecipients recipients)
        => SeedClean(out recipients, out _);
}
