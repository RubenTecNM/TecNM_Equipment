using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using TecnmInventario.Api.Common.Behaviors;
using TecnmInventario.Api.Common.Domain;
using TecnmInventario.Api.Common.Pdf;
using TecnmInventario.Api.Data;
using TecnmInventario.Api.Modules.Maintenance;

namespace TecnmInventario.Api.Modules.Dashboard;

public sealed class DashboardService
{
    private readonly TecnmInventarioDbContext _context;
    private readonly IMemoryCache _cache;
    private readonly TimeProvider _timeProvider;
    private readonly MaintenanceService _maintenance;
    private readonly IValidationRunner _validation;
    private readonly ITransactionRunner _transactions;

    public DashboardService(
        TecnmInventarioDbContext context,
        IMemoryCache cache,
        TimeProvider timeProvider,
        MaintenanceService maintenance,
        IValidationRunner validation,
        ITransactionRunner transactions)
    {
        _context = context;
        _cache = cache;
        _timeProvider = timeProvider;
        _maintenance = maintenance;
        _validation = validation;
        _transactions = transactions;
    }

    private static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(60);

    public const int TrendDays = 30;

    public const int WarrantyDays = 30;

    public const int MaintenanceDays = 14;

    private static string StatusName(string code) => code switch
    {
        TicketStatusCodes.Abierto => "Abierto",
        TicketStatusCodes.EnAtencion => "En atención",
        TicketStatusCodes.EsperandoUsuario => "Esperando al usuario",
        TicketStatusCodes.Resuelto => "Resuelto",
        TicketStatusCodes.Cerrado => "Cerrado",
        _ => "Cancelado",
    };

    public const int WindowDays = 30;

    private const string CacheKey = "dashboard:summary";

    private async Task<GetDashboardSummaryResponse> BuildAsync(CancellationToken ct)
    {
        // v_asset_summary ya excluye activos borrados lógicamente.
        var assets = _context.VAssetSummaries.AsNoTracking();
        var inService = assets.Where(a => a.Status != AssetStatusCodes.DadoDeBaja);

        var byStatus = await assets
            .GroupBy(a => new { a.Status, a.StatusName })
            .Select(g => new CountItem(g.Key.Status!, g.Key.StatusName!, g.Count()))
            .ToListAsync(ct);

        var byType = await inService
            .GroupBy(a => new { a.AssetType, a.AssetTypeName })
            .Select(g => new CountItem(g.Key.AssetType!, g.Key.AssetTypeName!, g.Count()))
            .ToListAsync(ct);

        // Por ubicación desde v_asset_summary y no desde v_location_equipment_summary:
        // esa vista cuenta también los equipos dados de baja.
        var byLocation = await inService
            .Where(a => a.LocationCode != null)
            .GroupBy(a => new { a.LocationCode, a.LocationName })
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key.LocationName)
            .Take(10)
            .Select(g => new CountItem(g.Key.LocationCode!, g.Key.LocationName!, g.Count()))
            .ToListAsync(ct);

        var closed = new[] { IncidentStatusCodes.Resuelto, IncidentStatusCodes.Cerrado };
        var incidents = await _context.IncidentPriorities.AsNoTracking()
            .Where(p => !p.IsDeleted)
            .OrderBy(p => p.IncidentPriorityId)
            .Select(p => new CountItem(
                p.Code,
                p.Name,
                p.Incidents.Count(i => !closed.Contains(i.IncidentStatus.Code))))
            .ToListAsync(ct);

        // Misma regla que el calendario de /maintenance (GET /api/maintenance/schedule):
        // vencidos = PROGRAMADO con fecha pasada + preventivo completado cuya próxima
        // fecha ya pasó sin nada programado; por vencer = el resto dentro de la ventana.
        var schedule = await _maintenance.GetMaintenanceScheduleAsync(new GetMaintenanceScheduleQuery(WindowDays), ct);
        var now = schedule.GeneratedAt;
        var dueOverdue = schedule.DueWithoutSchedule.Count(m => m.NextMaintenanceAt < now);
        var overdue = schedule.Counts.Overdue + dueOverdue;
        var dueSoon = schedule.Counts.Upcoming + schedule.Counts.DueWithoutSchedule - dueOverdue;

        var today = DateOnly.FromDateTime(now);
        var limit = today.AddDays(WindowDays);
        var licensesExpired = await _context.SoftwareLicenses.CountAsync(l => l.ValidUntil < today, ct);
        var licensesSoon = await _context.SoftwareLicenses
            .CountAsync(l => l.ValidUntil >= today && l.ValidUntil <= limit, ct);

