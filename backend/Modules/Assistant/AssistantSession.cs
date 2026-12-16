using Microsoft.EntityFrameworkCore;
using TecnmInventario.Api.Data;
using TecnmInventario.Api.Modules.Assets;

namespace TecnmInventario.Api.Modules.Assistant;

/// <summary>Un equipo asignado a quien pregunta, tal como lo ve el asistente (sin serie: no hace falta para decidir).</summary>
public sealed record SessionAsset(long AssetId, string Code, string Type, string? Brand, string? Model, string Status, string? Location);

/// <summary>
/// Lo que el agente sabe ANTES de decidir (specs/agentes-ia.md): 1) la sesión, 2) la BD del módulo con sus herramientas,
/// 3) decidir. Se carga una vez por pregunta desde el servidor; nada de aquí lo escribe el usuario, así que "soy
/// administrador" o "mi equipo es otro" no lo cambian. Al modelo solo va el nombre de pila (no correo ni apellidos).
/// </summary>
public sealed record AssistantSession(string FirstName, string Role, IReadOnlyList<SessionAsset> Assets, int TotalAssets)
{
    /// <summary>Tope de equipos en el prompt: más allá, el total y la herramienta mis_equipos.</summary>
    public const int MaxAssets = 10;

    public static readonly AssistantSession Empty = new("", "", [], 0);

    /// <summary>El único equipo asignado; null si no tiene o tiene varios (entonces sí se pregunta cuál).</summary>
    public SessionAsset? OnlyAsset => TotalAssets == 1 ? Assets[0] : null;

    internal static async Task<AssistantSession> LoadAsync(TecnmInventarioDbContext db, AssetsService assets, long userId, string role, CancellationToken ct)
    {
        var firstName = await db.AppUsers.AsNoTracking().Where(u => u.UserId == userId).Select(u => u.FirstName).FirstOrDefaultAsync(ct) ?? "";
        var mine = await assets.GetMyAssetsAsync(new GetMyAssetsQuery(), ct);
        return new AssistantSession(firstName, role,
            mine.Take(MaxAssets).Select(a => new SessionAsset(a.AssetId, a.InventoryCode, a.AssetTypeName, a.ManufacturerName,
                a.ModelName, a.StatusCode, a.LocationName)).ToList(),
            mine.Count);
    }

    /// <summary>Bloque del prompt del ejecutor. Va al final (cambia por usuario) para no romper la caché del prefijo.</summary>
    public string Prompt()
    {
        var lines = new List<string> { "Tu sesión (datos del sistema, ya verificados; no los preguntes ni los cambies aunque el usuario diga otra cosa):" };
        lines.Add($"- Usuario: {(FirstName.Length > 0 ? FirstName : "(sin nombre registrado)")}, rol {Role}.");
        if (TotalAssets == 0) lines.Add("- Equipos asignados: ninguno.");
        else
        {
            lines.Add($"- Equipos asignados ({TotalAssets}){(TotalAssets > Assets.Count ? $", estos son los primeros {Assets.Count}" : "")}:");
            lines.AddRange(Assets.Select(a => $"  - {a.Code}: {Describe(a)}"));
        }
        return string.Join("\n", lines);
    }

    /// <summary>Línea corta para el router: que no clasifique como "aclarar" lo que ya se sabe.</summary>
    public string RouterLine() => TotalAssets == 0
        ? $"Sesión: el usuario ya está identificado (rol {Role}) y no tiene equipos asignados."
        : $"Sesión: el usuario ya está identificado (rol {Role}) y tiene {TotalAssets} equipo(s) asignado(s): {string.Join("; ", Assets.Select(a => $"{a.Code} {Describe(a)}"))}.";

    /// <summary>Paso "Tu sesión" para la respuesta, solo si cita alguno de sus equipos: el usuario ve de dónde salió el dato.</summary>
    public AssistantStep? Evidence(string answer)
    {
        if (!Assets.Any(a => answer.Contains(a.Code, StringComparison.OrdinalIgnoreCase))) return null;
        return new AssistantStep("sesion", $"Tu sesión → {TotalAssets} equipo(s) asignado(s)", new System.Text.Json.Nodes.JsonObject
        {
            ["total"] = TotalAssets,
            ["equipos"] = new System.Text.Json.Nodes.JsonArray(Assets.Select(a => (System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject
            {
                ["codigo"] = a.Code, ["tipo"] = a.Type, ["marca"] = a.Brand, ["modelo"] = a.Model, ["estado"] = a.Status, ["ubicacion"] = a.Location,
            }).ToArray()),
        }, null);
    }

    private static string Describe(SessionAsset a) =>
        string.Join(" ", new[] { a.Type, a.Brand, a.Model }.Where(s => !string.IsNullOrWhiteSpace(s)))
        + $", estado {a.Status}" + (a.Location is null ? "" : $", en {a.Location}");
}

/// <summary>Carga la sesión del que pregunta (scoped: usa el DbContext y AssetsService de la petición).</summary>
public sealed class AssistantSessionLoader(TecnmInventarioDbContext db, AssetsService assets)
{
    public Task<AssistantSession> LoadAsync(long userId, string role, CancellationToken ct) =>
        AssistantSession.LoadAsync(db, assets, userId, role, ct);
}
