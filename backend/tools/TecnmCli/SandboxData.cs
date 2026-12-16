using System.Globalization;
using System.Text;

namespace TecnmCli;

/// <summary>
/// Datos de prueba del sandbox generados dentro de Postgres (generate_series, sin librerías) en la BD de DESARROLLO
/// (contenedor tecnm_inventario_db, nunca producción). Activos SBX-###### y, por cada uno, un registro marcado con SBX
/// en tickets, incidentes, mantenimientos, etc. El borrado solo toca lo marcado. Usuarios y ubicaciones no se generan:
/// sus listas no están paginadas.
/// </summary>
internal static class SandboxData
{
    public const string Container = "tecnm_inventario_db";
    public const string Prefix = "SBX-";
    public const int DefaultCount = 100_000;
    public const int MaxCount = 1_000_000;

    // Estados, modelos (con su tipo y fabricante) y ubicaciones se toman al azar de los que ya existen: sin inventar catálogos.
    // ON CONFLICT: repetir con un número mayor solo agrega los que faltan.
    internal const string SeedSql = """
        SET search_path TO inventario, public;
        BEGIN;
        \warn @paso 1 11 Activos
        WITH c AS (
          SELECT (SELECT array_agg(asset_type_id) FROM asset_types WHERE NOT is_deleted) AS t,
                 (SELECT array_agg(asset_status_id) FROM asset_statuses) AS s,
                 (SELECT array_agg(model_id) FROM models WHERE NOT is_deleted) AS d,
                 (SELECT array_agg(location_id) FROM locations WHERE NOT is_deleted) AS l
        )
        INSERT INTO assets (inventory_code, asset_status_id, model_id,
                            current_location_id, serial_number, hostname, notes, created_at)
        SELECT 'SBX-' || lpad(g::text, 6, '0'),
               c.s[1 + floor(random() * cardinality(c.s))::int],
               -- 3FN: el modelo trae tipo y fabricante coherentes; sin modelos, el "Genérico" de un tipo.
               CASE WHEN cardinality(c.d) > 0 THEN c.d[1 + floor(random() * cardinality(c.d))::int]
                    ELSE generic_model_id(c.t[1 + floor(random() * cardinality(c.t))::int]) END,
               c.l[1 + floor(random() * cardinality(c.l))::int],
               upper(substr(md5(g::text || 'sbx'), 1, 12)),
               'sbx-eq-' || lpad(g::text, 6, '0'),
               'sandbox',
               now() - (random() * interval '900 days')
        FROM c, generate_series(1, :n) AS g
        WHERE cardinality(c.t) > 0 AND cardinality(c.s) > 0
        ON CONFLICT (inventory_code) DO NOTHING;
        \warn @listo :ROW_COUNT

        CREATE TEMP TABLE a ON COMMIT DROP AS
        SELECT substr(inventory_code, 5)::int AS g, lpad(substr(inventory_code, 5), 6, '0') AS code, asset_id, current_location_id
        FROM assets WHERE inventory_code ~ '^SBX-[0-9]+$' AND notes = 'sandbox' AND substr(inventory_code, 5)::int <= :n;
        ANALYZE a;
        CREATE TEMP TABLE u ON COMMIT DROP AS
        SELECT coalesce((SELECT user_id FROM app_users WHERE username = 'sbx_usuario'), min(user_id)) AS requester,
               coalesce((SELECT user_id FROM app_users WHERE username = 'sbx_tecnico'), min(user_id)) AS tech
        FROM app_users;

        \warn @paso 2 11 Proveedores
        INSERT INTO suppliers (name, contact_name, email)
        SELECT 'SBX Proveedor ' || code, 'Contacto de prueba', 'proveedor' || code || '@test.local' FROM a
        ON CONFLICT (name) DO NOTHING;
        \warn @listo :ROW_COUNT

        \warn @paso 3 11 Programas
        INSERT INTO software (software_type_id, name, vendor)
        SELECT (SELECT min(software_type_id) FROM software_types), 'SBX Programa ' || code, 'sandbox' FROM a
        ON CONFLICT (name, vendor) DO NOTHING;
        \warn @listo :ROW_COUNT

        \warn @paso 4 11 Licencias
        INSERT INTO software_licenses (software_id, license_type_id, quantity_purchased, valid_from, valid_until, supplier_id, notes)
        SELECT s.software_id, (SELECT min(license_type_id) FROM license_types), 1 + a.g % 50,
               current_date - a.g % 700, current_date - a.g % 700 + 730, p.supplier_id, 'sandbox'
        FROM a JOIN software s ON s.name = 'SBX Programa ' || a.code AND s.vendor = 'sandbox'
               JOIN suppliers p ON p.name = 'SBX Proveedor ' || a.code
        WHERE NOT EXISTS (SELECT 1 FROM software_licenses l WHERE l.software_id = s.software_id AND l.notes = 'sandbox');
        \warn @listo :ROW_COUNT

        \warn @paso 5 11 Compras
        INSERT INTO acquisitions (supplier_id, purchase_order, invoice_number, acquired_at, subtotal, tax_amount, notes)
        SELECT p.supplier_id, 'SBX-OC-' || a.code, 'SBX-F-' || a.code, current_date - a.g % 900, 1000, 160, 'sandbox'
        FROM a JOIN suppliers p ON p.name = 'SBX Proveedor ' || a.code
        WHERE NOT EXISTS (SELECT 1 FROM acquisitions q WHERE q.invoice_number = 'SBX-F-' || a.code AND q.notes = 'sandbox');
        \warn @listo :ROW_COUNT

        \warn @paso 6 11 Equipos por compra
        INSERT INTO acquisition_assets (acquisition_id, asset_id, unit_cost)
        SELECT q.acquisition_id, a.asset_id, 1000
        FROM a JOIN acquisitions q ON q.invoice_number = 'SBX-F-' || a.code AND q.notes = 'sandbox'
        ON CONFLICT DO NOTHING;
        \warn @listo :ROW_COUNT

        \warn @paso 7 11 Componentes
        INSERT INTO asset_components (asset_id, component_type_id, description, serial_number)
        SELECT a.asset_id, (SELECT min(component_type_id) FROM component_types), '[SBX] Componente', 'SBX-C-' || a.code FROM a
        WHERE NOT EXISTS (SELECT 1 FROM asset_components x WHERE x.asset_id = a.asset_id AND x.description = '[SBX] Componente');
        \warn @listo :ROW_COUNT

        \warn @paso 8 11 Incidentes
        WITH c AS (
          SELECT (SELECT array_agg(incident_type_id) FROM incident_types WHERE NOT is_deleted) AS t,
                 (SELECT array_agg(incident_priority_id) FROM incident_priorities WHERE NOT is_deleted) AS p,
                 (SELECT array_agg(incident_status_id ORDER BY incident_status_id) FROM incident_statuses) AS s,
                 (SELECT array_agg(code ORDER BY incident_status_id) FROM incident_statuses) AS sc
        ), r AS (
          SELECT a.*, 1 + a.g % cardinality(c.s) AS i, now() - (a.g % 600) * interval '1 day' - interval '2 days' AS at FROM a, c
        )
        INSERT INTO incidents (asset_id, incident_type_id, incident_priority_id, incident_status_id, reported_by, assigned_to,
                               title, description, reported_at, resolved_at, created_at)
        SELECT r.asset_id, c.t[1 + r.g % cardinality(c.t)], c.p[1 + r.g % cardinality(c.p)], c.s[r.i], u.requester, u.tech,
               '[SBX] Incidente ' || r.code, 'Incidente de prueba', r.at,
               CASE WHEN c.sc[r.i] IN ('RESUELTO', 'CERRADO') THEN r.at + interval '1 day' END, r.at
        FROM r, c, u
        WHERE NOT EXISTS (SELECT 1 FROM incidents x WHERE x.asset_id = r.asset_id AND x.title = '[SBX] Incidente ' || r.code);
        \warn @listo :ROW_COUNT

        \warn @paso 9 11 Tickets
        WITH c AS (
          SELECT (SELECT array_agg(ticket_category_id) FROM ticket_categories) AS k,
                 (SELECT array_agg(incident_priority_id) FROM incident_priorities WHERE NOT is_deleted) AS p,
                 ARRAY['ABIERTO', 'EN_ATENCION', 'ESPERANDO_USUARIO', 'RESUELTO', 'CERRADO', 'CANCELADO'] AS s
        ), r AS (
          SELECT a.*, c.s[1 + a.g % 6] AS st, now() - (a.g % 600) * interval '1 day' - interval '2 days' AS at FROM a, c
        )
        INSERT INTO tickets (requester_id, assigned_to, ticket_category_id, incident_priority_id, status, asset_id, location_id,
                             title, description, resolution, resolved_at, closed_at, created_at, updated_at)
        SELECT u.requester, CASE WHEN r.st <> 'ABIERTO' THEN u.tech END, c.k[1 + r.g % cardinality(c.k)],
               c.p[1 + r.g % cardinality(c.p)], r.st, r.asset_id, r.current_location_id,
               '[SBX] Ticket ' || r.code, 'Ticket de prueba',
               CASE WHEN r.st IN ('RESUELTO', 'CERRADO') THEN 'Resuelto en prueba' END,
               CASE WHEN r.st IN ('RESUELTO', 'CERRADO') THEN r.at + interval '1 day' END,
               CASE WHEN r.st = 'CERRADO' THEN r.at + interval '2 days' END, r.at, r.at
        FROM r, c, u
        WHERE NOT EXISTS (SELECT 1 FROM tickets x WHERE x.asset_id = r.asset_id AND x.title = '[SBX] Ticket ' || r.code);
        \warn @listo :ROW_COUNT

        \warn @paso 10 11 Comentarios de tickets
        INSERT INTO ticket_comments (ticket_id, author_id, body)
        SELECT t.ticket_id, u.tech, '[SBX] Seguimiento de prueba'
        FROM a JOIN tickets t ON t.asset_id = a.asset_id AND t.title = '[SBX] Ticket ' || a.code, u
        WHERE NOT EXISTS (SELECT 1 FROM ticket_comments x WHERE x.ticket_id = t.ticket_id AND x.body = '[SBX] Seguimiento de prueba');
        \warn @listo :ROW_COUNT

        \warn @paso 11 11 Mantenimientos
        -- Casi todo completado: el calendario (programados y en curso) no está paginado.
        WITH r AS (
          SELECT a.*, CASE a.g % 100 WHEN 0 THEN 'PROGRAMADO' WHEN 1 THEN 'EN_CURSO' WHEN 2 THEN 'CANCELADO' ELSE 'COMPLETADO' END AS st,
                 now() - (a.g % 600) * interval '1 day' - interval '2 days' AS at
          FROM a
        )
        INSERT INTO maintenance_records (asset_id, maintenance_type_id, performed_by, status, scheduled_at, started_at, performed_at,
                                         cancelled_at, cancellation_reason, description, cost, created_at)
        SELECT r.asset_id, (SELECT min(maintenance_type_id) FROM maintenance_types), u.tech, r.st,
               CASE WHEN r.st = 'PROGRAMADO' THEN now() + (r.g / 100 % 60) * interval '1 day' ELSE r.at END,
               CASE WHEN r.st IN ('EN_CURSO', 'COMPLETADO') THEN r.at END,
               CASE WHEN r.st = 'COMPLETADO' THEN r.at + interval '3 hours' END,
               CASE WHEN r.st = 'CANCELADO' THEN r.at END,
               CASE WHEN r.st = 'CANCELADO' THEN 'Cancelado en prueba' END,
               '[SBX] Mantenimiento ' || r.code, r.g % 900, r.at
        FROM r, u
        WHERE NOT EXISTS (SELECT 1 FROM maintenance_records x WHERE x.asset_id = r.asset_id AND x.description = '[SBX] Mantenimiento ' || r.code);
        \warn @listo :ROW_COUNT

        SELECT count(*) FROM assets WHERE inventory_code LIKE 'SBX-%';
        COMMIT;
        """;

