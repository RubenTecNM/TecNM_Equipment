using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TecnmCli.Backups;
using TecnmCli.Tui;

namespace TecnmCli;

/// <summary>
/// Operaciones sobre el despliegue de producción (database/docker-compose.prod.yml).
/// Todo pasa por docker compose; la BD y la API no tienen puertos publicados.
/// Ninguna operación pregunta nada: el menú (Menu.cs) pide los datos y el modo directo (Commands.cs) los toma
/// de las opciones. Un requisito que falta corta con CliException; una operación que falla devuelve false.
/// </summary>
internal sealed partial class Deployment(string root)
{
    public string Root { get; } = root;
    private string ComposeFile => Path.Combine(Root, "database", "docker-compose.prod.yml");
    private string EnvFile => Path.Combine(Root, "database", ".env.prod");
    public string CertDir => Path.Combine(Root, "database", "certs");
    public string BackupDir => Path.Combine(Root, "database", "backups");

    /// <summary>Raíz del repo: TECNM_ROOT o la primera carpeta (subiendo) que tenga el compose de producción.</summary>
    public static string? FindRoot()
    {
        var fromEnv = Environment.GetEnvironmentVariable("TECNM_ROOT");
        if (!string.IsNullOrWhiteSpace(fromEnv)) return Path.GetFullPath(fromEnv);

        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "database", "docker-compose.prod.yml")))
                    return dir.FullName;
        }
        return null;
    }

    internal string[] Compose(params string[] args) =>
        ["compose", "-f", ComposeFile, .. (Ports.Db is not null ? new[] { "-f", DbPortFile } : []), "--env-file", EnvFile, .. args];

    /// <summary>Variables de IA para la API del sandbox (la clave la crea "ai install" en .env.prod).</summary>
    public Dictionary<string, string> SandboxAiEnv() => Sandbox.AiEnv(Env);

    internal Dictionary<string, string> Env => File.Exists(EnvFile)
        ? ProdEnv.Parse(File.ReadAllText(EnvFile))
        : new Dictionary<string, string>();

    private string Host => Env.GetValueOrDefault("PUBLIC_HOST", "localhost");
    public string WebUrl => $"https://{Host}:{Ports.Web}";
    private string HealthUrl => $"https://{Host}:{Ports.Api}/api/health";
    public bool IsInstalled => File.Exists(EnvFile);

    private string[] Psql(params string[] extra)
    {
        var env = Env;
        return Compose(["exec", "-T", "db", "psql", "-v", "ON_ERROR_STOP=1", "-q",
            "-U", env["POSTGRES_USER"], "-d", env["POSTGRES_DB"], .. extra]);
    }

    // ---------------------------------------------------------------- estado

    public bool IsHealthy() => File.Exists(EnvFile) && Shell.IsHealthy(HealthUrl, CertDir);

    /// <summary>
    /// Ids de los puntos del principal y fechas del formato anterior, del más nuevo al más viejo. Lo consulta el estado
    /// cada pocos segundos: no toca el segundo destino, que puede ser una carpeta de red lenta o desconectada.
    /// </summary>
    public IReadOnlyList<string> BackupStamps() => BackupStamps(ReadBackupPlan());

    internal IReadOnlyList<string> BackupStamps(BackupPlan plan) =>
        BackupDestinations(plan, touchSecond: false).SelectMany(x => x.Dest.PointIds()).Concat(LegacyStamps())
            .Distinct().OrderByDescending(s => s, StringComparer.Ordinal).ToList();

    private IReadOnlyList<string> LegacyStamps() =>
        Directory.Exists(BackupDir) ? BackupFiles.Stamps(Directory.GetFiles(BackupDir).Select(Path.GetFileName)!) : [];

    /// <summary>Puntos (con destino y estado) y respaldos del formato anterior, del más nuevo al más viejo.</summary>
    public IReadOnlyList<BackupInfo> Backups()
    {
        var all = new List<BackupInfo>();
        foreach (var (name, dest) in OpenDestinations(ReadBackupPlan()))
            foreach (var id in dest.PointIds())
                all.Add(dest.ReadManifest(id) is { } m
                    ? new BackupInfo(id, m.Base.Bytes + m.Documentos.Sum(x => x.Bytes), true, name, "ok")
                    : new BackupInfo(id, 0, false, name, "dañado"));
        all.AddRange(LegacyStamps().Select(stamp =>
        {
            var (db, docs) = (new FileInfo(Path.Combine(BackupDir, BackupFiles.DbFile(stamp))), new FileInfo(Path.Combine(BackupDir, BackupFiles.DocsFile(stamp))));
            return new BackupInfo(stamp, db.Length + (docs.Exists ? docs.Length : 0), docs.Exists, "formato-anterior", "ok");
        }));
        // Un punto copiado en los dos destinos es una sola opción: sano si alguna copia lo está.
        return all.GroupBy(b => b.Stamp).Select(g => g.FirstOrDefault(b => b.Estado == "ok") is { } ok
                ? ok with { Destino = string.Join(", ", g.Select(b => b.Destino)) }
                : g.First() with { Destino = string.Join(", ", g.Select(b => b.Destino)) })
            .OrderByDescending(b => b.Stamp, StringComparer.Ordinal).ToList();
    }

    private string PlanFile => Path.Combine(Root, "database", "respaldos.json");

    /// <summary>database/respaldos.json (o los valores por omisión) con los destinos relativos resueltos contra la raíz.</summary>
    internal BackupPlan LoadBackupPlan()
    {
        var p = BackupPlan.Load(PlanFile);
        return p with
        {
            Destinos = p.Destinos with
            {
                Principal = Path.GetFullPath(p.Destinos.Principal, Root),
                Segundo = p.Destinos.Segundo is { } s ? Path.GetFullPath(s, Root) : null,
            },
        };
    }

    private static bool _planWarned;

    /// <summary>Para lo que solo lee (estado, listas): un plan inválido avisa una vez y se usan los valores por omisión (sin guardarlos).</summary>
    internal BackupPlan ReadBackupPlan()
    {
        try { return LoadBackupPlan(); }
        catch (CliException e)
        {
            if (!_planWarned) Ui.Warn($"{e.Message} Se usan los valores por omisión hasta corregirlo.");
            _planWarned = true;
            var p = BackupPlan.Default;
            return p with { Destinos = p.Destinos with { Principal = Path.GetFullPath(p.Destinos.Principal, Root) } };
        }
    }

    /// <summary>exec en el contenedor si corre; si no, un contenedor de un solo uso del servicio con sus mismos volúmenes.</summary>
    internal static string[] ServiceCommand(string service, bool running, params string[] cmd) => running
        ? ["exec", "-T", service, .. cmd]
        : ["run", "--rm", "--no-deps", "-T", "--entrypoint", cmd[0], service, .. cmd[1..]];

    /// <summary>¿El contenedor de la api está corriendo? (uno que se reinicia en bucle no cuenta). Se mira una vez por operación.</summary>
    private bool ApiRunning()
    {
        var (code, output) = Shell.Capture("docker", Compose("ps", "--status", "running", "--services"));
        return code == 0 && output.Split('\n').Any(l => l.Trim() == "api");
    }

    /// <summary>
    /// Destino donde se escribe un punto: el principal (se crea si está vacío o no existe y se puede crear); si no se
    /// puede usar, el segundo si abre con el mismo repoId. Ninguno: CliException y no se toma el punto.
    /// </summary>
    internal static BackupDestination OpenForPoint(BackupPlan p, string? repoId)
    {
        var repo = repoId ?? Guid.NewGuid().ToString();
        var principal = p.Destinos.Principal;
        string why;
        try
        {
            if (BackupDestination.TryOpen(principal, repo) is { } d) return d;
            // Con el repositorio ya creado, una carpeta vacía sin marcador suele ser un disco sin montar: no se escribe ahí.
            if (repoId is not null && Directory.Exists(principal) && !Directory.EnumerateFileSystemEntries(principal).Any())
                why = $"{principal} está vacía y sin marcador (¿disco sin montar?); si la reemplazaste a propósito, ejecuta tecnm backup init";
            else return BackupDestination.Init(principal, repo);
        }
        catch (CliException e) { why = e.Message; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { why = e.Message; }
        if (p.Destinos.Segundo is { } s && BackupDestination.TryOpen(s, repo) is { } second)
        {
            Ui.Warn($"El destino principal no se puede usar: {why}. El punto se guarda en el segundo: {second.Root}");
            return second;
        }
        throw new CliException(ExitCodes.NotReady, "BACKUP_DEST_UNAVAILABLE",
            $"No se pudo usar el destino principal ({why}) ni el segundo: no se tomó el punto.",
            "Conecta el disco o corrige el plan (tecnm backup plan set --principal RUTA).");
    }

    /// <summary>El repoId vive en los marcadores: el del principal o, si no está (disco cambiado o renombrado), el del segundo.</summary>
    internal static string? RepoId(BackupPlan p) =>
        BackupDestination.ReadRepoId(p.Destinos.Principal) ?? (p.Destinos.Segundo is { } s ? BackupDestination.ReadRepoId(s) : null);

    private static IEnumerable<(string Name, BackupDestination Dest)> OpenDestinations(BackupPlan p)
    {
        if (RepoId(p) is not { } repo) yield break;
        foreach (var (name, path) in new[] { ("principal", p.Destinos.Principal), ("segundo", p.Destinos.Segundo) })
            if (path is not null && BackupDestination.TryOpen(path, repo) is { } d) yield return (name, d);
    }

    /// <summary>Todo el estado como datos: lo usan el panel del menú, "tecnm status" y "tecnm status --json".</summary>
    public StatusInfo GetStatus(bool withContainers = true)
    {
        var docker = DockerAvailable();
        var installed = IsInstalled;
        var cert = Certificates.ReadServer(CertDir);
        var aiEnabled = installed && AiGateway.Enabled(Env);
        var containers = withContainers && installed && docker ? Containers() : [];
        var aiHealthy = aiEnabled && docker && AiHealthy();
        var aiMissingKey = aiHealthy && AiMissingKey();
        var plan = installed ? ReadBackupPlan() : null;
        return new StatusInfo(
            Installed: installed,
            DockerAvailable: docker,
            Healthy: installed && IsHealthy(),
            WebUrl: WebUrl,
            HealthUrl: HealthUrl,
            Containers: containers,
            CertificateDaysLeft: cert is null ? null : (cert.NotAfter - DateTime.Now).Days,
            LastBackup: BackupStamps().FirstOrDefault(),
            AiEnabled: aiEnabled,
            AiHealthy: aiHealthy,
            BackupScheduled: installed && BackupScheduled(),
            Services: BuildServices(installed, containers, aiHealthy, aiMissingKey),
            BackupWarnings: installed ? BackupWarnings() : [],
            PlanBackup: plan is null ? null : BackupPanel.PlanLine(plan, DateTimeOffset.Now),
            ContinuousBackup: plan is null ? null : BackupPanel.ContinuousLine(plan, plan.Continuo.Activo ? ContinuousLast(plan) : null, DateTimeOffset.Now),
            AiMissingKey: aiMissingKey);
    }

    private List<ServiceInfo> BuildServices(bool installed, IReadOnlyList<ContainerInfo> containers, bool aiHealthy, bool aiMissingKey)
    {
        bool Up(string service) => containers.Any(c => c.Service == service && c.State == "running");
        var p = Ports;
        List<ServiceInfo> list =
        [
            new("Pantallas", $"https://{Host}:{p.Web}", installed && Up("web")),
            new("API", $"https://{Host}:{p.Api}", installed && Up("api")),
            new("Base de datos", p.Db is { } db ? $"127.0.0.1:{db}" : "red interna de Docker", installed && Up("db")),
            new("Asistente IA", AiGateway.LocalUrl, aiHealthy, aiMissingKey ? "encendido sin clave de proveedor: opción I" : null),
            // El sandbox no corre en Docker: se mira si algo escucha en sus puertos.
            new("Sandbox (pantallas)", "http://localhost:5173", PortRules.IsListening(5173)),
            new("Sandbox (API)", "http://localhost:5112", PortRules.IsListening(5112)),
        ];
        return list;
    }

    /// <summary>docker compose ps en JSON: una línea por contenedor o un arreglo, según la versión de compose.</summary>
    private List<ContainerInfo> Containers()
    {
        var (code, output) = Shell.Capture("docker", Compose("ps", "--all", "--format", "json"));
        return code == 0 ? ParseContainers(output) : [];
    }

    public static List<ContainerInfo> ParseContainers(string output)
    {
        var text = output.Trim();
        var items = new List<JsonElement>();
        try
        {
            if (text.StartsWith('[')) items.AddRange(JsonDocument.Parse(text).RootElement.EnumerateArray());
            else items.AddRange(text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Where(l => l.TrimStart().StartsWith('{')).Select(l => JsonDocument.Parse(l).RootElement));
        }
        catch (JsonException)
        {
            return [];
        }
        static string Field(JsonElement e, string name) => e.TryGetProperty(name, out var v) ? v.ToString() : "";
        return items.Select(e => new ContainerInfo(Field(e, "Service"), Field(e, "State"), Field(e, "Health"), Field(e, "Status"))).ToList();
    }

    public void Status(StatusInfo status)
    {
        Ui.Title("Contenedores");
        if (status.Containers.Count == 0) Ui.Warn(status.Installed ? "Sin contenedores (o Docker no responde)." : "No instalado: tecnm install.");
        foreach (var c in status.Containers)
            Ui.Info($"  {(c.State == "running" ? "●" : "○")} {c.Service,-6} {c.Status}");
        Ui.Title("Servicios");
        foreach (var s in status.Services)
            Ui.Info(s.Warning is not null ? $"  ◐ {s.Name,-20} {s.Warning}" : s.Running ? $"  ● {s.Name,-20} {s.Where}" : $"  ○ {s.Name,-20} apagado");
        Ui.Title("Salud");
        if (!status.DockerAvailable) Ui.Error("Docker no responde.");
        if (status.Healthy) Ui.Ok($"API y base de datos responden ({HealthUrl})");
        else Ui.Error($"Sin respuesta en {HealthUrl}");
        Ui.Info($"Pantallas: {WebUrl}");
        Ui.Info($"Certificado: {(status.CertificateDaysLeft is { } d ? $"{d} días" : "no hay")}   Último respaldo: {status.LastBackup ?? "ninguno"}");
        if (status.Installed && !status.BackupScheduled)
            Ui.Warn(BackupScheduleState() == CronState.Legacy
                ? "La tarea de respaldo es del formato anterior (solo 02:00): ejecuta tecnm schedule-backup (opción P)."
                : "Respaldo programado NO instalado: opción P o tecnm schedule-backup.");
        else if (status.PlanBackup is { } planLine) Ui.Info($"Respaldo del plan: {planLine.Texto}");
        if (status.ContinuousBackup is { } continuous) Ui.Info($"Respaldo continuo: {continuous.Texto}");
        // Sin punto en 26 h, copia atrasada, prueba fallida o vieja, puntos dañados, limpieza sin terminar (panel: opción P).
        foreach (var warning in status.BackupWarnings ?? []) Ui.Warn($"Respaldos: {warning}");
        if (status.AiMissingKey) Ui.Warn("Asistente IA: falta la clave de un proveedor y Tecsito no contesta. Agrégala en tecnm, opción I > Claves API.");
        else Ui.Info($"Asistente IA: {(status.AiEnabled ? (status.AiHealthy ? "listo" : "sin responder") : "apagado")}");
    }

    public bool Logs(int tail = 80)
    {
        RequireInstalled();
        return Shell.Stream("docker", Compose("logs", "--tail", tail.ToString(CultureInfo.InvariantCulture), "api", "web")) == 0;
    }

    /// <summary>Los mismos logs como líneas, para el visor del menú.</summary>
    public IReadOnlyList<string> ReadLogs(int tail)
    {
        RequireInstalled();
        var (code, output) = Shell.Capture("docker", Compose("logs", "--no-color", "--tail", tail.ToString(CultureInfo.InvariantCulture), "api", "web"));
        if (code != 0) throw new IOException(output.Trim());
        return output.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
    }

    // ------------------------------------------------------------- servicios

    public bool Start()
    {
        Ready();
        WarnPendingAccess();
        return Shell.Stream("docker", Compose("up", "-d")) == 0 && WaitHealthy();
    }

    public bool Stop()
    {
        RequireInstalled();
        return Shell.Stream("docker", Compose("stop")) == 0;
    }

    public bool Restart()
    {
        Ready();
        return Shell.Stream("docker", Compose("restart")) == 0 && WaitHealthy();
    }

    public static bool DockerAvailable() => Shell.Capture("docker", ["info", "--format", "{{.ServerVersion}}"]).Code == 0;

    private static void RequireDocker()
    {
        if (!DockerAvailable())
            throw new CliException(ExitCodes.NotReady, "DOCKER_UNAVAILABLE", "Docker no responde.",
                "Instálalo o inícialo (Windows: Docker Desktop; Linux: usuario en el grupo docker o sudo).");
    }

    private void RequireInstalled()
    {
        RequireDocker();
        if (!File.Exists(EnvFile))
            throw new CliException(ExitCodes.NotReady, "NOT_INSTALLED", "No existe database/.env.prod: el sistema no está instalado.", "tecnm install");
    }

    /// <summary>Docker disponible y .env.prod válido; si no, corta con un error que dice qué falta.</summary>
    private void Ready()
    {
        RequireInstalled();
        var problems = ProdEnv.Problems(Env);
        if (problems.Count > 0)
            throw new CliException(ExitCodes.NotReady, "ENV_INVALID", string.Join(" ", problems), "Corrige database/.env.prod.");
    }

    /// <summary>Sin ADMIN_EMAILS y ALLOWED_EMAIL_DOMAINS válidos nadie podría administrar o entrar al sistema.</summary>
    private static void AccessGuard(IReadOnlyDictionary<string, string> env)
    {
        var problems = ProdEnv.AccessProblems(env);
        if (problems.Count > 0)
            throw new CliException(ExitCodes.Usage, "ACCESS_INVALID", string.Join(" ", problems),
                "Indica --admin-emails a@dominio,b@dominio --domains dominio (o tecnm admin).");
    }

    /// <summary>Antes de actualizar: con el acceso incompleto la API queda "en línea" pero nadie puede entrar.</summary>
    private static void CentralLoginGuard(IReadOnlyDictionary<string, string> env)
    {
        var problems = ProdEnv.CentralLoginProblems(env);
        if (problems.Count > 0)
            throw new CliException(ExitCodes.NotReady, "ENV_INVALID", string.Join(" ", problems),
                "Corrige database/.env.prod con los datos que entrega LoginControl al registrar el módulo.");
    }

    /// <summary>Instalar y arrancar no exigen los accesos: LoginControl los entrega al registrar el sitio, que puede ser después.</summary>
    private void WarnPendingAccess()
    {
        var env = Env;
        var pending = ProdEnv.AccessProblems(env).Concat(ProdEnv.CentralLoginProblems(env)).ToList();
        if (pending.Count > 0)
            Ui.Warn($"El acceso está incompleto. {string.Join(" ", pending)} Complétalo en database/.env.prod y ejecuta tecnm start.");
    }

    private bool WaitHealthy()
    {
        try
        {
            if (ProgressDisplay.WaitFor("Esperando a que la API responda", IsHealthy, TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(2)))
            {
                Ui.Ok($"En línea: {WebUrl}");
                return true;
            }
            Ui.Error("La API no respondió en 2 minutos. Revisa los logs: tecnm logs.");
        }
        // Se responde false en vez de dejar pasar la excepción: Restore todavía tiene que decir qué faltó.
        catch (OperationCanceledException) { Ui.Warn("Dejaste de esperar: la API puede seguir arrancando."); }
        return false;
    }

    private bool WaitDatabase()
    {
        var env = Env;
        if (ProgressDisplay.WaitFor("Esperando a la base de datos",
            () => Shell.Capture("docker", Compose("exec", "-T", "db", "pg_isready", "-U", env["POSTGRES_USER"], "-d", env["POSTGRES_DB"])).Code == 0,
            TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(1))) return true;
        Ui.Error("La base de datos no arrancó.");
        return false;
    }

    // ------------------------------------------------------ instalar/actualizar

    // Solo dígitos no es un host: casi siempre es el puerto escrito por error.
    [GeneratedRegex("^(?![0-9]+$)[A-Za-z0-9][A-Za-z0-9.-]{0,252}$")]
    internal static partial Regex HostPattern();

    private const string DbVolume = "tecnm-prod_pgdata";

    /// <summary>PostgreSQL conserva la contraseña con la que se creó: un .env.prod nuevo sobre esa base deja a la API sin conexión.</summary>
    private static void OrphanDatabaseGuard()
    {
        if (Shell.Capture("docker", ["volume", "inspect", DbVolume]).Code != 0) return;
        throw new CliException(ExitCodes.NotReady, "DATABASE_EXISTS",
            "Ya existe la base de datos de una instalación anterior, pero falta su database/.env.prod (ahí está su contraseña).",
            "Recupera ese archivo. Si NO necesitas esos datos, bórralos: "
            + $"docker rm -f tecnm-prod-web-1 tecnm-prod-api-1 tecnm-prod-db-1; docker volume rm {DbVolume}");
    }

    public static string DefaultHost => Shell.LocalIPv4() ?? "localhost";

    /// <summary>Primera instalación o completar una a medias. host solo se usa si aún no existe .env.prod.</summary>
    public bool Install(string? host, string? adminEmails = null, string? domains = null)
    {
        Ui.Title("Instalar");
        RequireDocker();
        if (!File.Exists(EnvFile))
        {
            host = string.IsNullOrWhiteSpace(host) ? DefaultHost : host.Trim();
            if (!HostPattern().IsMatch(host)) throw CliException.Usage($"«{host}» no es una IP o nombre válido (sin https:// ni puerto; p. ej. localhost).", null);
            OrphanDatabaseGuard();
            var fresh = ProdEnv.Generate(host, string.Join(',', ProdEnv.SplitList(adminEmails)), domains is null ? ProdEnv.DefaultDomains : string.Join(',', ProdEnv.SplitList(domains)));
            // Los accesos se pueden capturar después de instalar; si vienen, deben ser válidos.
            if (adminEmails is not null || domains is not null) AccessGuard(ProdEnv.Parse(fresh));
            Directory.CreateDirectory(Path.GetDirectoryName(EnvFile)!);
            Certificates.WriteSecret(EnvFile, fresh);
            Ui.Ok($"database/.env.prod creado para {host} con contraseñas aleatorias (no se muestran).");
        }
        else
        {
            Ui.Info("database/.env.prod ya existe: se conserva.");
            if (adminEmails is not null || domains is not null) SetAccess(adminEmails, domains);
        }
        Ready();

        if (Certificates.ReadServer(CertDir) is null)
        {
            Certificates.Issue(CertDir, Host, DateTimeOffset.Now);
            Ui.Ok($"Certificado HTTPS emitido para {Host} con la CA propia (database/certs/ca.crt).");
        }

        Ui.Title("Construyendo e iniciando contenedores");
        if (Shell.Stream("docker", Compose("build")) != 0) return false;
        OperationScope.Token.ThrowIfCancellationRequested();
        if (!Deploy()) return false;

        Ui.Title("Listo");
        Ui.Info($"Pantallas: {WebUrl}");
        WarnPendingAccess();
        Ui.Info("Instala el certificado raíz en cada equipo para quitar la advertencia (opción C o tecnm cert help).");
        // Un sistema sin respaldo automático se olvida: se programa solo. Con "dotnet run" no se puede (necesita el exe).
        try { ScheduleBackup(); }
        catch (CliException ex) { Ui.Warn($"{ex.Message} Programa la tarea de respaldo con la opción P o tecnm schedule-backup."); }
        return true;
    }

    /// <summary>Versión del código que se desplegaría (se muestra antes de confirmar).</summary>
    public string? PendingCommit()
    {
        var (gitCode, commit) = Shell.Capture("git", ["-C", Root, "log", "-1", "--format=%h %s"]);
        return gitCode == 0 ? commit.Trim() : null;
    }

    /// <summary>Respalda, reconstruye y reinicia. Quien llama ya confirmó (menú: pregunta; directo: --yes).</summary>
    public bool Update()
    {
        Ui.Title("Actualizar");
        Ready();
        // Sin LoginControl todavía (ninguno de sus datos) se entra con el administrador local: basta avisar. A medias, no se sigue.
        if (ProdEnv.CentralStarted(Env))
        {
            AccessGuard(Env);
            CentralLoginGuard(Env);
        }
        else WarnPendingAccess();
        if (PendingCommit() is { } commit) Ui.Info($"Código a desplegar: {commit}  (haz git pull antes si hace falta)");
        if (ActivityNote() is { } note) Ui.Info(note);
        if (!Backup("previo-a-actualizar", force: true)) { Ui.Error("Sin respaldo no se actualiza."); return false; }
        UpgradeLegacySchedule();
        OperationScope.Token.ThrowIfCancellationRequested();

        if (Shell.Stream("docker", Compose("build")) != 0) { Ui.Error("Falló la construcción; producción sigue con la versión anterior."); return false; }
        // Último punto donde cancelar no deja nada a medias.
        OperationScope.Token.ThrowIfCancellationRequested();
        IReadOnlyList<DocRow> before;
        try { before = DocumentRows(); }
        catch (IOException e) { Ui.Error($"No se pudo leer la lista de documentos; producción sigue igual: {e.Message}"); return false; }
        var deployed = Deploy();
        return CheckDocuments(before) && deployed;
    }

    /// <summary>
    /// Con las imágenes ya construidas: la API termina lo que tiene en curso y se detiene (la base puede reiniciarse y
    /// cortaría esas escrituras), luego la base y su esquema, y al final la API nueva, que así nunca ve un esquema viejo.
    /// </summary>
    private bool Deploy()
    {
        // El mismo plazo que stop_grace_period: el contenedor de una versión anterior todavía tiene el de 10 s.
        Shell.Capture("docker", Compose("stop", "-t", "40", "api"));
        if (Shell.Stream("docker", Compose("up", "-d", "db")) != 0 || !WaitDatabase() || !ApplyScripts())
        {
            // El contenedor sigue siendo el de la versión anterior (aún no se recrea); en una primera instalación no existe.
            Shell.Capture("docker", Compose("start", "api"));
            Ui.Error("No se actualizó la API: sigue la versión anterior. Corrige el error de arriba y repite.");
            return false;
        }
        return Shell.Stream("docker", Compose("up", "-d")) == 0 && WaitHealthy();
    }

    /// <summary>database.sql y scripts/ en el orden del README (son idempotentes).</summary>
    private bool ApplyScripts()
    {
        Ui.Title("Aplicando esquema y scripts");
        var order = SqlScripts.ProductionOrder(File.ReadAllText(Path.Combine(Root, "scripts", "README.md")));
        var error = ProgressDisplay.Steps("Esquema y scripts", [.. order], script =>
        {
            using var file = File.OpenRead(Path.Combine(Root, script));
            var (code, output) = Shell.Capture("docker", Psql(), file);
            return code == 0 ? null : $"{script} falló: {output.Trim()}";
        });
        if (error is not null) Ui.Error(error);
        return error is null;
    }

    // ------------------------------------------------------------- respaldos

    /// <summary>Toma un punto de recuperación en el destino principal (siempre: un respaldo pedido no se omite por "sin cambios").</summary>
    public bool Backup(string tipo = "manual", bool? apiRunning = null, bool force = false)
    {
        Ui.Title("Respaldo");
        PointResult r;
        BackupDestination dest;
        try
        {
            using var _ = BackupRunner.ProcessLock(Root, BackupRunner.ManualLockWait);
            (r, dest) = TakePoint(LoadBackupPlan(), tipo, apiRunning, force);
        }
        catch (BackupBusyException e) { Ui.Error($"{e.Message} No se tomó el punto."); return false; }
        if (r.Outcome == PointOutcome.Failed) { Ui.Error($"No se tomó el punto: {r.Detail}"); return false; }
        if (r.Outcome == PointOutcome.NoChanges) { Ui.Ok("Sin cambios desde el último punto."); return true; }
        Ui.Ok($"Punto {r.PointId} ({tipo}) en {dest.Root}");
        if (r.Detail is not null) Ui.Warn(r.Detail);
        return true;
    }

    /// <summary>
    /// ¿Hay cambios desde el último punto? Se pregunta antes de esperar a la CPU (spec: primero cambios, luego CPU).
    /// Ante cualquier duda (Docker, destino), true: el punto decide y anota el error real.
    /// </summary>
    internal bool PointHasChanges(BackupPlan plan)
    {
        try
        {
            Ready();
            if (RepoId(plan) is not { } repo) return true;
            // Contra el principal, como el punto: sin principal, true, y el punto muestra el problema (o usa el segundo).
            if (BackupDestination.TryOpen(plan.Destinos.Principal, repo) is not { } principal) return true;
            var last = principal.PointIds().Reverse().Select(principal.ReadManifest).FirstOrDefault(m => m is not null);
            return !PointWriter.Unchanged(last, new DockerBackupSource(this, plan.Recursos, apiRunning: true).ReadChangeMarker());
        }
        catch (Exception e) when (e is not OperationCanceledException) { return true; }
    }

    // Solo la carpeta de siempre: un USB exFAT o un recurso de red no aceptan permisos Unix.
    private void ProtectBackupDir(BackupDestination dest)
    {
        if (!OperatingSystem.IsWindows() && dest.Root == Path.GetFullPath(BackupDir))
            File.SetUnixFileMode(dest.Root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>
    /// El punto en sí, sin candado de proceso (quien llama lo tiene). Docker o .env.prod mal: CliException;
    /// destino ocupado: BackupBusyException. El historial lo escribe PointWriter en el destino usado.
    /// </summary>
    internal (PointResult Result, BackupDestination Dest) TakePoint(BackupPlan plan, string tipo, bool? apiRunning, bool force)
    {
        Ready();
        var dest = OpenForPoint(plan, RepoId(plan));
        var apiUp = apiRunning ?? ApiRunning();
        ProtectBackupDir(dest);
        var r = ProgressDisplay.Busy("Tomando el punto de recuperación…", () => new PointWriter(dest, new DockerBackupSource(this, plan.Recursos, apiUp),
            new DocumentIndex(Path.Combine(dest.Root, "indice.json")), new BackupHistory(Path.Combine(dest.Root, "historial.jsonl")),
            () => DateTimeOffset.Now).TakePoint(tipo, force: force));
        if (r.Outcome == PointOutcome.Done && plan.Destinos.Segundo is null) Ui.Info("Sin segundo destino: copia los respaldos también fuera del servidor.");
        return (r, dest);
    }

    /// <summary>
    /// Vacía el esquema y carga el respaldo en una sola transacción. "pg_restore --clean" no sirve con respaldos de otra versión:
    /// no puede borrar tablas de las que dependen objetos que el respaldo no conoce. El SQL se genera completo antes de
    /// tocar la base: un .dump dañado no llega a borrar nada.
    /// </summary>
    internal const string RestoreScript =
        "f=$(mktemp) && trap 'rm -f \"$f\"' EXIT"
        + " && { echo 'SET client_min_messages = warning; DROP SCHEMA IF EXISTS inventario CASCADE;' && pg_restore --no-owner -f -; } > \"$f\""
        + " && psql -X -q -v ON_ERROR_STOP=1 --single-transaction -U \"$POSTGRES_USER\" -d \"$POSTGRES_DB\" -o /dev/null -f \"$f\"";

    /// <summary>
    /// Reemplaza todos los datos por los de un punto (o un respaldo del formato anterior). Quien llama ya confirmó
    /// (menú: RESTAURAR; directo: --yes).
    /// </summary>
    public bool Restore(string id)
    {
        Ui.Title("Restaurar respaldo");
        Ready();
        var plan = LoadBackupPlan();
        var apiUp = ApiRunning();
        if (!OpenDestinations(plan).Any(x => x.Dest.PointIds().Contains(id))) return RestoreLegacy(id, apiUp);

        var leftover = Shell.Capture("docker", Compose(ServiceCommand("api", apiUp, "sh", "-c", PointRestorer.DocumentsLeftoverScript, "sh", DocumentsRoot))).Code;
        if (leftover == PointRestorer.LeftoverPrevious)
            throw new CliException(ExitCodes.NotReady, "DOCUMENTS_LEFTOVER",
                $"Existe {DocumentsRoot}/.anterior: una restauración anterior quedó a medias y ahí pueden estar los únicos documentos vivos. No se restauró nada.",
                "Revísalo a mano en el volumen de documentos y bórralo cuando ya no haga falta.");
        if (leftover == PointRestorer.LeftoverStaged) Ui.Warn($"Quedó {DocumentsRoot}/.restaurando de un intento anterior: se reemplaza.");

        // Antes de tomar el candado del destino: el punto de seguridad se escribe en el principal, que puede ser el mismo.
        if (!Backup("previo-a-restaurar", apiUp, force: true)) { Ui.Error("No se pudo sacar el respaldo de seguridad: no se restaura."); return false; }
        OperationScope.Token.ThrowIfCancellationRequested();

        RestoreSource? src;
        try { src = ProgressDisplay.Busy("Verificando el punto…", () => PointRestorer.Find(plan, RepoId(plan)!, id)); }
        catch (BackupBusyException e)
        {
            throw new CliException(ExitCodes.NotReady, "BACKUP_BUSY", $"{e.Message} No se restauró nada.", "Espera a que termine el otro respaldo y repite.");
        }
        if (src is null)
            throw new CliException(ExitCodes.Failed, "BACKUP_DAMAGED",
                $"El punto «{id}» no tiene una copia sana en ningún destino: no se restauró nada.", "tecnm backup list");

        using (src)
        {
            var error = PointRestorer.RunAndRecord(src, new DockerRestoreTarget(this, apiUp));
            if (error is not null) { Ui.Error(error); return false; }
        }
        Ui.Ok($"Punto {id} restaurado: base de datos y documentos.");
        return true;
    }

    /// <summary>Los pasos de PointRestorer en los contenedores. Con la api detenida, sus documentos se tocan con un contenedor de un solo uso.</summary>
    private const string DocumentsRoot = "/data/documents";

    /// <summary>apiUp: si la api corría al empezar; con ella detenida, preparar también va a un contenedor de un solo uso.</summary>
    private sealed class DockerRestoreTarget(Deployment d, bool apiUp) : IRestoreTarget
    {
        public bool StageDocuments(Stream tar) => ProgressDisplay.Busy("Preparando los documentos…", () =>
            Shell.PipeIn("docker", d.Compose(ServiceCommand("api", apiUp, "sh", "-c", PointRestorer.DocumentsStageScript, "sh", DocumentsRoot)), tar)) == 0;

        public void StopApi() => Shell.Stream("docker", d.Compose("stop", "api"));

        public bool RestoreDatabase(Stream dump)
        {
            var ok = Shell.PipeIn("docker", d.Compose("exec", "-T", "db", "sh", "-c", RestoreScript), dump) == 0;
            if (ok) Ui.Ok("Base de datos restaurada.");
            return ok;
        }

        public int SwapDocuments() => ApiSh(PointRestorer.DocumentsSwapScript);
        public void DiscardStaged() => ApiSh(PointRestorer.DocumentsDiscardScript);
        public bool ApplySchema() => d.ApplyScripts();
        public void StartApi() => Shell.Stream("docker", d.Compose("start", "api"));

        // La api ya está detenida en estos pasos.
        private int ApiSh(string script) =>
            Shell.Stream("docker", d.Compose(ServiceCommand("api", false, "sh", "-c", script, "sh", DocumentsRoot)));
    }

    /// <summary>Respaldo del formato anterior (tecnm-db-*.dump y tecnm-docs-*.tar.gz en database/backups/).</summary>
    private bool RestoreLegacy(string stamp, bool apiUp)
    {
        if (!LegacyStamps().Contains(stamp))
            throw new CliException(ExitCodes.Usage, "BACKUP_NOT_FOUND", $"No existe el respaldo «{stamp}».", "tecnm backup list");
        if (!Backup("previo-a-restaurar", apiUp, force: true)) { Ui.Error("No se pudo sacar el respaldo de seguridad: no se restaura."); return false; }
        OperationScope.Token.ThrowIfCancellationRequested();

        Shell.Stream("docker", Compose("stop", "api"));
        int code;
        using (var dump = File.OpenRead(Path.Combine(BackupDir, BackupFiles.DbFile(stamp))))
            code = Shell.PipeIn("docker", Compose("exec", "-T", "db", "sh", "-c", RestoreScript), dump);
        if (code == 0) Ui.Ok("Base de datos restaurada.");
        // El respaldo puede ser de una versión anterior: se lleva al esquema que espera esta API antes de encenderla.
        var upgraded = code == 0 && ApplyScripts();
        Shell.Stream("docker", Compose("start", "api"));
        if (code != 0) { Ui.Error("La restauración falló; la transacción se revirtió y los datos siguen como estaban."); return false; }

        var docs = Path.Combine(BackupDir, BackupFiles.DocsFile(stamp));
        if (File.Exists(docs))
        {
            if (!WaitHealthy()) { Ui.Error("Los datos se restauraron, pero los documentos no: la API no respondió."); return false; }
            using var tar = File.OpenRead(docs);
            var docsCode = Shell.PipeIn("docker", Compose("exec", "-T", "api", "sh", "-c",
                "find /data/documents -mindepth 1 -delete && tar xzf - -C /data"), tar);
            if (docsCode != 0) { Ui.Error("Falló la restauración de documentos."); return false; }
            Ui.Ok("Documentos restaurados.");
        }
        if (!upgraded) Ui.Error("Los datos se restauraron, pero faltó actualizar su esquema: corrige el error de arriba y ejecuta tecnm update.");
        return upgraded;
    }

    private string BackupTaskName => BackupSchedule.TaskName(Root);

    public bool Sync()
    {
        Ui.Title("Sincronizar respaldo");
        Ready();
        return new BackupRunner(this, LoadBackupPlan()).RunSync(DateTimeOffset.Now) == ExitCodes.Ok;
    }

    public bool Verify(bool full = false)
    {
        Ui.Title("Verificar respaldo");
        Ready();
        return new BackupRunner(this, LoadBackupPlan()).RunVerify(full, DateTimeOffset.Now) == ExitCodes.Ok;
    }

    /// <summary>¿Está la tarea horaria de este clon (Programador de tareas en Windows, crontab en Linux)?</summary>
    public bool BackupScheduled() => BackupScheduleState() == CronState.Hourly;

    /// <summary>Nada, la tarea horaria o la diaria del formato anterior ("tecnm respaldar" a las 02:00).</summary>
    internal CronState BackupScheduleState()
    {
        if (OperatingSystem.IsWindows())
        {
            if (Shell.Capture("schtasks", ["/Query", "/TN", BackupTaskName]).Code == 0) return CronState.Hourly;
            return SharedTaskXml() is not null ? CronState.Legacy : CronState.None;
        }
        return BackupSchedule.CronStateOf(Shell.Capture("crontab", ["-l"]).Output, Root);
    }

    /// <summary>XML de la tarea con el nombre compartido de antes, solo si es de este clon (si es de otro, null: no se toca).</summary>
    private string? SharedTaskXml()
    {
        var (code, xml) = Shell.Capture("schtasks", ["/Query", "/TN", BackupSchedule.SharedTaskName, "/XML"]);
        return code == 0 && BackupSchedule.TaskIsFor(xml, Root) ? xml : null;
    }

    /// <summary>La tarea del formato anterior solo respalda a las 02:00: se cambia por la horaria (update la cambia sola).</summary>
    private void UpgradeLegacySchedule()
    {
        if (BackupScheduleState() != CronState.Legacy) return;
        try { ScheduleBackup(); }
        catch (CliException ex) { Ui.Warn($"{ex.Message} La tarea de respaldo es del formato anterior: ejecuta tecnm schedule-backup."); }
    }

    public bool ScheduleBackup()
    {
        Ui.Title("Programar respaldo (la tarea despierta cada hora)");
        var exe = PublishedExe();
        if (OperatingSystem.IsWindows())
        {
            if (!CreateTask(BackupTaskName, BackupSchedule.WindowsTaskXml(exe, Root, DateTime.Today))) return false;
            // La de nombre compartido (formato anterior) se borra solo si apunta a este clon.
            if (SharedTaskXml() is not null && Shell.Capture("schtasks", ["/Delete", "/F", "/TN", BackupSchedule.SharedTaskName]).Code != 0)
                Ui.Warn($"No se pudo borrar la tarea anterior '{BackupSchedule.SharedTaskName}': bórrala en el Programador de tareas.");
            Ui.Ok($"Tarea '{BackupTaskName}' creada: cada hora, también en batería y, si el equipo estaba apagado, al volver.");
            return true;
        }

        if (!WriteCrontab(c => BackupSchedule.Crontab(c, exe, Root, Path.Combine(BackupDir, "respaldo.log")))) return false;
        Ui.Ok("Respaldo programado agregado al crontab de este usuario (cada hora).");
        return true;
    }

    // ---------------------------------------------------------- administradores (LoginControl)

    /// <summary>Correos que entran como ADMIN y dominios permitidos, tal como están en .env.prod.</summary>
    public (string[] Admins, string[] Domains) ShowAccess()
    {
        Ui.Title("Administradores (entran por LoginControl)");
        var env = Env;
        var admins = ProdEnv.SplitList(env.GetValueOrDefault("ADMIN_EMAILS"));
        var domains = ProdEnv.SplitList(env.GetValueOrDefault("ALLOWED_EMAIL_DOMAINS"));
        Ui.Info($"ADMIN_EMAILS:          {(admins.Length == 0 ? "(vacío)" : string.Join(", ", admins))}");
        Ui.Info($"ALLOWED_EMAIL_DOMAINS: {(domains.Length == 0 ? "(vacío)" : string.Join(", ", domains))}");
        foreach (var problem in ProdEnv.AccessProblems(env).Concat(ProdEnv.CentralLoginProblems(env))) Ui.Warn(problem);
        Ui.Info("Quien tenga un correo de la lista entra como ADMIN en su próximo login por LoginControl; los demás, como USUARIO_GENERAL. Si LoginControl falta o no responde, entra el administrador local (tecnm admin password).");
        return (admins, domains);
    }

    /// <summary>Cambia la lista de ADMIN y/o de dominios en .env.prod (validada) y recrea la API si ya está instalada.</summary>
    public bool SetAccess(string? adminEmails, string? domains)
    {
        Ui.Title("Administradores y dominios");
        RequireInstalled();
        var text = File.ReadAllText(EnvFile);
        if (adminEmails is not null) text = ProdEnv.Set(text, "ADMIN_EMAILS", string.Join(',', ProdEnv.SplitList(adminEmails)));
        if (domains is not null) text = ProdEnv.Set(text, "ALLOWED_EMAIL_DOMAINS", string.Join(',', ProdEnv.SplitList(domains)));
        var problems = ProdEnv.AccessProblems(ProdEnv.Parse(text));
        if (problems.Count > 0) throw CliException.Usage(string.Join(" ", problems), null);
        Certificates.WriteSecret(EnvFile, text);
        Ui.Ok("database/.env.prod actualizado. Se aplica en el próximo login de cada persona (el rol se recalcula en cada entrada).");
        if (Shell.Capture("docker", Compose("up", "-d", "api")).Code != 0) Ui.Warn("No se pudo recrear la API: reinícala con tecnm restart.");
        return true;
    }

    // ------------------------------------------------------------ certificado

    public CertificateInfo? CertificateStatus()
    {
        Ui.Title("Certificado HTTPS");
        var cert = Certificates.ReadServer(CertDir);
        if (cert is null) { Ui.Warn("No hay certificado en database/certs/."); return null; }
        var info = new CertificateInfo(
            cert.GetNameInfo(System.Security.Cryptography.X509Certificates.X509NameType.SimpleName, false),
            cert.NotAfter.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), (cert.NotAfter - DateTime.Now).Days);
        Ui.Info($"Emitido para: {info.Subject}");
        Ui.Info($"Vence: {info.NotAfter} ({info.DaysLeft} días)");
        if (info.DaysLeft < 30) Ui.Warn("Vence en menos de 30 días: regenéralo (tecnm cert renew --yes).");
        return info;
    }

    /// <summary>Regenera el certificado del servidor con la misma CA (los equipos no reinstalan nada) y reinicia web.</summary>
    public bool RenewCertificate()
    {
        RequireInstalled();
        Certificates.Issue(CertDir, Host, DateTimeOffset.Now);
        Ui.Ok($"Certificado emitido para {Host}.");
        return Shell.Stream("docker", Compose("restart", "web")) == 0;
    }

    /// <summary>Agrega la CA propia a las autoridades de confianza del usuario (Windows). En otros sistemas, las instrucciones.</summary>
    public bool TrustCertificate()
    {
        Ui.Title("Confiar en la CA en este equipo");
        var ca = Path.Combine(CertDir, Certificates.CaCert);
        if (!File.Exists(ca))
            throw new CliException(ExitCodes.NotReady, "NO_CERTIFICATE", "No hay CA todavía.", "tecnm install");
        if (!OperatingSystem.IsWindows()) { CertificateHelp(); return true; }

        using var cert = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificateFromFile(ca);
        using var store = new System.Security.Cryptography.X509Certificates.X509Store(
            System.Security.Cryptography.X509Certificates.StoreName.Root, System.Security.Cryptography.X509Certificates.StoreLocation.CurrentUser);
        store.Open(System.Security.Cryptography.X509Certificates.OpenFlags.ReadWrite);
        if (store.Certificates.Find(System.Security.Cryptography.X509Certificates.X509FindType.FindByThumbprint, cert.Thumbprint, false).Count > 0)
        {
            Ui.Ok("Este equipo ya confiaba en la CA.");
            return true;
        }
        Ui.Info("Windows va a pedir confirmación: acepta para que el navegador deje de avisar.");
        store.Add(cert);
        Ui.Ok($"CA «{cert.GetNameInfo(System.Security.Cryptography.X509Certificates.X509NameType.SimpleName, false)}» agregada. Cierra y abre el navegador.");
        return true;
    }

    public void CertificateHelp()
    {
        Ui.Title("Instalar el certificado raíz en los equipos");
        Ui.Info($"Archivo: {Path.Combine(CertDir, Certificates.CaCert)}  (cópialo a cada equipo; NO copies ca.key)");
        Ui.Info("  Windows: doble clic > Instalar certificado > Equipo local > \"Entidades de certificación raíz de confianza\".");
        Ui.Info("  Android: Ajustes > Seguridad > Cifrado y credenciales > Instalar certificado > Certificado de CA.");
        Ui.Info("  iPhone: abrir el archivo > Ajustes > Perfil descargado > Instalar; luego General > Información >");
        Ui.Info("           Ajustes de confianza de certificados > activar \"TecNM Inventario CA\".");
    }

    public void CustomCertificateHelp()
    {
        Ui.Title("Usar un certificado entregado por sistemas");
        Ui.Info("Copia en database/certs/ el certificado como server.crt (con la cadena intermedia) y la llave como server.key,");
        Ui.Info("borra ca.crt y ca.key, y reinicia (tecnm restart). La validación pasará a usar los certificados del sistema.");
    }
}

/// <summary>Destino: principal, segundo (o ambos) o formato-anterior. Estado: ok o dañado.</summary>
internal sealed record BackupInfo(string Stamp, long Bytes, bool HasDocuments, string Destino, string Estado);

internal sealed record ContainerInfo(string Service, string State, string Health, string Status);

internal sealed record CertificateInfo(string Subject, string NotAfter, int DaysLeft);

internal sealed record StatusInfo(bool Installed, bool DockerAvailable, bool Healthy, string WebUrl, string HealthUrl,
    IReadOnlyList<ContainerInfo> Containers, int? CertificateDaysLeft, string? LastBackup, bool AiEnabled, bool AiHealthy, bool BackupScheduled,
    IReadOnlyList<ServiceInfo> Services, IReadOnlyList<string>? BackupWarnings = null, BackupLine? PlanBackup = null, BackupLine? ContinuousBackup = null, bool AiMissingKey = false);

/// <summary>Un respaldo en el estado: cada cuánto corre y cuándo le toca o cuándo corrió. Aviso: pide atención.</summary>
internal sealed record BackupLine(bool Activo, bool Aviso, string Texto);
