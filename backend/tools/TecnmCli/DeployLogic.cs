using System.Globalization;
using System.Net;
using System.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;

namespace TecnmCli;

/// <summary>Orden de los scripts SQL de producción, leído de scripts/README.md.</summary>
internal static class SqlScripts
{
    private static readonly Regex ScriptPath = new(@"-f\s+(\S+\.sql)", RegexOptions.Compiled);

    /// <summary>
    /// Rutas relativas a la raíz del repo, en el orden del README. Se omiten los
    /// marcados como "OPCIONAL"/"solo desarrollo" y los que piden variables (-v).
    /// </summary>
    public static IReadOnlyList<string> ProductionOrder(string readme)
    {
        var result = new List<string>();
        foreach (var raw in readme.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith("psql", StringComparison.Ordinal)) continue;
            if (line.Contains("OPCIONAL", StringComparison.OrdinalIgnoreCase)
                || line.Contains("solo desarrollo", StringComparison.OrdinalIgnoreCase)
                || line.Contains(" -v ", StringComparison.Ordinal))
                continue;

            var match = ScriptPath.Match(line);
            if (!match.Success) continue;
            var path = match.Groups[1].Value;
            result.Add(path.StartsWith("../", StringComparison.Ordinal) ? path[3..] : $"scripts/{path}");
        }
        return result;
    }
}

/// <summary>Nombres y retención de respaldos (un par base de datos + documentos por fecha).</summary>
internal static class BackupFiles
{
    public const int Keep = 14;
    public const string DbPrefix = "tecnm-db-";
    public const string DocsPrefix = "tecnm-docs-";
    public const string DbExtension = ".dump";
    public const string DocsExtension = ".tar.gz";
    private const string StampFormat = "yyyyMMdd-HHmmss";

    public static string Stamp(DateTime now) => now.ToString(StampFormat, CultureInfo.InvariantCulture);
    public static string DbFile(string stamp) => DbPrefix + stamp + DbExtension;
    public static string DocsFile(string stamp) => DocsPrefix + stamp + DocsExtension;