    // Índices temporales: sin ellos, borrar 100,000 filas revisa cada llave foránea recorriendo la tabla completa.
    internal const string ClearSql = """
        SET search_path TO inventario, public;
        BEGIN;
        CREATE INDEX sbx_i1 ON incidents (asset_id);
        CREATE INDEX sbx_i2 ON tickets (asset_id);
        CREATE INDEX sbx_i3 ON tickets (incident_id);
        CREATE INDEX sbx_i4 ON maintenance_records (incident_id);
        CREATE INDEX sbx_i5 ON inventory_records (incident_id);
        CREATE INDEX sbx_i6 ON inventory_records (asset_id);
        CREATE INDEX sbx_i7 ON acquisition_assets (asset_id);
        CREATE INDEX sbx_i8 ON asset_os_history (asset_id);
        CREATE INDEX sbx_i9 ON asset_software (asset_id);
        CREATE INDEX sbx_i10 ON asset_warranties (asset_id);
        CREATE INDEX sbx_i11 ON software_license_assignments (asset_id);
        CREATE INDEX sbx_i12 ON software_license_assignments (license_id);
        CREATE INDEX sbx_i13 ON asset_relations (primary_asset_id);
        CREATE INDEX sbx_i14 ON asset_relations (related_asset_id);
        CREATE INDEX sbx_i15 ON software_licenses (supplier_id);
        CREATE INDEX sbx_i16 ON acquisitions (supplier_id);
        CREATE INDEX sbx_i17 ON asset_warranties (supplier_id);
        CREATE INDEX sbx_i18 ON software_licenses (software_id);
        DELETE FROM ticket_comments WHERE ticket_id IN (SELECT ticket_id FROM tickets WHERE title LIKE '[SBX]%');
        DELETE FROM tickets WHERE title LIKE '[SBX]%';
        DELETE FROM maintenance_records WHERE description LIKE '[SBX]%';
        DELETE FROM incidents WHERE title LIKE '[SBX]%';
        DELETE FROM asset_components WHERE description = '[SBX] Componente';
        DELETE FROM acquisition_assets WHERE acquisition_id IN (SELECT acquisition_id FROM acquisitions WHERE notes = 'sandbox');
        DELETE FROM acquisitions WHERE notes = 'sandbox' AND invoice_number LIKE 'SBX-F-%';
        DELETE FROM software_licenses WHERE notes = 'sandbox';
        DELETE FROM software WHERE name LIKE 'SBX Programa %' AND vendor = 'sandbox';
        DELETE FROM suppliers WHERE name LIKE 'SBX Proveedor %';
        DELETE FROM assets WHERE inventory_code LIKE 'SBX-%' AND notes = 'sandbox';
        DROP INDEX sbx_i1, sbx_i2, sbx_i3, sbx_i4, sbx_i5, sbx_i6, sbx_i7, sbx_i8, sbx_i9, sbx_i10, sbx_i11, sbx_i12,
                   sbx_i13, sbx_i14, sbx_i15, sbx_i16, sbx_i17, sbx_i18;
        COMMIT;
        SELECT count(*) FROM assets WHERE inventory_code LIKE 'SBX-%';
        """;

