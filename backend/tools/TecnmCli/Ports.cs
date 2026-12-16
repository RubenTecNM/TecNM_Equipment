using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace TecnmCli;

/// <summary>Puertos publicados: pantallas (web), proxy de la API y, si se pide, PostgreSQL en 127.0.0.1.</summary>
internal sealed record PortSet(int Web, int Api, int? Db);

/// <summary>Un servicio y dónde se entra a él; Running=false se muestra como "apagado". Warning: encendido, pero le falta algo para servir.</summary>
internal sealed record ServiceInfo(string Name, string Where, bool Running, string? Warning = null);

internal static class PortRules
{
    public const int DefaultWeb = 6010;
    public const int DefaultApi = 6011;
    private const int OmniRoute = 20128;

    public static PortSet Read(IReadOnlyDictionary<string, string> env) => new(
        int.TryParse(env.GetValueOrDefault("WEB_PORT"), out var w) ? w : DefaultWeb,
        int.TryParse(env.GetValueOrDefault("API_PORT"), out var a) ? a : DefaultApi,
        int.TryParse(env.GetValueOrDefault("DB_PORT"), out var d) ? d : null);

    /// <summary>Problemas de un juego de puertos (vacío = válido). No mira si el puerto está libre en el equipo.</summary>
    public static IReadOnlyList<string> Problems(PortSet p)
    {
        var problems = new List<string>();
        foreach (var (name, port) in new[] { ("web", p.Web), ("api", p.Api) }.Concat(p.Db is { } d ? [("db", d)] : []))
            if (port is < 1024 or > 65535) problems.Add($"Puerto {name}: de 1024 a 65535.");
        var all = new[] { p.Web, p.Api }.Concat(p.Db is { } x ? [x] : []).Append(OmniRoute).ToList();
        if (all.Count != all.Distinct().Count()) problems.Add($"Los puertos deben ser distintos entre sí y distintos de {OmniRoute} (panel de IA).");
        return problems;
    }

    /// <summary>¿Hay algo escuchando en este equipo en ese puerto? (para el sandbox, que no corre en Docker)</summary>
    // Se consulta la tabla del sistema (IPv4 e IPv6): conectar a un puerto cerrado tarda ~2 s en Windows.
    public static bool IsListening(int port) =>
        IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(e => e.Port == port);

    public static bool IsFree(int port)
    {
        try
        {
            using var listener = new TcpListener(IPAddress.Any, port);
            listener.Start();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }
}

internal sealed partial class Deployment
{
    private string DbPortFile => Path.Combine(Root, "database", "docker-compose.dbport.yml");

    public PortSet Ports => PortRules.Read(Env);

    public PortSet ShowPorts()
    {
        Ui.Title("Puertos");
        var p = Ports;
        Ui.Info($"Pantallas (web):  https://{Host}:{p.Web}");
        Ui.Info($"API (proxy):      https://{Host}:{p.Api}");
        Ui.Info(p.Db is { } db ? $"Base de datos:    127.0.0.1:{db} (solo este equipo)" : "Base de datos:    sin publicar (solo red interna de Docker)");
        Ui.Info("Cambiar: tecnm ports set --web N --api N [--db N | --db off] --yes");
        return p;
    }

    /// <summary>Guarda los puertos en .env.prod y recrea web y api con ellos. Quien llama ya confirmó.</summary>
    public bool SetPorts(PortSet wanted)
    {
        Ui.Title("Cambiar puertos");
        RequireInstalled();
        var current = Ports;
        var problems = PortRules.Problems(wanted);
        if (problems.Count > 0) throw CliException.Usage(string.Join(" ", problems));
        foreach (var (name, port, old) in new (string, int?, int?)[] { ("web", wanted.Web, current.Web), ("api", wanted.Api, current.Api), ("db", wanted.Db, current.Db) })
            if (port is { } p && p != old && !PortRules.IsFree(p))
                throw new CliException(ExitCodes.NotReady, "PORT_IN_USE", $"El puerto {p} ({name}) ya está ocupado en este equipo.", "Elige otro.");
        if (wanted == current) { Ui.Ok("Ya estaban así: nada que cambiar."); return true; }

        var text = ProdEnv.Set(ProdEnv.Set(ProdEnv.Set(File.ReadAllText(EnvFile),
            "WEB_PORT", wanted.Web.ToString()), "API_PORT", wanted.Api.ToString()), "DB_PORT", wanted.Db?.ToString() ?? "");
        Certificates.WriteSecret(EnvFile, text);
        Ui.Ok("Puertos guardados en database/.env.prod.");

        // web se reconstruye: la SPA lleva fijo el puerto de la API (VITE_API_BASE_URL) al compilar.
        if (Shell.Stream("docker", Compose("up", "-d", "--build", "web", "api", "db")) != 0) return false;
        return WaitHealthy();
    }
}