    /// <summary>Fechas de respaldo con base de datos presente, de la más nueva a la más vieja.</summary>
    public static IReadOnlyList<string> Stamps(IEnumerable<string> fileNames) => fileNames
        .Where(f => f.StartsWith(DbPrefix, StringComparison.Ordinal) && f.EndsWith(DbExtension, StringComparison.Ordinal))
        .Select(f => f[DbPrefix.Length..^DbExtension.Length])
        .Where(s => DateTime.TryParseExact(s, StampFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        .OrderByDescending(s => s, StringComparer.Ordinal)
        .ToList();

    /// <summary>Archivos que sobran al conservar solo los <see cref="Keep"/> respaldos más nuevos (y <paramref name="protect"/>, el que se va a restaurar).</summary>
    public static IReadOnlyList<string> ToDelete(IEnumerable<string> fileNames, string? protect = null)
    {
        var names = fileNames.ToList();
        var old = Stamps(names).Skip(Keep).Where(s => s != protect).ToHashSet();
        return names.Where(f => old.Any(s => f == DbFile(s) || f == DocsFile(s))).ToList();
    }
}

internal enum CronState { None, Legacy, Hourly }

/// <summary>Respaldo programado: la tarea horaria (Windows y crontab) y el aviso de que no ha corrido.</summary>
internal static class BackupSchedule
{
    /// <summary>Más de un día y un margen sin respaldo nuevo: la tarea programada no está corriendo.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(26);

    public static bool IsStale(string? lastStamp, DateTime now) =>
        lastStamp is null
        || !DateTime.TryParseExact(lastStamp, "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var last)
        || now - last > MaxAge;

    /// <summary>
    /// Tarea del Programador de tareas. "schtasks /SC DAILY" deja activas "solo con corriente" y sin recuperar la hora
    /// perdida, así que en una laptop en batería o suspendida a las 02:00 nunca corría (resultado 0x800710E0).
    /// Aquí: corre en batería y, si a las 02:00 estaba apagada o suspendida, corre en cuanto vuelve (StartWhenAvailable).
    /// Usa la sesión del usuario (InteractiveToken) porque Docker Desktop vive en esa sesión.
    /// </summary>
    public static string WindowsTaskXml(string exe, string root, DateTime today) => TaskXml(exe, "backup run --scheduled", "PT1H", root, today);

    /// <summary>
    /// La del respaldo continuo corre por conhost --headless para no abrir una ventana en la sesión a cada rato. Eso pierde el
    /// código de salida: el resultado queda en continuo/estado.json, que es de donde salen los avisos.
    /// </summary>
    public static string WindowsContinuousTaskXml(string exe, string root, DateTime today, int minutes) =>
        TaskXml("conhost.exe", $"--headless \"{exe}\" backup continuo run --scheduled", $"PT{minutes}M", root, today);

    private static string TaskXml(string command, string arguments, string every, string root, DateTime today) => $"""
        <?xml version="1.0" encoding="UTF-16"?>
        <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
          <RegistrationInfo><Description>Respaldo de TecNM Inventario ({SecurityElement.Escape(arguments)}).</Description></RegistrationInfo>
          <Triggers>
            <CalendarTrigger>
              <StartBoundary>{today:yyyy-MM-dd}T00:00:00</StartBoundary>
              <Enabled>true</Enabled>
              <Repetition><Interval>{every}</Interval><Duration>P1D</Duration></Repetition>
              <ScheduleByDay><DaysInterval>1</DaysInterval></ScheduleByDay>
            </CalendarTrigger>
          </Triggers>
          <Principals><Principal id="Author"><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>
          <Settings>
            <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
            <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
            <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
            <StartWhenAvailable>true</StartWhenAvailable>
            <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
            <IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings>
            <AllowStartOnDemand>true</AllowStartOnDemand>
            <Enabled>true</Enabled>
            <ExecutionTimeLimit>PT4H</ExecutionTimeLimit>
            <RestartOnFailure><Interval>PT15M</Interval><Count>3</Count></RestartOnFailure>
          </Settings>
          <Actions Context="Author">
            <Exec>
              <Command>{SecurityElement.Escape(command)}</Command>
              <Arguments>{SecurityElement.Escape(arguments)}</Arguments>
              <WorkingDirectory>{SecurityElement.Escape(root)}</WorkingDirectory>
            </Exec>
          </Actions>
        </Task>
        """;

    /// <summary>
    /// Crontab nuevo: quita de ESTE clon (TECNM_ROOT=raíz) la línea diaria de antes (" respaldar") y la horaria si ya
    /// estaba, y agrega la horaria con prioridad baja. Las líneas de otros clones no se tocan.
    /// Rutas entre comillas simples y % escapado: en crontab un % sin escapar corta el comando.
    /// </summary>
    public static string Crontab(string current, string exe, string root, string log)
    {
        var keep = current.StartsWith("no crontab", StringComparison.OrdinalIgnoreCase) ? [] : current.Split('\n')
            .Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0 && LineState(l, root) == CronState.None);
        return string.Concat(keep.Select(l => l + "\n"))
            + $"0 * * * * TECNM_ROOT={CronQuote(root)} nice -n 19 $(command -v ionice >/dev/null && echo ionice -c3) {CronQuote(exe)} backup run --scheduled >> {CronQuote(log)} 2>&1\n";
    }

    /// <summary>Crontab con la línea del respaldo continuo de ESTE clon; exe null: sin ella. El resto no se toca.</summary>
    public static string ContinuousCrontab(string current, string? exe, string root, string log, int minutes)
    {
        var keep = current.StartsWith("no crontab", StringComparison.OrdinalIgnoreCase) ? [] : current.Split('\n')
            .Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0 && !HasContinuousCron(l, root));
        return string.Concat(keep.Select(l => l + "\n")) + (exe is null ? ""
            : $"{(minutes == 60 ? "0" : $"*/{minutes}")} * * * * TECNM_ROOT={CronQuote(root)} nice -n 19 {CronQuote(exe)} backup continuo run --scheduled >> {CronQuote(log)} 2>&1\n");
    }

    public static bool HasContinuousCron(string crontab, string root) => crontab.Split('\n')
        .Any(l => l.Contains($"TECNM_ROOT={CronQuote(root)} ", StringComparison.Ordinal) && l.Contains(" backup continuo run --scheduled", StringComparison.Ordinal));

    public static string ContinuousTaskName(string root) => TaskName(root).Replace(SharedTaskName, "TecNM Inventario continuo", StringComparison.Ordinal);

    /// <summary>Nombre del formato anterior, compartido por todos los clones del equipo.</summary>
    public const string SharedTaskName = "TecNM Inventario respaldo";

    /// <summary>
    /// Una tarea por clon: "TecNM Inventario respaldo (carpeta abc123)". El hash corto de la ruta completa distingue dos
    /// clones con el mismo nombre de carpeta; la misma carpeta da siempre el mismo nombre.
    /// </summary>
    public static string TaskName(string root)
    {
        var full = NormalizeDir(root);
        var hash = Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(full.ToLowerInvariant())))[..6];
        return $"{SharedTaskName} ({full[(full.LastIndexOf('\\') + 1)..]} {hash})";
    }

    /// <summary>
    /// ¿La tarea (XML de schtasks /Query /XML) es de este clon? Sí si su WorkingDirectory es la raíz; en el formato más
    /// viejo, sin WorkingDirectory, si el exe está dentro de la raíz. Ante la duda, no: nunca se borra la de otro clon.
    /// </summary>
    public static bool TaskIsFor(string taskXml, string root)
    {
        System.Xml.Linq.XDocument doc;
        try { doc = System.Xml.Linq.XDocument.Parse(taskXml.Trim()); }
        catch (System.Xml.XmlException) { return false; }
        string? Value(string name) => doc.Descendants().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim().Trim('"');
        var mine = NormalizeDir(root);
        if (Value("WorkingDirectory") is { Length: > 0 } wd) return string.Equals(NormalizeDir(wd), mine, StringComparison.OrdinalIgnoreCase);
        return Value("Command") is { Length: > 0 } cmd
            && NormalizeDir(cmd).StartsWith(mine + '\\', StringComparison.OrdinalIgnoreCase);
    }

    // Solo Windows (Programador de tareas): se compara como texto, sin depender del sistema donde corren las pruebas.
    private static string NormalizeDir(string path) => path.Trim().Replace('/', '\\').TrimEnd('\\');

    /// <summary>Qué tiene el crontab para este clon: nada, la línea horaria o la diaria del formato anterior.</summary>
    public static CronState CronStateOf(string crontab, string root) =>
        crontab.Split('\n').Select(l => LineState(l, root)).DefaultIfEmpty(CronState.None).Max();

    private static CronState LineState(string line, string root) =>
        line.Contains($"TECNM_ROOT={CronQuote(root)} ", StringComparison.Ordinal) && line.Contains(" backup run --scheduled", StringComparison.Ordinal) ? CronState.Hourly
        : line.Contains($"TECNM_ROOT=\"{root}\" ", StringComparison.Ordinal) && line.Contains(" respaldar", StringComparison.Ordinal) ? CronState.Legacy
        : CronState.None;

    private static string CronQuote(string s) => "'" + s.Replace("'", @"'\''").Replace("%", @"\%") + "'";
}