    private const string CountSql = "SET search_path TO inventario, public; SELECT count(*) FROM assets WHERE inventory_code LIKE 'SBX-%';";

    public static bool Seed(int count)
    {
        Ui.Title("Sandbox: cargar datos de prueba");
        if (count is < 1 or > MaxCount) throw CliException.Usage($"--count: de 1 a {MaxCount}.");
        if (!Ready()) return false;
        var before = Count();
        var errors = new StringBuilder();
        var (code, output) = Run(SeedSql, count, line => { if (StepText(line) is { } text) Ui.Progress(text); else errors.AppendLine(line); });
        if (code != 0) { Ui.Progress("\n"); Ui.Error($"No se guardó nada (se revirtió completo). {errors.ToString().Trim()}"); return false; }
        var after = LastNumber(output);
        Ui.Ok($"{after - before} activos de prueba nuevos ({after} en total, códigos {Prefix}000001 en adelante).");
        if (after == 0) Ui.Warn("No se agregó nada: la BD no tiene tipos y estados de activo (corre los seeds).");
        Summary();
        return true;
    }

    /// <summary>Avance que escribe SeedSql con \warn: "@paso i n nombre" al empezar una tabla y "@listo filas" al terminarla. null = otra cosa (un error).</summary>
    internal static string? StepText(string line) => line.Split(' ', 4) switch
    {
        ["@paso", var i, var total, var name] => $"  [{i,2}/{total}] {name,-24}",
        ["@listo", var rows] when long.TryParse(rows, out var n) => $"+{n.ToString("N0", CultureInfo.InvariantCulture)}\n",
        _ => null,
    };

