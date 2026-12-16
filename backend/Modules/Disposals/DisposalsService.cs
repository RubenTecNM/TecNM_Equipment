using Microsoft.EntityFrameworkCore;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using TecnmInventario.Api.Common.Audit;
using TecnmInventario.Api.Common.Behaviors;
using TecnmInventario.Api.Common.Domain;
using TecnmInventario.Api.Common.Errors;
using TecnmInventario.Api.Common.Pagination;
using TecnmInventario.Api.Common.Pdf;
using TecnmInventario.Api.Common.Persistence;
using TecnmInventario.Api.Common.Security;
using TecnmInventario.Api.Core.Entities;
using TecnmInventario.Api.Data;
using TecnmInventario.Api.Modules.Assets;
using TecnmInventario.Api.Modules.Maintenance;
using Unit = QuestPDF.Infrastructure.Unit;

namespace TecnmInventario.Api.Modules.Disposals;

public sealed class DisposalsService
{
    private readonly TecnmInventarioDbContext _context;
    private readonly ICurrentUserService _currentUser;
    private readonly IAuditLogService _auditLog;
    private readonly IAssetStatusChanger _assetStatusChanger;
    private readonly IValidationRunner _validation;
    private readonly ITransactionRunner _transactions;

    public DisposalsService(
        TecnmInventarioDbContext context,
        ICurrentUserService currentUser,
        IAuditLogService auditLog,
        IAssetStatusChanger assetStatusChanger,
        IValidationRunner validation,
        ITransactionRunner transactions)
    {
        _context = context;
        _currentUser = currentUser;
        _auditLog = auditLog;
        _assetStatusChanger = assetStatusChanger;
        _validation = validation;
        _transactions = transactions;
    }

    /// <summary>
    /// Cancela todos los mantenimientos PROGRAMADOS del activo (con el activo ya
    /// bloqueado: el activo es siempre el primer lock) y audita cada uno.
    /// Movido desde UpdateAssetStatus (M.3), que ya no acepta DADO_DE_BAJA.
    /// </summary>
    private async Task CancelScheduledMaintenanceAsync(long assetId, long userId, CancellationToken cancellationToken)
    {
        var scheduled = await _context.MaintenanceRecords
            .Where(m => m.AssetId == assetId && m.Status == MaintenanceStatusCodes.Programado && !m.IsDeleted)
            .OrderBy(m => m.MaintenanceRecordId)
            .ToListAsync(cancellationToken);

        if (scheduled.Count == 0)
        {
            return;
        }

        foreach (var record in scheduled)
        {
            record.Status = MaintenanceStatusCodes.Cancelado;
            record.CancelledAt = DateTime.UtcNow;
            record.CancellationReason = "Cancelado por baja del activo.";
            record.UpdatedBy = userId;
        }

        await _context.SaveChangesAsync(cancellationToken);

        foreach (var record in scheduled)
        {
            await _auditLog.LogAsync(
                tableName: "maintenance_records",
                recordId: record.MaintenanceRecordId,
                action: "UPDATE",
                oldData: new { Status = MaintenanceStatusCodes.Programado },
                newData: new
                {
                    Status = MaintenanceStatusCodes.Cancelado,
                    record.CancelledAt,
                    record.CancellationReason
                },
                cancellationToken);
        }
    }


    public async Task<CreateDisposalResponse> CreateDisposalAsync(
        CreateDisposalCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        var userId = _currentUser.UserId ?? throw new UnauthorizedAccessException();

        var asset = await _context.Assets
            .Include(a => a.AssetStatus)
            .FirstOrDefaultAsync(a => a.AssetId == command.AssetId && !a.IsDeleted, cancellationToken)
            ?? throw new KeyNotFoundException("El activo solicitado no existe.");

        // Regla 19: la baja decide según otras filas (incidentes, asignaciones,
        // mantenimientos). Transacción propia, el activo es SIEMPRE el primer lock,
        // se recarga y se compara la versión fresca; solo entonces se valida y muta.
        // Acta + cancelación de programados + estado del activo + audit_log: todo o nada.
        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);

        var lockedAsset = await AssetRowLock.LockAsync(_context, asset.AssetId, cancellationToken);
        await _context.Entry(asset).ReloadAsync(cancellationToken);

        if (asset.IsDeleted)
        {
            throw new BusinessRuleViolationException(
                $"No se puede dar de baja el activo #{asset.AssetId}: está eliminado lógicamente.");
        }

        // Concurrencia optimista contra la versión fresca, tras el lock (409).
        if (asset.Version != command.ExpectedVersion)
            throw new DbUpdateConcurrencyException("El activo fue modificado por otra persona.");