/// <summary>database/.env.prod: generación con secretos aleatorios y validación.</summary>
internal static class ProdEnv
{
    public const int MinDbPassword = 24;
    public const int MinJwtSecret = 64;

    /// <summary>Los dos dominios institucionales que acepta LoginControl; se cambian con tecnm admin --domains.</summary>
    public const string DefaultDomains = "itsmva.edu.mx,monclova.tecnm.mx";

    public static string Generate(string publicHost, string adminEmails = "", string domains = DefaultDomains) => string.Join('\n',
        "# Generado por tecnm. No se versiona ni se comparte.",
        $"PUBLIC_HOST={publicHost}",
        // Quién entra como ADMIN y con qué dominios de correo (listas separadas por comas); se entra solo por LoginControl.
        $"ADMIN_EMAILS={adminEmails}",
        $"ALLOWED_EMAIL_DOMAINS={domains}",
        $"WEB_PORT={PortRules.DefaultWeb}",
        $"API_PORT={PortRules.DefaultApi}",
        "DB_PORT=",
        "POSTGRES_USER=tecnm_prod",
        "POSTGRES_DB=tecnm_inventario",
        $"POSTGRES_PASSWORD={Secret(32)}",
        $"JWT_SECRET={Secret(64)}",
        "");

    // Base64 URL: sin ';', comillas ni '=' que rompan la cadena de conexión o el .env.
    public static string Secret(int bytes) =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(bytes)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static Dictionary<string, string> Parse(string text) => text
        .Split('\n')
        .Select(l => l.Trim())
        .Where(l => l.Length > 0 && !l.StartsWith('#') && l.Contains('='))
        .Select(l => (Key: l[..l.IndexOf('=')].Trim(), Value: Unquote(l[(l.IndexOf('=') + 1)..].Trim())))
        .GroupBy(p => p.Key)
        .ToDictionary(g => g.Key, g => g.Last().Value);

