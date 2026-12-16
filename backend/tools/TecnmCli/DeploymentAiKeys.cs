using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TecnmCli;

/// <summary>
/// API keys de los proveedores de IA (cualquiera que OmniRoute soporte: nvidia, gemini, openai, mistral…).
/// Ver y cambiar claves exige un código de un solo uso que un ADMIN genera en su perfil: <see cref="RedeemCliCode"/>.
/// OmniRoute solo devuelve las claves enmascaradas (prefijo + ****); la clave completa que se puede mostrar es
/// IA_API_KEY, la que la API usa para hablarle a OmniRoute.
/// </summary>
internal sealed partial class Deployment
{
    public const int CodeAttempts = 3;

    public static bool HasDefaultModel(string provider) => AiGateway.DefaultModelsFor(provider).Length > 0;

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{1,40}$")]
    private static partial Regex ProviderPattern();

    /// <summary>Qué está mal en el nombre del proveedor, o null si sirve. Nunca repite lo escrito: puede ser una clave.</summary>
    internal static string? ProviderProblem(string provider) =>
        provider.Length >= 30 || provider.StartsWith("nvapi-", StringComparison.OrdinalIgnoreCase) || provider.StartsWith("sk-", StringComparison.OrdinalIgnoreCase)
            ? "Eso parece una API key. Primero escribe el nombre del proveedor (p. ej. nvidia); la clave se pide después."
        : ProviderPattern().IsMatch(provider) ? null
            : "Nombre no válido: minúsculas, números y guiones (p. ej. openai, gemini, nvidia, mistral).";

    // ------------------------------------------------------------ candado

    /// <summary>
    /// Canje atómico del código (UPDATE ... WHERE used_at IS NULL AND expires_at > now() RETURNING): lo marca usado solo si
    /// es de un ADMIN activo, y lo audita. El hash (SHA-256 del código, como lo guarda la API) llega por variable de psql.
    /// </summary>
    public const string RedeemSql = """
        SET search_path TO inventario, public;
        WITH used AS (
          UPDATE cli_auth_codes c SET used_at = now()
          FROM app_users u JOIN roles r ON r.role_id = u.role_id
          WHERE c.code_hash = :'h' AND c.used_at IS NULL AND c.expires_at > now()
            AND u.user_id = c.user_id AND u.status = 'activo' AND NOT u.is_deleted AND r.code = 'ADMIN'
          RETURNING c.cli_auth_code_id, c.user_id
        )
        INSERT INTO audit_log (table_name, record_id, action, old_data, new_data)
        SELECT 'cli_auth_codes', cli_auth_code_id, 'UPDATE', jsonb_build_object('Used', false),
               jsonb_build_object('Used', true, 'UserId', user_id, 'Source', 'tecnm cli')
        FROM used RETURNING record_id;
        """;

