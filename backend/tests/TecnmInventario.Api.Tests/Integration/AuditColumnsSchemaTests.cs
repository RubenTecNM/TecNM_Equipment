namespace TecnmInventario.Api.Tests.Integration;

/// <summary>Toda base nueva nace con la auditoría completa en cada tabla (salvo audit_log) y sin las columnas que quitó la 3FN.</summary>
[Trait("Category", "Integration")]
public sealed class AuditColumnsSchemaTests : PostgresTestBase
{
    public AuditColumnsSchemaTests(PostgresContainerFixture fixture)
        : base(fixture) { }

    private const string Missing = """
        SELECT coalesce(string_agg(t.table_name || '.' || c.name, ', ' ORDER BY t.table_name, c.name), '')
        FROM information_schema.tables t
        CROSS JOIN unnest(ARRAY['created_at','created_by','updated_at','updated_by',
                                'is_active','is_deleted','deleted_at','deleted_by','version']) AS c(name)
        WHERE t.table_schema = 'inventario' AND t.table_type = 'BASE TABLE' AND t.table_name <> 'audit_log'
          AND NOT EXISTS (SELECT 1 FROM information_schema.columns i
                          WHERE i.table_schema = 'inventario' AND i.table_name = t.table_name AND i.column_name = c.name)
        """;

    private const string MissingTriggers = """
        SELECT coalesce(string_agg(t.table_name || '.' || f.name, ', ' ORDER BY t.table_name, f.name), '')
        FROM information_schema.tables t
        CROSS JOIN unnest(ARRAY['touch_version','prevent_invalid_soft_delete']) AS f(name)
        WHERE t.table_schema = 'inventario' AND t.table_type = 'BASE TABLE' AND t.table_name <> 'audit_log'
          AND NOT EXISTS (SELECT 1 FROM pg_trigger g JOIN pg_proc p ON p.oid = g.tgfoid
                          WHERE g.tgrelid = format('inventario.%I', t.table_name)::regclass AND p.proname = f.name)
        """;

    private const string OldColumns = """
        SELECT coalesce(string_agg(table_name || '.' || column_name, ', '), '') FROM information_schema.columns
        WHERE table_schema = 'inventario' AND (table_name, column_name) IN (
          ('assets','asset_type_id'), ('assets','manufacturer_id'), ('acquisitions','total_amount'),
          ('asset_disposals','act_document_path'), ('refresh_tokens','central_user_id'))
        """;

    [DockerFact]
    public async Task Todas_las_tablas_nacen_con_auditoria_y_normalizadas()
    {
        await using var db = await CreateDatabaseAsync();
        Assert.Equal("", await db.ScalarAsync<string>(Missing));
        Assert.Equal("", await db.ScalarAsync<string>(MissingTriggers));
        Assert.Equal("", await db.ScalarAsync<string>(OldColumns));

        // La prueba detecta de verdad una tabla sin auditoría, y la función de la base la repara.
        await db.ExecuteAsync("CREATE TABLE inventario.zz_sin_auditoria (id bigint PRIMARY KEY)");
        Assert.Contains("zz_sin_auditoria.created_by", await db.ScalarAsync<string>(Missing));
        await db.ExecuteAsync("SET search_path TO inventario, public; SELECT ensure_audit_columns()");
        Assert.Equal("", await db.ScalarAsync<string>(Missing));
        Assert.Equal("", await db.ScalarAsync<string>(MissingTriggers));
    }
}
