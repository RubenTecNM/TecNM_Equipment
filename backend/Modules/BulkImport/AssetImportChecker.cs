using Microsoft.EntityFrameworkCore;
using TecnmInventario.Api.Common.Domain;
using TecnmInventario.Api.Data;

namespace TecnmInventario.Api.Modules.BulkImport;

public sealed record CheckedRow(
    int RowNumber,
    string? InventoryCode,
    string? TypeName,
    string? LocationName,
    IReadOnlyList<string> Errors,
    long AssetTypeId,
    long? ManufacturerId,
    long? ModelId,
    long? LocationId,
    string? SerialNumber,
    string? Hostname,
    string? Notes,
    // No están en el catálogo: se crean al confirmar la carga.
    string? NewManufacturer,
    string? NewModel)
{
    public bool IsValid => Errors.Count == 0;
}

/// <summary>
/// Mismas reglas que el alta de un activo (CreateAssetValidator) aplicadas a todo el
/// archivo, más códigos repetidos dentro del archivo. Los catálogos se cargan una
/// vez (no una consulta por fila).
/// </summary>
public sealed class AssetImportChecker
{
    private readonly TecnmInventarioDbContext _context;

    public AssetImportChecker(TecnmInventarioDbContext context)
    {
        _context = context;
    }

    public async Task<IReadOnlyList<CheckedRow>> CheckAsync(IReadOnlyList<ImportRow> rows, CancellationToken ct)
    {
        var types = await _context.AssetTypes.AsNoTracking().Where(t => !t.IsDeleted)
            .Select(t => new { t.AssetTypeId, t.Code, t.Name }).ToListAsync(ct);
        var manufacturers = await _context.Manufacturers.IgnoreQueryFilters(["SoftDelete"]).AsNoTracking()
            .Select(m => new { m.ManufacturerId, m.Name, m.IsDeleted }).ToListAsync(ct);
        var models = await _context.Models.IgnoreQueryFilters(["SoftDelete"]).AsNoTracking()
            .Select(m => new { m.ModelId, m.ModelName, m.ManufacturerId, m.AssetTypeId, m.IsDeleted }).ToListAsync(ct);
        var locations = await _context.Locations.AsNoTracking()
            .Select(l => new { l.LocationId, l.Code, l.Name }).ToListAsync(ct);

        var codes = rows.Select(r => r[AssetImportParser.Code]).Where(c => c != null).Cast<string>().Distinct().ToList();
        // IgnoreQueryFilters no aplica (assets no tiene filtro): el código es único aun entre borrados.
        var taken = (await _context.Assets.AsNoTracking().Where(a => codes.Contains(a.InventoryCode))
            .Select(a => a.InventoryCode).ToListAsync(ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var repeated = rows.GroupBy(r => r[AssetImportParser.Code] ?? "", StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Key != "" && g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

        static bool Same(string a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        return rows.Select(row =>
        {
            var errors = new List<string>();
            var code = row[AssetImportParser.Code];
            if (code is null) errors.Add("Falta el código de inventario.");
            else if (code.Length > DbFieldLengths.Assets.InventoryCode) errors.Add($"El código pasa de {DbFieldLengths.Assets.InventoryCode} caracteres.");
            else if (taken.Contains(code)) errors.Add("Ese código de inventario ya está en uso.");
            else if (repeated.Contains(code)) errors.Add("El código se repite en el archivo.");

            var typeText = row[AssetImportParser.Type];
            var type = typeText is null ? null : types.FirstOrDefault(t => Same(t.Code, typeText) || Same(t.Name, typeText));
            if (typeText is null) errors.Add("Falta el tipo de activo.");
            else if (type is null) errors.Add($"El tipo \"{typeText}\" no existe (usa el código o el nombre de la hoja Catálogos).");

            var manufacturerText = row[AssetImportParser.Manufacturer];
            var manufacturer = manufacturers.FirstOrDefault(m => !m.IsDeleted && Same(m.Name, manufacturerText));
            string? newManufacturer = null;
            if (manufacturerText is not null && manufacturer is null)
            {
                // El nombre es único aun entre borrados: crearlo otra vez fallaría.
                if (manufacturers.Any(m => Same(m.Name, manufacturerText))) errors.Add($"El fabricante \"{manufacturerText}\" está eliminado del catálogo.");
                else if (manufacturerText.Length > DbFieldLengths.Manufacturers.Name) errors.Add($"El fabricante pasa de {DbFieldLengths.Manufacturers.Name} caracteres.");
                else newManufacturer = manufacturerText;
            }

            var modelText = row[AssetImportParser.Model];
            long? modelId = null;
            string? newModel = null;
            if (modelText is not null)
            {
                // 3FN: el modelo es de un tipo; uno con el mismo nombre de otro tipo es otro modelo (se crea).
                var matches = models.Where(m => Same(m.ModelName, modelText) && m.AssetTypeId == type?.AssetTypeId
                    && (manufacturerText is null || (manufacturer is not null && m.ManufacturerId == manufacturer.ManufacturerId))).ToList();
                var candidates = matches.Where(m => !m.IsDeleted).ToList();
                if (candidates.Count == 1) modelId = candidates[0].ModelId;
                else if (candidates.Count > 1) errors.Add($"Hay varios modelos \"{modelText}\"; indica también el fabricante.");
                // El nombre es único por fabricante y tipo aun entre borrados: crearlo otra vez fallaría.
                else if (matches.Count > 0) errors.Add($"El modelo \"{modelText}\" está eliminado del catálogo.");
                else if (modelText.Length > DbFieldLengths.Models.ModelName) errors.Add($"El modelo pasa de {DbFieldLengths.Models.ModelName} caracteres.");
                else newModel = modelText;
            }

            var locationText = row[AssetImportParser.Location];
            var location = locationText is null ? null : locations.FirstOrDefault(l => Same(l.Code, locationText));
            if (locationText is not null && location is null) errors.Add($"La ubicación \"{locationText}\" no existe (usa su código).");

            var serial = row[AssetImportParser.Serial];
            if (serial?.Length > DbFieldLengths.Assets.SerialNumber) errors.Add($"La serie pasa de {DbFieldLengths.Assets.SerialNumber} caracteres.");
            var hostname = row[AssetImportParser.Hostname];
            if (hostname?.Length > DbFieldLengths.Assets.Hostname) errors.Add($"El hostname pasa de {DbFieldLengths.Assets.Hostname} caracteres.");

            return new CheckedRow(row.RowNumber, code, type?.Name, location?.Name, errors,
                type?.AssetTypeId ?? 0, manufacturer?.ManufacturerId, modelId, location?.LocationId,
                serial, hostname, row[AssetImportParser.Notes], newManufacturer, newModel);
        }).ToList();
    }
}
