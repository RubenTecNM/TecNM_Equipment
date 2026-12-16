using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using TecnmInventario.Api.Common.Ai;
using TecnmInventario.Api.Common.Audit;
using TecnmInventario.Api.Common.Behaviors;
using TecnmInventario.Api.Common.Domain;
using TecnmInventario.Api.Common.Errors;
using TecnmInventario.Api.Common.Pdf;
using TecnmInventario.Api.Common.Security;
using TecnmInventario.Api.Core.Entities;
using TecnmInventario.Api.Data;
using TecnmInventario.Api.Modules.BulkImport;

using TecnmInventario.Api.Modules.Assets;

namespace TecnmInventario.Api.Modules.BulkImport;

public sealed class BulkImportService
{
    private readonly TecnmInventarioDbContext _context;
    private readonly AssetImportChecker _checker;
    private readonly ICurrentUserService _currentUser;
    private readonly IAuditLogService _auditLog;
    private readonly AiImportJobs _jobs;
    private readonly IAiClient _ai;
    private readonly IValidationRunner _validation;
    private readonly ITransactionRunner _transactions;

    public BulkImportService(
        TecnmInventarioDbContext context,
        AssetImportChecker checker,
        ICurrentUserService currentUser,
        IAuditLogService auditLog,
        AiImportJobs jobs,
        IAiClient ai,
        IValidationRunner validation,
        ITransactionRunner transactions)
    {
        _context = context;
        _checker = checker;
        _currentUser = currentUser;
        _auditLog = auditLog;
        _jobs = jobs;
        _ai = ai;
        _validation = validation;
        _transactions = transactions;
    }

    
    public async Task<CommitImportResponse> CommitImportAsync(
        CommitImportCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        return await _transactions.RunAsync<CommitImportResponse>(async () =>
        {
            var rows = await _checker.CheckAsync(AssetImportParser.Parse(command.File), cancellationToken);
            var invalid = rows.Count(r => !r.IsValid);
            if (invalid > 0)
            {
                throw new BusinessRuleViolationException(
                    $"El archivo tiene {invalid} fila(s) con errores. Corrígelas y vuelve a revisar el archivo; no se creó ningún activo.");
            }

            var status = await _context.AssetStatuses
                .FirstAsync(s => s.Code == AssetStatusCodes.Disponible && !s.IsDeleted, cancellationToken);
            var now = DateTime.UtcNow;
            var newManufacturers = await CreateManufacturersAsync(rows, command.File.FileName, now, cancellationToken);
            rows = rows.Select(r => r.NewManufacturer is null
                ? r
                : r with { ManufacturerId = newManufacturers[r.NewManufacturer].ManufacturerId }).ToList();
            var newModels = await CreateModelsAsync(rows, command.File.FileName, now, cancellationToken);
            // 3FN: fila sin modelo -> "Genérico" de (fabricante, tipo), uno por combinación.
            var generics = new Dictionary<(long, long?), long>();
            foreach (var key in rows.Where(r => r.ModelId is null && r.NewModel is null)
                         .Select(r => (r.AssetTypeId, r.ManufacturerId)).Distinct())
            {
                generics[key] = (await AssetModelResolver.ResolveAsync(_context, _auditLog,
                    key.AssetTypeId, key.ManufacturerId, null, _currentUser.UserId, cancellationToken)).ModelId;
            }

            var assets = rows.Select(r => new Asset
            {
                InventoryCode = r.InventoryCode!,
                AssetStatusId = status.AssetStatusId,
                ModelId = r.ModelId
                    ?? (r.NewModel is null ? generics[(r.AssetTypeId, r.ManufacturerId)] : newModels[ModelKey(r)].ModelId),
                CurrentLocationId = r.LocationId,
                SerialNumber = r.SerialNumber,
                Hostname = r.Hostname,
                Notes = r.Notes,
                CreatedAt = now,
                UpdatedAt = now,
                CreatedBy = _currentUser.UserId,
                Version = 1
            }).ToList();

            _context.Assets.AddRange(assets);
            await _context.SaveChangesAsync(cancellationToken);

            foreach (var a in assets)
            {
                await _auditLog.LogAsync(
                    tableName: "assets",
                    recordId: a.AssetId,
                    action: "INSERT",
                    oldData: null,
                    newData: new
                    {
                        a.InventoryCode, a.AssetStatusId, a.ModelId,
                        a.CurrentLocationId, a.SerialNumber, a.Hostname, a.Notes, a.Version,
                        Source = "CARGA_MASIVA", File = command.File.FileName
                    },
                    cancellationToken);
            }

            return new CommitImportResponse(assets.Count, assets.Select(a => a.AssetId).ToList());
    
        }, cancellationToken);
    }

