using System.Text;
using ClosedXML.Excel;
using TecnmInventario.Api.Common.Audit;
using TecnmInventario.Api.Common.Errors;
using TecnmInventario.Api.Modules.BulkImport;

namespace TecnmInventario.Api.Tests.Integration;

/// <summary>
/// Carga masiva de activos: lectura de CSV (comillas, punto y coma, encabezados
/// con acentos) y Excel, mismas reglas que el alta individual y todo-o-nada al
/// confirmar, sobre PostgreSQL real.
/// </summary>
[Trait("Category", "Integration")]
public sealed class BulkImportIntegrationTests : PostgresTestBase
{
    public BulkImportIntegrationTests(PostgresContainerFixture fixture)
        : base(fixture)
    {
    }

    private static ImportFile Csv(string text) => new("activos.csv", Encoding.UTF8.GetBytes("﻿" + text));

    [Fact]
    public void Parser_lee_csv_con_punto_y_coma_comillas_y_encabezados_con_acentos()
    {
        var rows = AssetImportParser.Parse(Csv(
            "Código Inventario;Tipo;Notas;Columna extra\r\nTEC-1;PC;\"Dice \"\"hola\"\"; con punto y coma\";x\r\n\r\nTEC-2;PC;;\r\n"));

        Assert.Equal(2, rows.Count);
        Assert.Equal(("TEC-1", 2), (rows[0][AssetImportParser.Code], rows[0].RowNumber));
        Assert.Equal("Dice \"hola\"; con punto y coma", rows[0][AssetImportParser.Notes]);
        Assert.Null(rows[1][AssetImportParser.Notes]);
        Assert.Equal(4, rows[1].RowNumber);
    }

    [Fact]
    public void Parser_rechaza_columnas_obligatorias_faltantes_y_demasiadas_filas()
    {
        Assert.Throws<BusinessRuleViolationException>(() => AssetImportParser.Parse(Csv("codigo_inventario,serie\nTEC-1,123\n")));
        var many = "codigo_inventario,tipo\n" + string.Concat(Enumerable.Range(1, ImportFile.MaxRows + 1).Select(i => $"T-{i},PC\n"));
        Assert.Throws<BusinessRuleViolationException>(() => AssetImportParser.Parse(Csv(many)));
    }

    [DockerFact]
    public async Task Excel_valido_crea_todo_y_audita_y_con_un_error_no_crea_nada()
    {
        await using var db = await CreateDatabaseAsync();
        using var h = await AssetFlowsHarness.CreatePostgresAsync(db);
        var existing = h.AddAsset(Common.Domain.AssetStatusCodes.Disponible);
        var typeCode = h.Context.AssetTypes.First().Code;
        var typeName = h.Context.AssetTypes.First().Name;
        var user = new FakeCurrentUser();
        var checker = new AssetImportChecker(h.Context);

        // Con errores: código ya usado, repetido en el archivo, tipo y ubicación inexistentes.
        var bad = Xlsx(
            new[] { existing.InventoryCode, typeCode, "INT-ALM" },
            new[] { "ZZ-IMP-1", "NO_EXISTE", "INT-ALM" },
            new[] { "ZZ-IMP-2", typeName, "NO-EXISTE" },
            new[] { "ZZ-IMP-2", typeCode, "" });
        var service = new BulkImportService(h.Context, checker, user, new AuditLogService(h.Context, user), null!, null!, TestRunners.NoValidators, TestRunners.Inline);
        var preview = await service.PreviewImportAsync(new PreviewImportQuery(bad), default);
        Assert.Equal((4, 0), (preview.TotalRows, preview.ValidRows));
        Assert.Contains(preview.Rows[0].Errors, e => e.Contains("ya está en uso"));
        Assert.Contains(preview.Rows[1].Errors, e => e.Contains("NO_EXISTE"));
        Assert.Contains(preview.Rows[2].Errors, e => e.Contains("NO-EXISTE"));
        Assert.Contains(preview.Rows[3].Errors, e => e.Contains("se repite"));

                await Assert.ThrowsAsync<BusinessRuleViolationException>(() => service.CommitImportAsync(new CommitImportCommand(bad), default));
        Assert.Equal(0, await db.CountAsync("assets", "inventory_code like 'ZZ-IMP-%'"));

        // Válido: tipo por código o por nombre, ubicación por código.
        var good = Xlsx(
            new[] { "ZZ-IMP-1", typeCode, "INT-ALM" },
            new[] { "ZZ-IMP-2", typeName.ToUpperInvariant(), "" });
        var result = await service.CommitImportAsync(new CommitImportCommand(good), default);

        Assert.Equal(2, result.Created);
        Assert.Equal(2, await db.CountAsync("assets", "inventory_code like 'ZZ-IMP-%'"));
        Assert.Equal(2, await db.CountAsync("audit_log", "table_name = 'assets' and action = 'INSERT' and new_data ->> 'Source' = 'CARGA_MASIVA'"));
    }