    // Sin comillas simples, docker compose toma $x como variable y corta en " #".
    private static string Quote(string value) => value.IndexOfAny(['$', '#', '"', '\\', ' ']) < 0 ? value : $"'{value}'";

    private static string Unquote(string value) => value.Length >= 2 && value[0] == '\'' && value[^1] == '\'' ? value[1..^1] : value;

    /// <summary>Cambia (o agrega al final) una variable conservando el resto del archivo y sus comentarios.</summary>
    public static string Set(string text, string key, string value)
    {
        if (value.Contains('\'') || value.Contains('\n') || value.Contains('\r'))
            throw CliException.Usage($"{key} no puede llevar comillas simples ni saltos de línea.");
        value = Quote(value);
        var lines = text.Split('\n').ToList();
        var i = lines.FindIndex(l => l.TrimStart().StartsWith(key + "=", StringComparison.Ordinal));
        if (i >= 0) lines[i] = $"{key}={value}";
        else
        {
            if (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
            lines.Add($"{key}={value}");
            lines.Add("");
        }
        return string.Join('\n', lines);
    }

    public static string[] SplitList(string? value) => (value ?? "")
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(v => v.ToLowerInvariant()).Distinct().ToArray();

    /// <summary>Acceso por LoginControl: al menos un ADMIN y todos con correo de un dominio permitido. Vacío = válido.</summary>
    public static IReadOnlyList<string> AccessProblems(IReadOnlyDictionary<string, string> env)
    {
        var domains = SplitList(env.GetValueOrDefault("ALLOWED_EMAIL_DOMAINS"));
        var admins = SplitList(env.GetValueOrDefault("ADMIN_EMAILS"));
        var problems = new List<string>();
        if (domains.Length == 0) problems.Add("Falta ALLOWED_EMAIL_DOMAINS (dominios de correo institucional, separados por comas).");
        problems.AddRange(domains.Where(d => !System.Text.RegularExpressions.Regex.IsMatch(d, @"^[a-z0-9]([a-z0-9.-]*[a-z0-9])?$"))
            .Select(d => $"Dominio no válido: {d} (sin @)."));
        if (admins.Length == 0) problems.Add("Falta ADMIN_EMAILS (al menos un correo de administrador).");
        problems.AddRange(admins.Where(a => !System.Text.RegularExpressions.Regex.IsMatch(a, @"^[^@\s]+@[^@\s]+$")
                || (domains.Length > 0 && !domains.Contains(a[(a.IndexOf('@') + 1)..])))
            .Select(a => $"El correo {a} no es válido o no pertenece a un dominio permitido."));
        return problems;
    }

    /// <summary>Ya se capturó algún dato de LoginControl: desde ahí el acceso tiene que quedar completo.</summary>
    public static bool CentralStarted(IReadOnlyDictionary<string, string> env) =>
        new[] { "LOGINCONTROL_BASE_URL", "LOGINCONTROL_MODULE_ID", "LOGINCONTROL_API_KEY" }.Any(k => !string.IsNullOrWhiteSpace(env.GetValueOrDefault(k)));

    /// <summary>Conexión con LoginControl, el único acceso (mismas reglas que SecurityStartupValidator de la API). Vacío = válido.</summary>
    public static IReadOnlyList<string> CentralLoginProblems(IReadOnlyDictionary<string, string> env)
    {
        var problems = new[] { "LOGINCONTROL_BASE_URL", "LOGINCONTROL_MODULE_ID", "LOGINCONTROL_API_KEY" }
            .Where(k => string.IsNullOrWhiteSpace(env.GetValueOrDefault(k))).Select(k => $"Falta {k}.").ToList();
        var url = env.GetValueOrDefault("LOGINCONTROL_BASE_URL");
        if (string.IsNullOrWhiteSpace(url)) return problems;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            problems.Add("LOGINCONTROL_BASE_URL debe ser una URL https completa.");
        else if (uri.IsLoopback)
            problems.Add("LOGINCONTROL_BASE_URL no puede ser localhost: dentro del contenedor de la API apunta a sí mismo.");
        return problems;
    }

    /// <summary>Problemas que impiden instalar o actualizar (vacío = válido). Nunca incluye los valores.</summary>
    public static IReadOnlyList<string> Problems(IReadOnlyDictionary<string, string> env)
    {
        var problems = new List<string>();
        foreach (var key in new[] { "PUBLIC_HOST", "POSTGRES_USER", "POSTGRES_DB", "POSTGRES_PASSWORD", "JWT_SECRET" })
            if (!env.TryGetValue(key, out var v) || string.IsNullOrWhiteSpace(v))
                problems.Add($"Falta {key}.");
        if (env.TryGetValue("POSTGRES_PASSWORD", out var pw) && pw.Length is > 0 and < MinDbPassword)
            problems.Add($"POSTGRES_PASSWORD es débil: mínimo {MinDbPassword} caracteres.");
        problems.AddRange(PortRules.Problems(PortRules.Read(env)));
        if (env.TryGetValue("JWT_SECRET", out var jwt) && jwt.Length is > 0 and < MinJwtSecret)
            problems.Add($"JWT_SECRET es débil: mínimo {MinJwtSecret} caracteres.");
        return problems;
    }
}

/// <summary>CA propia y certificado del servidor (sin librerías: System.Security.Cryptography).</summary>
internal static class Certificates
{
    public const string CaCert = "ca.crt";
    public const string CaKey = "ca.key";
    public const string ServerCert = "server.crt";
    public const string ServerKey = "server.key";