        if (lockedAsset.AssetStatusCode == AssetStatusCodes.DadoDeBaja
            || await _context.AssetDisposals.AnyAsync(d => d.AssetId == asset.AssetId, cancellationToken))
        {
            throw new BusinessRuleViolationException("El activo ya fue dado de baja.");
        }

        var openCodes = IncidentStatusCodes.Open.ToArray();
        var openIncidents = await _context.Incidents.CountAsync(
            i => i.AssetId == asset.AssetId && openCodes.Contains(i.IncidentStatus.Code), cancellationToken);
        if (openIncidents > 0)
        {
            throw new BusinessRuleViolationException(
                $"El activo tiene {openIncidents} incidente(s) abierto(s); resuélvalos antes de darlo de baja.");
        }

        if (await _context.AssetAssignments.AnyAsync(a => a.AssetId == asset.AssetId && a.ReturnedAt == null, cancellationToken))
        {
            throw new BusinessRuleViolationException(
                "El activo tiene una asignación activa; regístrese la devolución antes de darlo de baja.");
        }

        // M.3 (I4): la baja exige que no haya mantenimiento EN_CURSO.
        if (await _context.MaintenanceRecords.AnyAsync(
                m => m.AssetId == asset.AssetId && m.Status == MaintenanceStatusCodes.EnCurso && !m.IsDeleted,
                cancellationToken))
        {
            throw new BusinessRuleViolationException(
                "El activo tiene un mantenimiento en curso. Ciérralo o cancélalo antes de darlo de baja.");
        }

        var reasonCode = await _context.DisposalReasons
            .Where(r => r.DisposalReasonId == command.DisposalReasonId && !r.IsDeleted)
            .Select(r => r.Code)
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new BusinessRuleViolationException("El motivo de baja especificado no existe.");

        var folio = command.Folio.Trim();
        if (await _context.AssetDisposals.AnyAsync(d => d.Folio == folio, cancellationToken))
            throw new BusinessRuleViolationException($"Ya existe una baja con el folio {folio}.");

        // M.3 (I4): los PROGRAMADOS se cancelan en esta misma transacción, antes de la baja.
        await CancelScheduledMaintenanceAsync(asset.AssetId, userId, cancellationToken);

        var disposal = new AssetDisposal
        {
            AssetId = asset.AssetId,
            DisposalReasonId = command.DisposalReasonId,
            Folio = folio,
            Dictamen = string.IsNullOrWhiteSpace(command.Dictamen) ? null : command.Dictamen.Trim(),
            DisposedAt = command.DisposedAt ?? DateOnly.FromDateTime(DateTime.UtcNow),
            CreatedBy = userId,
            UpdatedBy = userId,
            Version = 1
        };
        _context.AssetDisposals.Add(disposal);

        // ChangeAsync guarda todo lo pendiente (la baja incluida) junto con el estado.
        var change = await _assetStatusChanger.ChangeAsync(
            asset, AssetStatusCodes.DadoDeBaja, $"Baja formal, folio {folio}", cancellationToken);

        await _auditLog.LogAsync(
            tableName: "asset_disposals",
            recordId: disposal.AssetDisposalId,
            action: "INSERT",
            oldData: null,
            newData: new
            {
                disposal.AssetDisposalId,
                disposal.AssetId,
                Reason = reasonCode,
                disposal.Folio,
                disposal.DisposedAt,
                disposal.Dictamen
            },
            cancellationToken);

        await transaction.CommitAsync(cancellationToken);