    [DockerFact]
    public async Task Fabricante_y_modelo_que_no_existen_se_crean_una_vez_y_se_reutilizan()
    {
        await using var db = await CreateDatabaseAsync();
        using var h = await AssetFlowsHarness.CreatePostgresAsync(db);
        var typeCode = h.Context.AssetTypes.First().Code;
        var maker = new Core.Entities.Manufacturer { Name = "ZZ-FAB", Version = 1 };
        h.Context.Manufacturers.AddRange(maker, new Core.Entities.Manufacturer { Name = "ZZ-FAB-BORRADO", IsDeleted = true, Version = 1 });
        await h.Context.SaveChangesAsync();
        h.Context.Models.Add(new Core.Entities.Model { ManufacturerId = maker.ManufacturerId, AssetTypeId = h.Context.AssetTypes.First().AssetTypeId, ModelName = "ZZ Borrado", IsDeleted = true, Version = 1 });
        await h.Context.SaveChangesAsync();
        var user = new FakeCurrentUser();
        var service = new BulkImportService(h.Context, new AssetImportChecker(h.Context), user, new AuditLogService(h.Context, user), null!, null!, TestRunners.NoValidators, TestRunners.Inline);
        const string header = "codigo_inventario,tipo,fabricante,modelo\n";

        // Eliminados del catálogo o demasiado largos siguen siendo error.
        var bad = await service.PreviewImportAsync(new PreviewImportQuery(Csv(header
            + $"ZZ-M-0,{typeCode},ZZ-fab-borrado,\nZZ-M-1,{typeCode},{new string('f', 151)},\nZZ-M-2,{typeCode},ZZ-FAB,ZZ Borrado\nZZ-M-3,{typeCode},ZZ-FAB,{new string('x', 151)}\n")), default);
        Assert.Equal(0, bad.ValidRows);
        Assert.All(bad.Rows, r => Assert.Equal((null, null), (r.NewManufacturer, r.NewModel)));

        var file = Csv(header
            + $"ZZ-M-1,{typeCode},ZZ-FAB,ZZ Libre 7010\nZZ-M-2,{typeCode},zz-fab,zz libre 7010\nZZ-M-3,{typeCode},,ZZ Sin marca\n");
        var preview = await service.PreviewImportAsync(new PreviewImportQuery(file), default);
        Assert.Equal((3, 3), (preview.TotalRows, preview.ValidRows));
        Assert.Equal("ZZ Libre 7010", preview.Rows[0].NewModel);
        Assert.Equal(1, await db.CountAsync("models", "model_name ilike 'ZZ %'")); // revisar no escribe

        await service.CommitImportAsync(new CommitImportCommand(file), default);
        Assert.Equal(1, await db.CountAsync("models", $"model_name = 'ZZ Libre 7010' and manufacturer_id = {maker.ManufacturerId} and asset_type_id is not null"));
        Assert.Equal(3, await db.CountAsync("models", "model_name ilike 'ZZ %'"));
        Assert.Equal(2, await db.CountAsync("assets", "model_id = (select model_id from inventario.models where model_name = 'ZZ Libre 7010')"));
        Assert.Equal(2, await db.CountAsync("audit_log", "table_name = 'models' and action = 'INSERT' and new_data ->> 'Source' = 'CARGA_MASIVA'"));

        // Fabricante nuevo con un modelo que ya existe en otro fabricante: crea ambos, ligados entre sí.
        var brand = Csv(header + $"ZZ-M-5,{typeCode},ZZ-NUEVO,ZZ Libre 7010\nZZ-M-6,{typeCode},zz-nuevo,zz libre 7010\n");
        var brandPreview = await service.PreviewImportAsync(new PreviewImportQuery(brand), default);
        Assert.Equal(("ZZ-NUEVO", "ZZ Libre 7010"), (brandPreview.Rows[0].NewManufacturer, brandPreview.Rows[0].NewModel));
        await service.CommitImportAsync(new CommitImportCommand(brand), default);
        Assert.Equal(1, await db.CountAsync("manufacturers", "name ilike 'ZZ-NUEVO'"));
        Assert.Equal(2, await db.CountAsync("assets", "model_id = (select m.model_id from inventario.models m join inventario.manufacturers f using (manufacturer_id) where f.name = 'ZZ-NUEVO')"));
        Assert.Equal(1, await db.CountAsync("audit_log", "table_name = 'manufacturers' and action = 'INSERT' and new_data ->> 'Source' = 'CARGA_MASIVA'"));

        // Segunda carga: ya existe, no se vuelve a crear.
        var again = Csv(header + $"ZZ-M-4,{typeCode},ZZ-FAB,ZZ LIBRE 7010\n");
        Assert.Null((await service.PreviewImportAsync(new PreviewImportQuery(again), default)).Rows[0].NewModel);
        await service.CommitImportAsync(new CommitImportCommand(again), default);
        Assert.Equal(4, await db.CountAsync("models", "model_name ilike 'ZZ %'"));
    }

    private static ImportFile Xlsx(params string[][] rows)
    {
        using var book = new XLWorkbook();
        var sheet = book.Worksheets.Add("Activos");
        sheet.Cell(1, 1).Value = "codigo_inventario";
        sheet.Cell(1, 2).Value = "tipo";
        sheet.Cell(1, 3).Value = "ubicacion";
        for (var r = 0; r < rows.Length; r++)
            for (var c = 0; c < rows[r].Length; c++)
                sheet.Cell(r + 2, c + 1).Value = rows[r][c];
        using var stream = new MemoryStream();
        book.SaveAs(stream);
        return new ImportFile("activos.xlsx", stream.ToArray());
    }
}