        var vouchersPending = await _context.CustodyVouchers
            .CountAsync(v => v.Status == CustodyVoucherStatusCodes.Pendiente, ct);

        return new GetDashboardSummaryResponse(
            TotalAssets: byStatus.Where(s => s.Code != AssetStatusCodes.DadoDeBaja).Sum(s => s.Count),
            AssetsByStatus: byStatus.OrderByDescending(s => s.Count).ToList(),
            AssetsByType: byType.OrderByDescending(t => t.Count).ThenBy(t => t.Name).ToList(),
            OpenIncidentsByPriority: incidents,
            PreventiveOverdue: overdue,
            PreventiveDueSoon: dueSoon,
            AssetsByLocation: byLocation,
            LicensesExpired: licensesExpired,
            LicensesExpiringSoon: licensesSoon,
            CustodyVouchersPending: vouchersPending,
            WindowDays: WindowDays,
            GeneratedAt: now);
    }

    
    public async Task<GetDashboardHistoryResponse> GetDashboardHistoryAsync(
        GetDashboardHistoryQuery query, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(query, cancellationToken);
        var key = $"dashboard:history:{query.Months}";
        if (_cache.TryGetValue(key, out GetDashboardHistoryResponse? cached) && cached is not null)
        {
            return cached;
        }

        var nowLocal = PdfLayout.MexicoTime(_timeProvider.GetUtcNow().UtcDateTime);
        var firstMonth = new DateOnly(nowLocal.Year, nowLocal.Month, 1).AddMonths(-(query.Months - 1));
        // Un día de margen en UTC: el mes local se decide abajo, fila por fila.
        var fromUtc = firstMonth.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc).AddDays(-1);

        var assets = await _context.Assets.Where(a => a.CreatedAt >= fromUtc).Select(a => a.CreatedAt).ToListAsync(cancellationToken);
        var incidents = await _context.Incidents.Where(i => i.ReportedAt >= fromUtc).Select(i => i.ReportedAt).ToListAsync(cancellationToken);
        var tickets = await _context.Tickets.Where(t => t.CreatedAt >= fromUtc).Select(t => t.CreatedAt).ToListAsync(cancellationToken);
        var disposals = await _context.AssetDisposals.Where(d => d.DisposedAt >= firstMonth).Select(d => d.DisposedAt).ToListAsync(cancellationToken);

        static string MonthOf(DateTime utc) => PdfLayout.MexicoTime(utc).ToString("yyyy-MM");

        var months = Enumerable.Range(0, query.Months).Select(i => firstMonth.AddMonths(i).ToString("yyyy-MM")).ToList();
        var createdBy = assets.GroupBy(MonthOf).ToDictionary(g => g.Key, g => g.Count());
        var incidentsBy = incidents.GroupBy(MonthOf).ToDictionary(g => g.Key, g => g.Count());
        var ticketsBy = tickets.GroupBy(MonthOf).ToDictionary(g => g.Key, g => g.Count());
        var disposedBy = disposals.GroupBy(d => d.ToString("yyyy-MM")).ToDictionary(g => g.Key, g => g.Count());

        var result = new GetDashboardHistoryResponse(months.Select(m => new DashboardMonth(
            m,
            createdBy.GetValueOrDefault(m),
            disposedBy.GetValueOrDefault(m),
            incidentsBy.GetValueOrDefault(m),
            ticketsBy.GetValueOrDefault(m))).ToList());

        _cache.Set(key, result, CacheFor);
        return result;
    
    }

    
    public async Task<GetDashboardOperationsResponse> GetDashboardOperationsAsync(
        GetDashboardOperationsQuery query, CancellationToken ct)
    {
        await _validation.ValidateAsync(query, ct);
        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
        var today = DateOnly.FromDateTime(PdfLayout.MexicoTime(nowUtc));
        var firstDay = today.AddDays(-(TrendDays - 1));
        // Un día de margen: el día local se decide abajo, fila por fila.
        var fromUtc = firstDay.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc).AddDays(-1);
        var weekStart = today.AddDays(-(((int)today.DayOfWeek + 6) % 7)); // lunes

        var tickets = _context.Tickets.AsNoTracking();
        var open = tickets.Where(t => TicketStatusCodes.Open.Contains(t.Status));

        var statusCounts = await tickets.GroupBy(t => t.Status)
            .Select(g => new { Code = g.Key, Count = g.Count() }).ToListAsync(ct);
        var byStatus = TicketStatusCodes.All
            .Select(c => new TicketCount(c, StatusName(c), statusCounts.FirstOrDefault(s => s.Code == c)?.Count ?? 0))
            .ToList();
        var openCount = byStatus.Where(s => TicketStatusCodes.Open.Contains(s.Code)).Sum(s => s.Count);
        var unassigned = await open.CountAsync(t => t.AssignedTo == null, ct);

        var byPriority = await _context.IncidentPriorities.AsNoTracking()
            .Where(p => !p.IsDeleted).OrderBy(p => p.IncidentPriorityId)
            .Select(p => new TicketCount(p.Code, p.Name,
                _context.Tickets.Count(t => t.IncidentPriorityId == p.IncidentPriorityId && TicketStatusCodes.Open.Contains(t.Status))))
            .ToListAsync(ct);

        var recent = await tickets.Where(t => t.CreatedAt >= fromUtc || t.ResolvedAt >= fromUtc || t.ClosedAt >= fromUtc)
            .Select(t => new { t.CreatedAt, t.ResolvedAt, t.ClosedAt }).ToListAsync(ct);
        static DateOnly Day(DateTime utc) => DateOnly.FromDateTime(PdfLayout.MexicoTime(utc));
        var created = recent.Where(t => t.CreatedAt >= fromUtc).GroupBy(t => Day(t.CreatedAt)).ToDictionary(g => g.Key, g => g.Count());
        // Cerrado = resuelto o, si nunca se resolvió, cerrado/cancelado.
        var closedDates = recent.Select(t => t.ResolvedAt ?? t.ClosedAt).Where(d => d is not null && d >= fromUtc).Select(d => Day(d!.Value));
        var closed = closedDates.GroupBy(d => d).ToDictionary(g => g.Key, g => g.Count());
        var trend = Enumerable.Range(0, TrendDays).Select(i => firstDay.AddDays(i))
            .Select(d => new TicketDay(d.ToString("yyyy-MM-dd"), created.GetValueOrDefault(d), closed.GetValueOrDefault(d)))
            .ToList();

        var resolved = recent.Where(t => t.ResolvedAt >= fromUtc).Select(t => (t.ResolvedAt!.Value - t.CreatedAt).TotalHours).ToList();

        var oldest = await open.OrderBy(t => t.AssignedTo == null ? 0 : 1).ThenBy(t => t.CreatedAt).Take(8)
            .Select(t => new OldestTicket(t.TicketId, t.Title, t.Status, t.IncidentPriority.Code, t.IncidentPriority.Name,
                t.AssignedToNavigation == null ? null : t.AssignedToNavigation.FirstName + " " + t.AssignedToNavigation.LastName,
                t.CreatedAt))
            .ToListAsync(ct);

        var warrantyLimit = today.AddDays(WarrantyDays);
        var warranties = await _context.AssetWarranties.AsNoTracking()
            .Where(w => !w.IsDeleted && !w.Asset.IsDeleted && w.Asset.AssetStatus.Code != AssetStatusCodes.DadoDeBaja
                && w.EndsOn >= today && w.EndsOn <= warrantyLimit)
            .Select(w => w.AssetId).Distinct().CountAsync(ct);

        var maintenanceLimit = nowUtc.AddDays(MaintenanceDays);
        var maintenance = await _context.MaintenanceRecords.AsNoTracking()
            .Where(m => !m.IsDeleted && m.PerformedAt == null && m.ScheduledAt != null
                && m.ScheduledAt >= nowUtc && m.ScheduledAt <= maintenanceLimit)
            .OrderBy(m => m.ScheduledAt).Take(8)
            .Select(m => new UpcomingMaintenance(m.MaintenanceRecordId, m.AssetId, m.Asset.InventoryCode, m.MaintenanceType.Name, m.ScheduledAt!.Value))
            .ToListAsync(ct);

        return new GetDashboardOperationsResponse(
            openCount, unassigned,
            created.GetValueOrDefault(today),
            created.Where(c => c.Key >= weekStart).Sum(c => c.Value),
            resolved.Count == 0 ? null : Math.Round(resolved.Average(), 1),
            byStatus, byPriority, trend, oldest, warranties, maintenance,
            TrendDays, WarrantyDays, MaintenanceDays, nowUtc);
    
    }

    
    public async Task<GetDashboardSummaryResponse> GetDashboardSummaryAsync(
        GetDashboardSummaryQuery query, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(query, cancellationToken);
        if (_cache.TryGetValue(CacheKey, out GetDashboardSummaryResponse? cached) && cached is not null)
        {
            return cached;
        }

        var summary = await BuildAsync(cancellationToken);
        _cache.Set(CacheKey, summary, CacheFor);
        return summary;
    
    }

}