    public static string HashCode(string code) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(NormalizeCode(code)))).ToLowerInvariant();

    // La API genera mayúsculas sin separadores; se tolera lo que se escriba a mano.
    private static string NormalizeCode(string code) => new(code.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    /// <summary>Entrada a las acciones de administrador: canjea el código del perfil de un ADMIN (una sola vez, 5 minutos). Rechazo genérico.</summary>
    public bool RedeemCliCode(string code)
    {
        RequireInstalled();
        if (NormalizeCode(code).Length == 0) return false;
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(RedeemSql));
        var (exit, output) = Shell.Capture("docker", Psql("-t", "-A", "-v", $"h={HashCode(code)}"), input);
        return exit == 0 && output.Split('\n').Any(l => l.Trim().Length > 0 && l.Trim().All(char.IsDigit));
    }

    // ------------------------------------------------------------ OmniRoute

    private HttpClient? OmniLogin()
    {
        // Quien entra por aquí puede cambiar las claves: el estado las vuelve a contar.
        _providerCount = null;
        RequireInstalled();
        if (!AiGateway.Enabled(Env) || !AiHealthy()) { Ui.Error("OmniRoute no está encendido: tecnm ai install."); return null; }
        var http = OmniClient(TimeSpan.FromSeconds(30));
        var login = OmniSignIn(http);
        if (login == HttpStatusCode.OK) return http;
        Ui.Error($"El panel de OmniRoute rechazó la contraseña ({(int)login}).");
        http.Dispose();
        return null;
    }

    private static HttpClient OmniClient(TimeSpan timeout) =>
        new(new HttpClientHandler { CookieContainer = new CookieContainer() }) { BaseAddress = new Uri(AiGateway.LocalUrl), Timeout = timeout };

    private HttpStatusCode OmniSignIn(HttpClient http)
    {
        using var login = http.PostAsJsonAsync("api/auth/login", new { password = Env.GetValueOrDefault("OMNIROUTE_PASSWORD", "") }).GetAwaiter().GetResult();
        return login.IsSuccessStatusCode ? HttpStatusCode.OK : login.StatusCode;
    }

    /// <summary>Claves de proveedor activas en OmniRoute; null si no se pudo consultar (no se afirma nada).</summary>
    private int? ActiveProviders()
    {
        // Sin mensajes: el menú la llama en segundo plano mientras dibuja.
        using var http = OmniClient(TimeSpan.FromSeconds(5));
        try
        {
            return OmniSignIn(http) == HttpStatusCode.OK ? ListProviders(http).Count(k => k.Active) : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static readonly TimeSpan ProviderCountAge = TimeSpan.FromMinutes(1);
    private Tuple<DateTime, int?>? _providerCount;

    /// <summary>OmniRoute responde pero sin clave de ningún proveedor: Tecsito no contesta. El menú pregunta cada pocos segundos; aquí se entra al panel una vez por minuto.</summary>
    private bool AiMissingKey()
    {
        if (_providerCount is not { } last || DateTime.UtcNow - last.Item1 > ProviderCountAge)
            _providerCount = last = Tuple.Create(DateTime.UtcNow, ActiveProviders());
        return last.Item2 == 0;
    }

    public sealed record ProviderKey(string Id, string Provider, string Name, bool Active, string MaskedKey);

    private static List<ProviderKey> ListProviders(HttpClient http) =>
        (http.GetFromJsonAsync<JsonNode>("api/providers").GetAwaiter().GetResult()?["connections"]?.AsArray() ?? [])
        .Select(c => new ProviderKey(c?["id"]?.GetValue<string>() ?? "", c?["provider"]?.GetValue<string>() ?? "",
            c?["name"]?.GetValue<string>() ?? "", c?["isActive"]?.GetValue<bool>() ?? false, c?["apiKey"]?.GetValue<string>() ?? ""))
        .ToList();

    /// <summary>Claves de proveedores conectadas (enmascaradas por OmniRoute). null si no se pudo consultar.</summary>
    public IReadOnlyList<ProviderKey>? AiKeysList()
    {
        Ui.Title("API keys de proveedores de IA");
        using var http = OmniLogin();
        if (http is null) return null;
        try
        {
            var keys = ListProviders(http);
            if (keys.Count == 0) Ui.Warn("No hay ninguna: agrega una con ai keys add <proveedor>.");
            foreach (var k in keys) Ui.Info($"  {(k.Active ? "●" : "○")} {k.Provider,-12} {k.Name,-18} {k.MaskedKey}");
            Ui.Info($"Clave de la API hacia OmniRoute (IA_API_KEY): {(string.IsNullOrEmpty(Env.GetValueOrDefault("IA_API_KEY")) ? "falta" : "configurada")}");
            return keys;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            Ui.Error($"No se pudo consultar OmniRoute: {ex.Message}");
            return null;
        }
    }

    /// <summary>La clave completa que .env.prod guarda para que la API hable con OmniRoute (solo tras el candado).</summary>
    public string? AiGatewayKey() => Env.GetValueOrDefault("IA_API_KEY") is { Length: > 0 } k ? k : null;

    /// <summary>Conecta (o reemplaza) la clave de un proveedor y mete su modelo al combo de la IA.</summary>
    public bool AiKeyAdd(string provider, string apiKey, string? model)
    {
        provider = provider.Trim().ToLowerInvariant();
        if (ProviderProblem(provider) is { } problem) throw CliException.Usage(problem);
        Ui.Title($"Agregar API key de {provider}");
        if (apiKey.Trim().Length < 8) throw CliException.Usage("La API key está vacía o es demasiado corta.");
        using var http = OmniLogin();
        if (http is null) return false;
        try
        {
            return ConnectProvider(http, provider, apiKey, model);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            Ui.Error($"No se pudo hablar con OmniRoute: {ex.Message}");
            return false;
        }
    }

    /// <summary>Reemplaza la clave del proveedor en OmniRoute y mete su modelo al combo de la IA.</summary>
    private bool ConnectProvider(HttpClient http, string provider, string apiKey, string? model)
    {
        foreach (var old in ListProviders(http).Where(k => k.Provider == provider))
            http.DeleteAsync($"api/providers/{old.Id}").GetAwaiter().GetResult();
        var added = http.PostAsJsonAsync("api/providers", new { provider, name = $"tecnm-{provider}", apiKey = apiKey.Trim() }).GetAwaiter().GetResult();
        if (!added.IsSuccessStatusCode) { Ui.Error($"{provider}: OmniRoute rechazó la clave ({(int)added.StatusCode})."); return false; }
        Ui.Ok($"{provider}: clave guardada en OmniRoute (no queda en el repositorio ni en .env.prod).");

        var models = model is { Length: > 0 } ? [$"{provider}/{model.Trim()}"] : AiGateway.DefaultModelsFor(provider);
        if (models.Length == 0)
            Ui.Warn($"{provider}: sin modelo en el combo. Agrégalo con ai keys add {provider} --model <modelo> (p. ej. gpt-4o-mini).");
        else if (!EnsureComboModels(http, models)) return false;
        return true;
    }

    public bool AiKeyRemove(string provider)
    {
        Ui.Title($"Quitar API key de {provider}");
        provider = provider.Trim().ToLowerInvariant();
        using var http = OmniLogin();
        if (http is null) return false;
        try
        {
            var found = ListProviders(http).Where(k => k.Provider == provider).ToList();
            if (found.Count == 0) { Ui.Warn($"{provider}: no hay clave conectada."); return false; }
            foreach (var k in found) http.DeleteAsync($"api/providers/{k.Id}").GetAwaiter().GetResult();
            // Sus modelos salen del combo; si fueran todos, el combo queda como está y se avisa.
            var name = Env.GetValueOrDefault("IA_MODEL", AiGateway.DefaultModel);
            var (id, current) = FindCombo(http, name);
            var rest = current.Where(m => !m.StartsWith(provider + "/", StringComparison.Ordinal)).ToList();
            if (id is not null && rest.Count > 0 && rest.Count != current.Count)
                http.PutAsJsonAsync($"api/combos/{id}", new { models = rest }).GetAwaiter().GetResult();
            else if (id is not null && rest.Count == 0)
                Ui.Warn($"Era el único proveedor del combo {name}: la IA no responderá hasta que agregues otra clave.");
            Ui.Ok($"{provider}: clave eliminada de OmniRoute.");
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            Ui.Error($"No se pudo hablar con OmniRoute: {ex.Message}");
            return false;
        }
    }

    private (string? Id, List<string> Models) FindCombo(HttpClient http, string name)
    {
        var combos = http.GetFromJsonAsync<JsonNode>("api/combos").GetAwaiter().GetResult()?["combos"]?.AsArray();
        var combo = combos?.FirstOrDefault(c => c?["name"]?.GetValue<string>() == name);
        var models = combo?["models"]?.AsArray().Select(m => m?["model"]?.GetValue<string>() ?? m?.GetValue<string>() ?? "")
            .Where(m => m.Length > 0).ToList() ?? [];
        return (combo?["id"]?.GetValue<string>(), models);
    }

    /// <summary>Crea el combo si falta o le suma los modelos que no tenga (mismo orden: los nuevos al final).</summary>
    private bool EnsureComboModels(HttpClient http, string[] wanted)
    {
        var name = Env.GetValueOrDefault("IA_MODEL", AiGateway.DefaultModel);
        var (id, current) = FindCombo(http, name);
        var all = current.Concat(wanted.Where(w => !current.Contains(w))).ToList();
        var response = id is null
            ? http.PostAsJsonAsync("api/combos", new { name, strategy = "priority", models = all }).GetAwaiter().GetResult()
            : all.Count == current.Count ? null : http.PutAsJsonAsync($"api/combos/{id}", new { models = all }).GetAwaiter().GetResult();
        if (response is { IsSuccessStatusCode: false })
        {
            Ui.Warn($"No se pudo actualizar el combo {name} ({(int)response.StatusCode}); revísalo en el panel.");
            return false;
        }
        Ui.Ok($"Combo {name}: {string.Join(" → ", all)}.");
        return true;
    }
}