    // 825 días: el máximo que aceptan Apple/Chrome para certificados de servidor.
    public const int ServerDays = 825;

    /// <summary>Crea la CA si no existe y emite el certificado del servidor para el host (IP o nombre) y localhost.</summary>
    public static void Issue(string dir, string publicHost, DateTimeOffset now)
    {
        Directory.CreateDirectory(dir);
        using var ca = LoadOrCreateCa(dir, now);

        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={publicHost}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(ca, true, false));

        var san = new SubjectAlternativeNameBuilder();
        if (IPAddress.TryParse(publicHost, out var ip)) san.AddIpAddress(ip); else san.AddDnsName(publicHost);
        if (publicHost != "localhost") san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());

        using var server = request.Create(ca, now.AddDays(-1), now.AddDays(ServerDays), RandomNumberGenerator.GetBytes(16));
        // nginx recibe la cadena completa: servidor + CA.
        WriteSecret(Path.Combine(dir, ServerKey), key.ExportPkcs8PrivateKeyPem());
        File.WriteAllText(Path.Combine(dir, ServerCert), server.ExportCertificatePem() + "\n" + ca.ExportCertificatePem() + "\n");
    }

    private static X509Certificate2 LoadOrCreateCa(string dir, DateTimeOffset now)
    {
        var certPath = Path.Combine(dir, CaCert);
        var keyPath = Path.Combine(dir, CaKey);
        if (File.Exists(certPath) && File.Exists(keyPath))
            return X509Certificate2.CreateFromPemFile(certPath, keyPath);

        using var key = RSA.Create(3072);
        var request = new CertificateRequest("CN=TecNM Inventario CA, O=TecNM", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        using var ca = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(10));
        WriteSecret(keyPath, key.ExportPkcs8PrivateKeyPem());
        File.WriteAllText(certPath, ca.ExportCertificatePem() + "\n");
        return X509Certificate2.CreateFromPemFile(certPath, keyPath);
    }

    /// <summary>Primer certificado (el del servidor) del archivo PEM, o null.</summary>
    public static X509Certificate2? ReadServer(string dir)
    {
        var path = Path.Combine(dir, ServerCert);
        return File.Exists(path) ? X509Certificate2.CreateFromPem(File.ReadAllText(path)) : null;
    }

    /// <summary>Valida la cadena contra la CA propia (si existe ca.crt) o contra los certificados del sistema.</summary>
    public static bool IsTrusted(X509Certificate2 certificate, string dir)
    {
        var caPath = Path.Combine(dir, CaCert);
        using var chain = new X509Chain();
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        if (File.Exists(caPath))
        {
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(X509Certificate2.CreateFromPem(File.ReadAllText(caPath)));
        }
        return chain.Build(certificate);
    }

    /// <summary>Archivo legible solo por el dueño en Linux (en Windows hereda los permisos de la carpeta).</summary>
    public static void WriteSecret(string path, string content)
    {
        File.WriteAllText(path, content);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
}

