
namespace TecnmInventario.Api.Modules.Dashboard;

/// <summary>Altas, bajas, incidentes y tickets por mes (hora del centro de México), del más viejo al actual.</summary>
public sealed record GetDashboardHistoryQuery(int Months = 12);

public sealed record GetDashboardHistoryResponse(IReadOnlyList<DashboardMonth> Months);

/// <param name="Month">"YYYY-MM".</param>
public sealed record DashboardMonth(
    string Month, int AssetsCreated, int AssetsDisposed, int IncidentsReported, int TicketsCreated);

/// <summary>Foto operativa para el panel de ADMIN: tickets, garantías y mantenimientos próximos.</summary>
public sealed record GetDashboardOperationsQuery;

public sealed record GetDashboardOperationsResponse(
    int OpenTickets,
    int UnassignedTickets,
    int CreatedToday,
    int CreatedThisWeek,
    /// <summary>Horas promedio de creación a resolución de lo resuelto en la ventana; null si no hubo.</summary>
    double? AvgResolutionHours,
    IReadOnlyList<TicketCount> TicketsByStatus,
    IReadOnlyList<TicketCount> OpenTicketsByPriority,
    IReadOnlyList<TicketDay> Trend,
    IReadOnlyList<OldestTicket> OldestOpen,
    int WarrantiesExpiring,
    IReadOnlyList<UpcomingMaintenance> UpcomingMaintenance,
    int TrendDays,
    int WarrantyDays,
    int MaintenanceDays,
    DateTime GeneratedAt);

public sealed record TicketCount(string Code, string Name, int Count);

/// <param name="Date">"YYYY-MM-DD" en hora de México.</param>
public sealed record TicketDay(string Date, int Created, int Closed);

public sealed record OldestTicket(
    long TicketId, string Title, string Status, string PriorityCode, string PriorityName,
    string? AssignedTo, DateTime CreatedAt);

public sealed record UpcomingMaintenance(
    long MaintenanceRecordId, long AssetId, string InventoryCode, string TypeName, DateTime ScheduledAt);

public sealed record GetDashboardSummaryQuery;

public sealed record CountItem(string Code, string Name, int Count);

/// <param name="TotalAssets">Activos en servicio (sin los dados de baja).</param>
/// <param name="AssetsByStatus">Todos los estados, incluido DADO_DE_BAJA.</param>
/// <param name="AssetsByType">Solo activos en servicio.</param>
/// <param name="AssetsByLocation">Las 10 ubicaciones con más activos en servicio.</param>
/// <param name="CustodyVouchersPending">Vales de resguardo sin firmar.</param>
/// <param name="WindowDays">Ventana de "por vencer" para preventivos y licencias.</param>
public sealed record GetDashboardSummaryResponse(
    int TotalAssets,
    IReadOnlyList<CountItem> AssetsByStatus,
    IReadOnlyList<CountItem> AssetsByType,
    IReadOnlyList<CountItem> OpenIncidentsByPriority,
    int PreventiveOverdue,
    int PreventiveDueSoon,
    IReadOnlyList<CountItem> AssetsByLocation,
    int LicensesExpired,
    int LicensesExpiringSoon,
    int CustodyVouchersPending,
    int WindowDays,
    DateTime GeneratedAt);
