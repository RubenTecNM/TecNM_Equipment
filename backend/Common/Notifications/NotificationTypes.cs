namespace TecnmInventario.Api.Common.Notifications;

/// <summary>Tipos de aviso. Los valores se guardan en notifications.type y no deben cambiar.</summary>
public static class NotificationTypes
{
    public const string TicketCreated = "ticket.created";
    public const string TicketAssigned = "ticket.assigned";
    public const string TicketCommented = "ticket.commented";
    public const string TicketResolved = "ticket.resolved";
    public const string TicketAutoclosed = "ticket.autoclosed";
    public const string TicketUnassigned = "ticket.unassigned";

    public const string IncidentCreated = "incident.created";
    public const string IncidentAssigned = "incident.assigned";
    public const string IncidentStatus = "incident.status";
    public const string IncidentResolved = "incident.resolved";
    public const string IncidentUnassigned = "incident.unassigned";

    public const string MaintenanceScheduled = "maintenance.scheduled";
    public const string MaintenanceCompleted = "maintenance.completed";
    public const string MaintenanceCancelled = "maintenance.cancelled";
    public const string MaintenanceOverdue = "maintenance.overdue";

    public const string AssetAssigned = "asset.assigned";
    public const string AssetReturned = "asset.returned";

    public const string VoucherPending = "voucher.pending";
    public const string VoucherSigned = "voucher.signed";

    public const string InventoryDifferences = "inventory.differences";

    public const string UserImported = "user.imported";
    public const string UserRoleChanged = "user.role_changed";

    public const string WarrantyExpiring = "warranty.expiring";
    public const string DisposalActaPending = "disposal.acta_pending";

    /// <summary>Todos los tipos válidos (para validaciones y el revisor).</summary>
    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        TicketCreated, TicketAssigned, TicketCommented, TicketResolved, TicketAutoclosed, TicketUnassigned,
        IncidentCreated, IncidentAssigned, IncidentStatus, IncidentResolved, IncidentUnassigned,
        MaintenanceScheduled, MaintenanceCompleted, MaintenanceCancelled, MaintenanceOverdue,
        AssetAssigned, AssetReturned, VoucherPending, VoucherSigned, InventoryDifferences,
        UserImported, UserRoleChanged, WarrantyExpiring, DisposalActaPending
    };
}