/// <summary>Asistente IA: OmniRoute (servicio "omniroute", perfil "ia") delante de proveedores externos.</summary>
internal static class AiGateway
{
    public const string Profile = "ia";
    public const string Service = "omniroute";
    /// <summary>Panel y API publicados solo en 127.0.0.1 del servidor (docker-compose.prod.yml).</summary>
    public const string LocalUrl = "http://127.0.0.1:20128";
    public const string DefaultModel = "tecnm-asistente";

    /// <summary>Combo recomendado por F0 (odd/tasks/ia-omniroute.md): mejor calidad primero, el resto de respaldo.</summary>
    public static readonly string[] DefaultComboModels =
        ["nvidia/nvidia/nemotron-3.5-super-vl-120b-a12b", "gemini/gemini-3.1-flash-lite", "nvidia/nvidia/nemotron-3.5-lightning-30b-a3b"];

    /// <summary>Modelos recomendados de un proveedor (vacío si no es uno de los que probó F0).</summary>
    public static string[] DefaultModelsFor(string provider) =>
        DefaultComboModels.Where(m => m.StartsWith(provider + "/", StringComparison.Ordinal)).ToArray();

    private static readonly (string Key, int Bytes)[] Secrets =
        [("OMNIROUTE_PASSWORD", 32), ("OMNIROUTE_JWT_SECRET", 64), ("OMNIROUTE_API_KEY_SECRET", 64)];

    /// <summary>¿.env.prod tiene encendido el perfil de IA?</summary>
    public static bool Enabled(IReadOnlyDictionary<string, string> env) =>
        env.TryGetValue("COMPOSE_PROFILES", out var p) && p.Split(',').Select(s => s.Trim()).Contains(Profile);

    /// <summary>Agrega los secretos de OmniRoute que falten; nunca cambia uno existente (cifran lo guardado en su volumen).</summary>
    public static string WithSecrets(string envText)
    {
        var env = ProdEnv.Parse(envText);
        foreach (var (key, bytes) in Secrets)
            if (string.IsNullOrEmpty(env.GetValueOrDefault(key))) envText = ProdEnv.Set(envText, key, ProdEnv.Secret(bytes));
        return envText;
    }
}