        return new CreateDisposalResponse(
            disposal.AssetDisposalId, asset.AssetId, disposal.Folio, disposal.DisposedAt,
            change.NewStatusCode, change.NewVersion);

    }


    public async Task<GeneratedFile> GetDisposalActAsync(
        GetDisposalActQuery query, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(query, cancellationToken);
        var d = await _context.AssetDisposals.AsNoTracking()
            .Where(x => x.AssetDisposalId == query.AssetDisposalId)
            .Select(x => new
            {
                x.Folio,
                x.DisposedAt,
                x.Dictamen,
                Reason = x.DisposalReason.Name,
                x.Asset.InventoryCode,
                AssetType = x.Asset.Model.AssetType.Name,
                Manufacturer = x.Asset.Model.Manufacturer != null ? x.Asset.Model.Manufacturer.Name : null,
                Model = x.Asset.Model.ModelName,
                x.Asset.SerialNumber,
                x.Asset.Hostname,
                Location = x.Asset.CurrentLocation != null ? x.Asset.CurrentLocation.Name : null,
                RegisteredBy = x.CreatedByNavigation != null
                    ? x.CreatedByNavigation.FirstName + " " + x.CreatedByNavigation.LastName : null,
                x.CreatedAt
            })
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new KeyNotFoundException("La baja solicitada no existe.");

        var now = DateTime.UtcNow;
        var pdf = QuestPDF.Fluent.Document.Create(doc => doc.Page(page =>
        {
            page.Size(PageSizes.Letter);
            page.Margin(2, Unit.Centimetre);
            page.DefaultTextStyle(s => s.FontSize(10.5f));
            page.Header().Element(c => PdfLayout.Header(c, "Acta de baja de activo", $"Folio {d.Folio}"));
            page.Content().PaddingTop(8).Column(col =>
            {
                col.Spacing(14);
                col.Item().Text(t =>
                {
                    t.Span("El ");
                    t.Span($"{d.DisposedAt:dd/MM/yyyy}").Bold();
                    t.Span(" se da de baja definitiva del inventario el activo descrito a continuación, por el motivo ");
                    t.Span(d.Reason).Bold();
                    t.Span(". A partir de esta fecha el equipo no se asigna, mueve ni recibe mantenimiento.");
                });

                col.Item().Text("Datos del activo").Bold().FontColor(PdfLayout.Navy);
                col.Item().Table(table =>
                {
                    table.ColumnsDefinition(c => { c.ConstantColumn(130); c.RelativeColumn(); });
                    void Row(string label, string? value)
                    {
                        table.Cell().PaddingVertical(3).Text(label).FontColor(Colors.Grey.Darken2);
                        table.Cell().PaddingVertical(3).Text(string.IsNullOrWhiteSpace(value) ? "—" : value);
                    }
                    Row("Código de inventario", d.InventoryCode);
                    Row("Tipo", d.AssetType);
                    Row("Marca y modelo", string.Join(" ", new[] { d.Manufacturer, d.Model }.Where(v => v != null)));
                    Row("Número de serie", d.SerialNumber);
                    Row("Hostname", d.Hostname);
                    Row("Última ubicación", d.Location);
                });

                col.Item().Text("Dictamen técnico").Bold().FontColor(PdfLayout.Navy);
                col.Item().Text(string.IsNullOrWhiteSpace(d.Dictamen) ? "Sin dictamen registrado." : d.Dictamen);

                col.Item().Text($"Baja registrada en el sistema por {d.RegisteredBy ?? "—"} el {PdfLayout.MexicoTime(d.CreatedAt):dd/MM/yyyy HH:mm}.")
                    .FontSize(9).FontColor(Colors.Grey.Darken1);

                col.Item().PaddingTop(50).Row(row =>
                {
                    foreach (var role in new[] { "Elaboró", "Revisó", "Autorizó" })
                    {
                        row.RelativeItem().PaddingHorizontal(10).Column(sig =>
                        {
                            sig.Item().BorderTop(0.8f).BorderColor(Colors.Grey.Darken2).PaddingTop(4)
                                .AlignCenter().Text(role).FontSize(9);
                            sig.Item().AlignCenter().Text("Nombre y firma").FontSize(8).FontColor(Colors.Grey.Darken1);
                        });
                    }
                });
            });
            page.Footer().Element(c => PdfLayout.Footer(c, now));
        })).GeneratePdf();

        return new GeneratedFile(pdf, GeneratedFile.Pdf, $"acta-baja-{d.Folio}.pdf");

    }


    public async Task<PagedResult<GetDisposalsResponse>> GetDisposalsAsync(
        GetDisposalsQuery query, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(query, cancellationToken);
        var disposals = _context.AssetDisposals.AsNoTracking();

        if (query.AssetId.HasValue)
        {
            var assetId = query.AssetId.Value;
            disposals = disposals.Where(d => d.AssetId == assetId);
        }

        if (query.DisposalReasonId.HasValue)
        {
            var reasonId = query.DisposalReasonId.Value;
            disposals = disposals.Where(d => d.DisposalReasonId == reasonId);
        }

        // Busca por folio o código de inventario.
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var term = query.Search.Trim().ToLower();
            disposals = disposals.Where(d =>
                d.Folio.ToLower().Contains(term) || d.Asset.InventoryCode.ToLower().Contains(term));
        }

        var totalCount = await disposals.CountAsync(cancellationToken);

        var items = await disposals
            .OrderByDescending(d => d.DisposedAt)
            .ThenByDescending(d => d.AssetDisposalId)
            .Skip((query.PageNumber - 1) * query.PageSize)
            .Take(query.PageSize)
            .Select(d => new GetDisposalsResponse(
                d.AssetDisposalId,
                d.AssetId,
                d.Asset.InventoryCode,
                d.Asset.Model.AssetType.Name,
                d.DisposalReason.Code,
                d.DisposalReason.Name,
                d.Folio,
                d.Dictamen,
                d.DisposedAt,
                d.CreatedByNavigation != null ? d.CreatedByNavigation.Username : null,
                d.CreatedAt))
            .ToListAsync(cancellationToken);

        return new PagedResult<GetDisposalsResponse>(items, query.PageNumber, query.PageSize, totalCount);

    }

}