    private const string SummarySql = """
        SET search_path TO inventario, public;
        SELECT name || '|' || total || '|' || sbx FROM (
          SELECT 1 AS o, 'Activos' AS name, count(*) AS total, count(*) FILTER (WHERE inventory_code LIKE 'SBX-%') AS sbx FROM assets
          UNION ALL SELECT 2, 'Tickets', count(*), count(*) FILTER (WHERE title LIKE '[SBX]%') FROM tickets
          UNION ALL SELECT 3, 'Incidentes', count(*), count(*) FILTER (WHERE title LIKE '[SBX]%') FROM incidents
          UNION ALL SELECT 4, 'Mantenimientos', count(*), count(*) FILTER (WHERE description LIKE '[SBX]%') FROM maintenance_records
          UNION ALL SELECT 5, 'Componentes', count(*), count(*) FILTER (WHERE description = '[SBX] Componente') FROM asset_components
          UNION ALL SELECT 6, 'Programas', count(*), count(*) FILTER (WHERE vendor = 'sandbox') FROM software
          UNION ALL SELECT 7, 'Licencias', count(*), count(*) FILTER (WHERE notes = 'sandbox') FROM software_licenses
          UNION ALL SELECT 8, 'Compras', count(*), count(*) FILTER (WHERE notes = 'sandbox') FROM acquisitions
          UNION ALL SELECT 9, 'Proveedores', count(*), count(*) FILTER (WHERE name LIKE 'SBX %') FROM suppliers
        ) t ORDER BY o;
        """;

