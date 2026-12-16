namespace TecnmInventario.Api.Tests.Integration;

/// <summary>
/// scripts/normalize-3nf.sql sobre una BD con la forma vieja (columnas re-agregadas) y datos incoherentes:
/// cada equipo conserva el tipo y la marca que mostraba, el "Genérico" no se repite y el script es idempotente.
/// </summary>
[Trait("Category", "Integration")]
public sealed class Normalize3nfMigrationTests : PostgresTestBase
{
    public Normalize3nfMigrationTests(PostgresContainerFixture fixture)
        : base(fixture) { }

    private static string Sql(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Sql", name));

    private const string OldShape = """
        SET search_path TO inventario, public;
        ALTER TABLE assets ADD COLUMN asset_type_id bigint REFERENCES asset_types(asset_type_id),
                           ADD COLUMN manufacturer_id bigint REFERENCES manufacturers(manufacturer_id),
                           ALTER COLUMN model_id DROP NOT NULL;
        ALTER TABLE models ALTER COLUMN asset_type_id DROP NOT NULL, DROP CONSTRAINT uq_models_identity,
                           ADD CONSTRAINT models_manufacturer_id_model_name_key UNIQUE (manufacturer_id, model_name);
        ALTER TABLE acquisitions ADD COLUMN total_amount numeric(14,2), ADD COLUMN warranty_start date, ADD COLUMN warranty_end date;
        ALTER TABLE asset_disposals ADD COLUMN act_document_path text;
        ALTER TABLE refresh_tokens ADD COLUMN central_user_id uuid;
        """;

    private static async Task SeedAsync(PostgresDatabase db)
    {
        await db.ExecuteAsync("""
            SET search_path TO inventario, public;
            INSERT INTO manufacturers (name) VALUES ('MIG-M1'), ('MIG-M2');
            INSERT INTO models (manufacturer_id, asset_type_id, model_name) VALUES
              ((SELECT manufacturer_id FROM manufacturers WHERE name = 'MIG-M1'),
               (SELECT asset_type_id FROM asset_types WHERE code = 'LAPTOP'), 'MIG-X1'),
              ((SELECT manufacturer_id FROM manufacturers WHERE name = 'MIG-M1'), NULL, 'MIG-U1');
            INSERT INTO assets (inventory_code, asset_type_id, asset_status_id, manufacturer_id, model_id)
            SELECT v.code, t.asset_type_id, (SELECT min(asset_status_id) FROM asset_statuses),
                   f.manufacturer_id, m.model_id
            FROM (VALUES
              ('MIG-A1', 'PC',     'MIG-M2', 'MIG-X1'),  -- modelo de otro tipo y otra marca
              ('MIG-A2', 'LAPTOP', NULL,     'MIG-X1'),  -- sin marca: se queda la del modelo
              ('MIG-A3', 'PC',     'MIG-M1', NULL),      -- sin modelo
              ('MIG-A4', 'PC',     'MIG-M1', NULL),      -- sin modelo, misma marca y tipo: mismo Genérico
              ('MIG-A5', 'LAPTOP', NULL,     'MIG-U1')   -- modelo sin tipo: toma el del equipo
            ) AS v(code, type_code, maker, model)
            JOIN asset_types t ON t.code = v.type_code
            LEFT JOIN manufacturers f ON f.name = v.maker
            LEFT JOIN models m ON m.model_name = v.model;
            INSERT INTO acquisitions (warranty_start, warranty_end, subtotal, tax_amount, total_amount)
            VALUES ('2026-01-01', '2027-01-01', 100, 16, 116);
            INSERT INTO acquisition_assets (acquisition_id, asset_id)
            SELECT max(acquisition_id), (SELECT asset_id FROM assets WHERE inventory_code = 'MIG-A2') FROM acquisitions;
            """);
    }

    private static Task<string> ShownAsync(PostgresDatabase db, string code)
        => db.ScalarAsync<string>($"""
            SELECT asset_type || '|' || coalesce(manufacturer, '-') || '|' || coalesce(model_name, '-')
            FROM inventario.v_asset_summary WHERE inventory_code = '{code}'
            """);

    [DockerFact]
    public async Task Migra_la_forma_vieja_conservando_lo_que_muestra_cada_equipo()
    {
        await using var db = await CreateDatabaseAsync();
        await db.ExecuteAsync(OldShape);
        await SeedAsync(db);

        await db.ExecuteAsync(Sql("normalize-3nf.sql"));

        Assert.Equal("PC|MIG-M2|MIG-X1", await ShownAsync(db, "MIG-A1"));
        Assert.Equal("LAPTOP|MIG-M1|MIG-X1", await ShownAsync(db, "MIG-A2"));
        Assert.Equal("PC|MIG-M1|Genérico", await ShownAsync(db, "MIG-A3"));
        Assert.Equal("LAPTOP|MIG-M1|MIG-U1", await ShownAsync(db, "MIG-A5"));
        Assert.Equal(1, await db.ScalarAsync<long>("""
            SELECT count(DISTINCT model_id) FROM inventario.assets WHERE inventory_code IN ('MIG-A3', 'MIG-A4')
            """));
        Assert.Equal(1, await db.CountAsync("asset_warranties",
            "starts_on = '2026-01-01' AND ends_on = '2027-01-01' AND asset_id = (SELECT asset_id FROM inventario.assets WHERE inventory_code = 'MIG-A2')"));
        Assert.Equal(0, await db.ScalarAsync<long>("""
            SELECT count(*) FROM information_schema.columns WHERE table_schema = 'inventario'
              AND (table_name, column_name) IN (('assets','asset_type_id'), ('assets','manufacturer_id'),
                   ('acquisitions','total_amount'), ('acquisitions','warranty_start'), ('acquisitions','warranty_end'),
                   ('asset_disposals','act_document_path'), ('refresh_tokens','central_user_id'))
            """));

        // Re-ejecutar el esquema y la migración (cada actualización lo hace) no falla ni crea modelos.
        var models = await db.CountAsync("models");
        await db.ExecuteAsync(Sql("database.sql"));
        await db.ExecuteAsync(Sql("add-central-session.sql"));
        await db.ExecuteAsync(Sql("normalize-3nf.sql"));
        Assert.Equal(models, await db.CountAsync("models"));
        Assert.Equal(1, await db.CountAsync("asset_warranties", "coverage LIKE 'Garantía de la compra%'"));
    }

    [DockerFact]
    public async Task Generico_se_crea_una_vez_por_marca_y_tipo()
    {
        await using var db = await CreateDatabaseAsync();
        var first = await db.ScalarAsync<long>(
            "SELECT inventario.generic_model_id((SELECT asset_type_id FROM inventario.asset_types WHERE code = 'PC'), NULL)");
        var again = await db.ScalarAsync<long>(
            "SELECT inventario.generic_model_id((SELECT asset_type_id FROM inventario.asset_types WHERE code = 'PC'), NULL)");

        Assert.Equal(first, again);
        Assert.Equal("Genérico", await db.ScalarAsync<string>($"SELECT model_name FROM inventario.models WHERE model_id = {first}"));
    }
}
