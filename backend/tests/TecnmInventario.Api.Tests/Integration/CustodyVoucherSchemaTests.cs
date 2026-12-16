using Npgsql;

namespace TecnmInventario.Api.Tests.Integration;

// Esquema de custody_vouchers (scripts/add-custody-vouchers.sql) contra PostgreSQL efímero; datos ficticios.
[Trait("Category", "Integration")]
public sealed class CustodyVoucherSchemaTests : PostgresTestBase
{
    public CustodyVoucherSchemaTests(PostgresContainerFixture fixture)
        : base(fixture) { }

    private static async Task<long> InsertAssignmentAsync(PostgresDatabase db, string code)
    {
        var assetId = await MaintenanceSql.InsertAssetAsync(db, code);
        return await db.ScalarAsync<long>($"""
            INSERT INTO inventario.asset_assignments (asset_id, assigned_to, assignment_type_id)
            SELECT {assetId}, (SELECT min(user_id) FROM inventario.app_users),
                   (SELECT min(assignment_type_id) FROM inventario.assignment_types)
            RETURNING asset_assignment_id
            """);
    }

    private static Task InsertPendingAsync(PostgresDatabase db, long assignmentId)
        => db.ExecuteAsync($"""
            INSERT INTO inventario.custody_vouchers (asset_assignment_id, reason, status, content_snapshot)
            VALUES ({assignmentId}, 'ASIGNACION', 'PENDIENTE', '{"{}"}')
            """);

    [DockerFact]
    public async Task Script_es_idempotente_y_documents_acepta_el_vale()
    {
        await using var db = await CreateDatabaseAsync();
        var sql = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Sql", "add-custody-vouchers.sql"));
        await db.ExecuteAsync(sql);

        var assignmentId = await InsertAssignmentAsync(db, "CV-IDEM");
        await InsertPendingAsync(db, assignmentId);
        var voucherId = await db.ScalarAsync<long>("SELECT max(custody_voucher_id) FROM inventario.custody_vouchers");
        await db.ExecuteAsync($"""
            INSERT INTO inventario.documents (owner_type, owner_id, file_name, storage_key, mime_type, size_bytes)
            VALUES ('CUSTODY_VOUCHER', {voucherId}, 'vale.pdf', 'k.pdf', 'application/pdf', 10)
            """);

        // Re-ejecutar add-tickets.sql y este script con un documento CUSTODY_VOUCHER ya guardado no falla.
        await db.ExecuteAsync(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Sql", "add-tickets.sql")));
        await db.ExecuteAsync(sql);
    }

    [DockerFact]
    public async Task Un_solo_vale_vigente_por_asignacion()
    {
        await using var db = await CreateDatabaseAsync();
        var assignmentId = await InsertAssignmentAsync(db, "CV-UNICO");
        await InsertPendingAsync(db, assignmentId);

        var ex = await Assert.ThrowsAsync<PostgresException>(() => InsertPendingAsync(db, assignmentId));

        Assert.Equal("23505", ex.SqlState);
        Assert.Equal("ux_custody_vouchers_current", ex.ConstraintName);
    }

    [DockerFact]
    public async Task Firmado_sin_hash_ni_documento_se_rechaza()
    {
        await using var db = await CreateDatabaseAsync();
        var assignmentId = await InsertAssignmentAsync(db, "CV-FIRMA");

        var ex = await Assert.ThrowsAsync<PostgresException>(() => db.ExecuteAsync($"""
            INSERT INTO inventario.custody_vouchers (asset_assignment_id, reason, status, content_snapshot, signed_at, sign_method, sign_channel)
            VALUES ({assignmentId}, 'ASIGNACION', 'FIRMADO', '{"{}"}', now(), 'DIGITAL', 'PRESENCIAL')
            """));

        Assert.Equal("23514", ex.SqlState);
        Assert.Equal("ck_custody_vouchers_signed", ex.ConstraintName);
    }
}