    public sealed record TableCount(string Table, long Total, long Test);

    /// <summary>Cuántas filas hay por tabla en la BD de desarrollo y cuántas son de prueba. null si no se pudo consultar.</summary>
    public static IReadOnlyList<TableCount>? Summary()
    {
        Ui.Title("Datos en la BD de desarrollo");
        if (!Ready()) return null;
        var (code, output) = Run(SummarySql, 0);
        if (code != 0) { Ui.Error(output.Trim()); return null; }
        var rows = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim().Split('|')).Where(p => p.Length == 3)
            .Select(p => new TableCount(p[0], long.Parse(p[1], CultureInfo.InvariantCulture), long.Parse(p[2], CultureInfo.InvariantCulture))).ToList();
        Ui.Info($"  {"Tabla",-16}{"Total",12}{"De prueba",12}");
        foreach (var r in rows)
            Ui.Info(string.Create(CultureInfo.InvariantCulture, $"  {r.Table,-16}{r.Total,12:N0}{r.Test,12:N0}"));
        return rows;
    }

    public static bool Clear()
    {
        Ui.Title("Sandbox: borrar datos de prueba");
        if (!Ready()) return false;
        var before = Count();
        var (code, output) = Run(ClearSql, 0);
        if (code != 0)
        {
            Ui.Error("No se pudieron borrar: algún dato de prueba ya tiene historial propio (movimientos, tickets creados a mano…).");
            Ui.Info(output.Trim());
            return false;
        }
        Ui.Ok($"{before - LastNumber(output)} activos de prueba borrados. Los activos reales de desarrollo no se tocaron.");
        return true;
    }

    public static int Count() => Run(CountSql, 0) is { Code: 0 } r ? LastNumber(r.Output) : 0;

    private static bool Ready()
    {
        if (Shell.Capture("docker", ["inspect", "-f", "{{.State.Running}}", Container]).Output.Trim() == "true") return true;
        Ui.Error($"La BD de desarrollo ({Container}) no está corriendo: enciéndela con tecnm sandbox.");
        return false;
    }

    private static (int Code, string Output) Run(string sql, int n, Action<string>? onErrorLine = null)
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(sql));
        string[] args = ["exec", "-i", Container, "sh", "-c", $"psql -t -A -q -v ON_ERROR_STOP=1 -v n={n} -U \"$POSTGRES_USER\" -d \"$POSTGRES_DB\""];
        return onErrorLine is null ? Shell.Capture("docker", args, input) : Shell.CaptureLive("docker", args, input, onErrorLine);
    }

    private static int LastNumber(string output) =>
        int.TryParse(output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).LastOrDefault(), out var n) ? n : 0;
}