    private async Task<Dictionary<string, Manufacturer>> CreateManufacturersAsync(
        IReadOnlyList<CheckedRow> rows, string fileName, DateTime now, CancellationToken cancellationToken)
    {
        var manufacturers = rows.Where(r => r.NewManufacturer is not null).Select(r => r.NewManufacturer!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(name => name, name => new Manufacturer
            {
                Name = name,
                CreatedAt = now,
                UpdatedAt = now,
                CreatedBy = _currentUser.UserId,
                Version = 1
            }, StringComparer.OrdinalIgnoreCase);
        if (manufacturers.Count == 0) return manufacturers;

        _context.Manufacturers.AddRange(manufacturers.Values);
        await _context.SaveChangesAsync(cancellationToken);
        foreach (var m in manufacturers.Values)
        {
            await _auditLog.LogAsync(
                tableName: "manufacturers",
                recordId: m.ManufacturerId,
                action: "INSERT",
                oldData: null,
                newData: new { m.Name, m.Version, Source = "CARGA_MASIVA", File = fileName },
                cancellationToken);
        }
        return manufacturers;
    }

    private static (long?, long, string) ModelKey(CheckedRow row)
        => (row.ManufacturerId, row.AssetTypeId, row.NewModel!.ToUpperInvariant());

    // Un modelo por fabricante, tipo y nombre (3FN), aunque venga en varias filas.
    private async Task<Dictionary<(long?, long, string), Model>> CreateModelsAsync(
        IReadOnlyList<CheckedRow> rows, string fileName, DateTime now, CancellationToken cancellationToken)
    {
        var models = rows.Where(r => r.NewModel is not null).DistinctBy(ModelKey).ToDictionary(ModelKey, r => new Model
        {
            ManufacturerId = r.ManufacturerId,
            AssetTypeId = r.AssetTypeId,
            ModelName = r.NewModel!,
            CreatedAt = now,
            UpdatedAt = now,
            CreatedBy = _currentUser.UserId,
            Version = 1
        });
        if (models.Count == 0) return models;

        _context.Models.AddRange(models.Values);
        await _context.SaveChangesAsync(cancellationToken);
        foreach (var m in models.Values)
        {
            await _auditLog.LogAsync(
                tableName: "models",
                recordId: m.ModelId,
                action: "INSERT",
                oldData: null,
                newData: new { m.ModelName, m.ManufacturerId, m.AssetTypeId, m.Version, Source = "CARGA_MASIVA", File = fileName },
                cancellationToken);
        }
        return models;
    }

    
    public async Task<GeneratedFile> GetAiJobResultAsync(
        GetAiJobResultQuery query, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(query, cancellationToken);
        var userId = _currentUser.UserId ?? throw new ForbiddenAccessException("Sesión no válida.");
        var job = _jobs.Get(query.JobId, userId);
        return (job.Result
            ?? throw new BusinessRuleViolationException("La conversión todavía no termina."));
    
    }

    
    public async Task<AiJobSnapshot> GetAiJobAsync(
        GetAiJobQuery query, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(query, cancellationToken);
        var userId = _currentUser.UserId ?? throw new ForbiddenAccessException("Sesión no válida.");
        return _jobs.Get(query.JobId, userId).Snapshot();
    
    }

    
    public async Task<GetAiStatusResponse> GetAiStatusAsync(
        GetAiStatusQuery query, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(query, cancellationToken);
        return new(await _ai.IsAvailableAsync(cancellationToken));
    
    }

    
    public async Task<GeneratedFile> GetImportTemplateAsync(
        GetImportTemplateQuery query, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(query, cancellationToken);
        var types = await _context.AssetTypes.AsNoTracking().Where(t => !t.IsDeleted).OrderBy(t => t.Name)
            .Select(t => new { t.Code, t.Name }).ToListAsync(cancellationToken);
        var locations = await _context.Locations.AsNoTracking().OrderBy(l => l.Code)
            .Select(l => new { l.Code, l.Name }).ToListAsync(cancellationToken);
        var manufacturers = await _context.Manufacturers.AsNoTracking().Where(m => !m.IsDeleted).OrderBy(m => m.Name)
            .Select(m => m.Name).ToListAsync(cancellationToken);

        using var book = new XLWorkbook();
        var sheet = book.Worksheets.Add("Activos");
        for (var c = 0; c < AssetImportParser.Columns.Length; c++)
        {
            sheet.Cell(1, c + 1).Value = AssetImportParser.Columns[c];
            sheet.Cell(1, c + 1).Style.Font.SetBold();
        }
        sheet.Cell(1, 1).Style.Fill.SetBackgroundColor(XLColor.LightYellow);
        sheet.Cell(1, 2).Style.Fill.SetBackgroundColor(XLColor.LightYellow);
        var example = new[] { "TEC-0001", types.FirstOrDefault()?.Code ?? "PC", manufacturers.FirstOrDefault() ?? "", "", "SN123456", "lab-1-pc01", locations.FirstOrDefault()?.Code ?? "", "Equipo de ejemplo" };
        sheet.Columns().AdjustToContents();

        // En su propia hoja: la carga solo lee la primera, así que el ejemplo nunca se importa como un equipo.
        var help = book.Worksheets.Add("Ejemplo");
        help.Cell(1, 1).Value = "Llena la hoja Activos desde la fila 2. Amarillo = obligatorio. tipo: código o nombre; ubicacion: código; fabricante y modelo: libres, si no existen se crean.";
        help.Cell(1, 1).Style.Font.SetItalic();
        for (var c = 0; c < example.Length; c++)
        {
            help.Cell(3, c + 1).Value = AssetImportParser.Columns[c];
            help.Cell(3, c + 1).Style.Font.SetBold();
            help.Cell(4, c + 1).Value = example[c];
        }
        help.Columns().AdjustToContents(3, 4);

        var catalogs = book.Worksheets.Add("Catálogos");
        catalogs.Cell(1, 1).Value = "Tipo (código)"; catalogs.Cell(1, 2).Value = "Tipo (nombre)";
        catalogs.Cell(1, 4).Value = "Ubicación (código)"; catalogs.Cell(1, 5).Value = "Ubicación (nombre)";
        catalogs.Cell(1, 7).Value = "Fabricante";
        catalogs.Row(1).Style.Font.SetBold();
        for (var i = 0; i < types.Count; i++) { catalogs.Cell(i + 2, 1).Value = types[i].Code; catalogs.Cell(i + 2, 2).Value = types[i].Name; }
        for (var i = 0; i < locations.Count; i++) { catalogs.Cell(i + 2, 4).Value = locations[i].Code; catalogs.Cell(i + 2, 5).Value = locations[i].Name; }
        for (var i = 0; i < manufacturers.Count; i++) catalogs.Cell(i + 2, 7).Value = manufacturers[i];
        catalogs.Columns().AdjustToContents();

        using var stream = new MemoryStream();
        book.SaveAs(stream);
        return new GeneratedFile(stream.ToArray(), GeneratedFile.Xlsx, "plantilla-carga-activos.xlsx");
    
    }

    
    public async Task<PreviewImportResponse> PreviewImportAsync(
        PreviewImportQuery query, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(query, cancellationToken);
        var rows = await _checker.CheckAsync(AssetImportParser.Parse(query.File), cancellationToken);
        return new PreviewImportResponse(
            rows.Count,
            rows.Count(r => r.IsValid),
            rows.Select(r => new PreviewRow(r.RowNumber, r.InventoryCode, r.TypeName, r.LocationName, r.Errors, r.NewManufacturer, r.NewModel)).ToList());
    
    }

    
    public async Task<StartAiConvertResponse> StartAiConvertAsync(
        StartAiConvertCommand command, CancellationToken cancellationToken)
    {
        await _validation.ValidateAsync(command, cancellationToken);
        var userId = _currentUser.UserId ?? throw new ForbiddenAccessException("Sesión no válida.");
        if (!await _ai.IsAvailableAsync(cancellationToken))
            throw new BusinessRuleViolationException("El asistente IA no está disponible. Usa la plantilla o pide al administrador que lo encienda.");
        return new StartAiConvertResponse(_jobs.Enqueue(userId, command.File).Id);
    
    }

}
