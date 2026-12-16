using System.Security.Cryptography.X509Certificates;
using TecnmCli;

namespace TecnmInventario.Api.Tests;

/// <summary>Lógica pura del CLI tecnm: orden de scripts, retención, .env.prod y certificados.</summary>
public class CliDeployLogicTests
{
    private static string RepoFile(params string[] parts)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine([dir.FullName, .. parts]);
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException(string.Join('/', parts));
    }

    [Fact]
    public void Tarea_de_Windows_cada_hora()
    {
        var xml = System.Xml.Linq.XDocument.Parse(BackupSchedule.WindowsTaskXml(@"C:\Prog & Co\tecnm.exe", @"C:\repo", new DateTime(2026, 12, 14)));
        string Value(string name) => xml.Descendants().First(e => e.Name.LocalName == name).Value;
        Assert.Equal("false", Value("DisallowStartIfOnBatteries"));
        Assert.Equal("true", Value("StartWhenAvailable"));
        Assert.Equal(@"C:\Prog & Co\tecnm.exe", Value("Command"));
        Assert.Equal("backup run --scheduled", Value("Arguments"));
        Assert.Contains("PT1H", xml.ToString());
        Assert.Equal("PT4H", Value("ExecutionTimeLimit"));
        var rep = xml.Descendants().Single(e => e.Name.LocalName == "Repetition");
        Assert.Equal("PT1H", rep.Elements().Single(e => e.Name.LocalName == "Interval").Value);
        Assert.Equal("P1D", rep.Elements().Single(e => e.Name.LocalName == "Duration").Value);
    }

    [Fact]
    public void Tarea_de_Windows_tiene_nombre_por_clon()
    {
        var a = BackupSchedule.TaskName(@"C:\Users\ana\tecnm-inventario");
        Assert.StartsWith("TecNM Inventario respaldo (tecnm-inventario ", a);
        Assert.Equal(a, BackupSchedule.TaskName(@"c:\users\ana\tecnm-inventario\")); // misma carpeta, mismo nombre
        Assert.NotEqual(a, BackupSchedule.TaskName(@"D:\otro\tecnm-inventario")); // mismo nombre de carpeta, otro clon
        Assert.DoesNotContain(a, c => "\\/:*?\"<>|".Contains(c)); // caracteres que el Programador de tareas no acepta
    }

    [Fact]
    public void Tarea_vieja_solo_es_de_este_clon_si_apunta_a_su_carpeta()
    {
        const string Root = @"C:\repos\tecnm";
        var mine = BackupSchedule.WindowsTaskXml(@"C:\Program Files\tecnm\tecnm.exe", Root, new DateTime(2026, 12, 1));
        Assert.True(BackupSchedule.TaskIsFor(mine, Root));
        Assert.True(BackupSchedule.TaskIsFor(mine, @"c:\REPOS\tecnm\"));
        Assert.False(BackupSchedule.TaskIsFor(mine, @"C:\repos\tecnm-2"));
        Assert.False(BackupSchedule.TaskIsFor(BackupSchedule.WindowsTaskXml(@"C:\x\tecnm.exe", @"D:\otro", DateTime.Today), Root));
        // Formato más viejo (schtasks /TR): sin WorkingDirectory, solo el exe; es mío si el exe está dentro de mi carpeta.
        static string Old(string exe) => $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task"><Actions><Exec><Command>"{exe}"</Command><Arguments>respaldar</Arguments></Exec></Actions></Task>
            """;
        Assert.True(BackupSchedule.TaskIsFor(Old(@"C:\repos\tecnm\dist\tecnm.exe"), Root));
        Assert.False(BackupSchedule.TaskIsFor(Old(@"C:\Users\ana\bin\tecnm.exe"), Root)); // no se sabe: no se toca
        Assert.False(BackupSchedule.TaskIsFor(Old(@"C:\repos\tecnm-2\dist\tecnm.exe"), Root));
        Assert.False(BackupSchedule.TaskIsFor("no es xml", Root));
    }

    [Fact]
    public void Crontab_cambia_la_linea_vieja_por_la_horaria_solo_de_este_clon()
    {
        const string Root = "/srv/50%'s", Other = "/home/otro/tecnm";
        var current = "MAILTO=\"\"\n"
            + $"0 2 * * * TECNM_ROOT=\"{Root}\" \"/usr/local/bin/tecnm\" respaldar >> \"{Root}/database/backups/respaldo.log\" 2>&1\n"
            + $"0 2 * * * TECNM_ROOT=\"{Other}\" \"/usr/local/bin/tecnm\" respaldar >> \"{Other}/database/backups/respaldo.log\" 2>&1\n"
            + "5 3 * * * /usr/bin/otra-cosa\n";
        Assert.Equal(CronState.Legacy, BackupSchedule.CronStateOf(current, Root));
        Assert.Equal(CronState.None, BackupSchedule.CronStateOf("5 3 * * * /usr/bin/otra-cosa\n", Root));

        var text = BackupSchedule.Crontab(current, "/opt/te cnm/tecnm", Root, Root + "/database/backups/respaldo.log");
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.DoesNotContain(lines, l => l.Contains(" respaldar") && l.Contains(Root));
        Assert.Single(lines, l => l.Contains(" respaldar") && l.Contains(Other)); // el otro clon no se toca
        Assert.Contains("MAILTO=\"\"", lines);
        Assert.Contains("5 3 * * * /usr/bin/otra-cosa", lines);
        var line = Assert.Single(lines, l => l.Contains("backup run --scheduled"));
        Assert.StartsWith("0 * * * * ", line);
        // ionice es opcional: sin él la línea arranca igual (cron usa /bin/sh).
        Assert.Contains(@"TECNM_ROOT='/srv/50\%'\''s' nice -n 19 $(command -v ionice >/dev/null && echo ionice -c3) '/opt/te cnm/tecnm' backup run --scheduled", line);
        Assert.Contains(@">> '/srv/50\%'\''s/database/backups/respaldo.log' 2>&1", line);
        Assert.Equal(CronState.Hourly, BackupSchedule.CronStateOf(text, Root));
        Assert.Equal(CronState.Legacy, BackupSchedule.CronStateOf(text, Other));

        // Reinstalar no duplica la línea; la horaria de otro clon se conserva.
        var other = BackupSchedule.Crontab(text, "/t", Other, "/o.log");
        Assert.Equal(CronState.Hourly, BackupSchedule.CronStateOf(other, Root));
        Assert.Equal(CronState.Hourly, BackupSchedule.CronStateOf(other, Other));
        Assert.Equal(2, other.Split('\n').Count(l => l.Contains("backup run --scheduled")));
        Assert.Single(BackupSchedule.Crontab(text, "/opt/te cnm/tecnm", Root, "/x.log").Split('\n'), l => l.Contains("backup run --scheduled"));
        Assert.EndsWith("\n", BackupSchedule.Crontab("no crontab for tecnm\n", "/t", "/r", "/l"));
        Assert.DoesNotContain("no crontab", BackupSchedule.Crontab("no crontab for tecnm\n", "/t", "/r", "/l"));
    }

    [Fact]
    public void Respaldo_viejo_o_ausente_se_marca_como_atrasado()
    {
        var now = new DateTime(2026, 12, 14, 9, 0, 0);
        Assert.True(BackupSchedule.IsStale(null, now));
        Assert.True(BackupSchedule.IsStale("20261213-020000", now.AddHours(4)));
        Assert.False(BackupSchedule.IsStale("20261214-020000", now));
    }

    [Fact]
    public void Sandbox_env_genera_secretos_que_faltan_y_conserva_los_que_ya_hay()
    {
        var example = File.ReadAllText(RepoFile("database", ".env.example"));
        var fresh = ProdEnv.Parse(SandboxSetup.EnsureEnv(null, example));
        Assert.All(new[] { "POSTGRES_PASSWORD", "JWT_SECRET", "OMNIROUTE_PASSWORD" }, k => Assert.False(string.IsNullOrEmpty(fresh[k]), k));
        Assert.Equal("tecnm_dev", fresh["POSTGRES_USER"]);

        // Ya con contraseña: no se cambia (cifra el volumen de la base), solo se completa lo que falta.
        var again = ProdEnv.Parse(SandboxSetup.EnsureEnv("POSTGRES_PASSWORD=mia-no-se-toca\nNVIDIA_API_KEY=k\n", example));
        Assert.Equal("mia-no-se-toca", again["POSTGRES_PASSWORD"]);
        Assert.Equal("k", again["NVIDIA_API_KEY"]);
        Assert.False(string.IsNullOrEmpty(again["JWT_SECRET"]));
    }

    [Fact]
    public void Sandbox_usa_el_simulador_de_LoginControl_y_su_config_persiste()
    {
        var example = File.ReadAllText(RepoFile("database", ".env.example"));
        var text = SandboxSetup.EnsureEnv(null, example);
        var env = ProdEnv.Parse(text);
        Assert.True(Guid.TryParse(env["SANDBOX_MODULE_ID"], out _));
        Assert.False(string.IsNullOrEmpty(env["SANDBOX_DEV_API_KEY"]));
        Assert.Equal(text, SandboxSetup.EnsureEnv(text, example));

        var dev = SandboxSetup.LoginControlEnv(env);
        Assert.Equal("true", dev["Auth__LoginControl__DevStub"]);
        Assert.Equal(env["SANDBOX_MODULE_ID"], dev["Auth__LoginControl__ModuleId"]);
        Assert.Equal(SandboxSetup.AdminEmail, dev["Auth__AdminEmails__0"]);

        // Con un LoginControl de pruebas completo en .env se usa ese y se apaga el simulador.
        env["SANDBOX_LOGINCONTROL_BASE_URL"] = "https://login.ejemplo.test";
        env["SANDBOX_LOGINCONTROL_MODULE_ID"] = Guid.NewGuid().ToString();
        env["SANDBOX_LOGINCONTROL_API_KEY"] = "k";
        var real = SandboxSetup.LoginControlEnv(env);
        Assert.Equal("false", real["Auth__LoginControl__DevStub"]);
        Assert.Equal("https://login.ejemplo.test", real["Auth__LoginControl__BaseUrl"]);
    }

    [Fact]
    public void Acceso_exige_un_admin_de_un_dominio_permitido()
    {
        var ok = ProdEnv.Parse(ProdEnv.Generate("192.168.1.50", "Ana@Ejemplo.edu.mx, luis@ejemplo.edu.mx", "ejemplo.edu.mx"));
        Assert.Empty(ProdEnv.AccessProblems(ok));
        // Sin indicar nada quedan los dominios institucionales: solo falta el administrador.
        Assert.Contains("ADMIN_EMAILS", Assert.Single(ProdEnv.AccessProblems(ProdEnv.Parse(ProdEnv.Generate("h")))));
        Assert.NotEmpty(ProdEnv.AccessProblems(ProdEnv.Parse(ProdEnv.Generate("h", "ana@otro.com", "ejemplo.edu.mx"))));
    }

    [Theory]
    [InlineData("@paso 3 11 Equipos por compra", "  [ 3/11] Equipos por compra      ")]
    [InlineData("@listo 100000", "+100,000\n")]
    [InlineData("ERROR:  relation does not exist", null)]
    public void Avance_de_la_siembra(string line, string? expected) => Assert.Equal(expected, SandboxData.StepText(line));

    [Fact]
    public void Contrasena_de_Admin_solo_acepta_la_correcta()
    {
        var hash = AdminPassword.Hash("una-clave-larga");
        Assert.DoesNotContain("una-clave", hash);
        Assert.True(AdminPassword.Verify("una-clave-larga", hash));
        Assert.False(AdminPassword.Verify("otra-clave-larga", hash));
        Assert.False(AdminPassword.Verify("", null));
        Assert.False(AdminPassword.Verify("x", "no.es-un-hash"));
    }

    [Fact]
    public void Contrasena_local_la_entiende_la_API_y_update_solo_exige_el_acceso_si_LoginControl_ya_se_captura()
    {
        var hash = AdminPassword.Hash("una-clave-de-prueba");
        Assert.True(TecnmInventario.Api.Modules.Auth.LocalAdminAccess.VerifyPassword("una-clave-de-prueba", hash));
        Assert.False(TecnmInventario.Api.Modules.Auth.LocalAdminAccess.VerifyPassword("otra-clave-distinta", hash));
        Assert.NotNull(Deployment.LocalPasswordProblem("corta"));
        Assert.Null(Deployment.LocalPasswordProblem("una-clave-de-prueba"));

        Assert.False(ProdEnv.CentralStarted(ProdEnv.Parse(ProdEnv.Generate("h"))));
        Assert.True(ProdEnv.CentralStarted(new Dictionary<string, string> { ["LOGINCONTROL_API_KEY"] = "k" }));
    }

    [Fact]
    public void LoginControl_cuenta_como_conectado_solo_con_sus_tres_datos()
    {
        var env = new Dictionary<string, string> { ["LOGINCONTROL_BASE_URL"] = "https://login.test", ["LOGINCONTROL_API_KEY"] = "k" };
        Assert.False(Deployment.IsCentralConfigured(env));
        env["LOGINCONTROL_MODULE_ID"] = Guid.NewGuid().ToString();
        Assert.True(Deployment.IsCentralConfigured(env));
    }

    [Theory]
    [InlineData("localhost", true)]
    [InlineData("192.168.1.50", true)]
    [InlineData("inventario.tecnm.mx", true)]
    [InlineData("6010", false)]
    [InlineData("localhost:6010", false)]
    [InlineData("https://localhost", false)]
    public void Host_no_acepta_un_puerto(string host, bool valid) => Assert.Equal(valid, Deployment.HostPattern().IsMatch(host));

    [Fact]
    public void Conexion_con_LoginControl_exige_las_tres_variables_y_https_alcanzable()
    {
        Dictionary<string, string> With(string url) => new()
        {
            ["LOGINCONTROL_BASE_URL"] = url, ["LOGINCONTROL_MODULE_ID"] = "m", ["LOGINCONTROL_API_KEY"] = "k",
        };
        Assert.Empty(ProdEnv.CentralLoginProblems(With("https://login.ejemplo.mx")));
        Assert.Equal(3, ProdEnv.CentralLoginProblems(ProdEnv.Parse(ProdEnv.Generate("h"))).Count);
        Assert.Single(ProdEnv.CentralLoginProblems(With("http://login.ejemplo.mx")));
        Assert.Single(ProdEnv.CentralLoginProblems(With("https://localhost:7001")));
    }

    [Fact]
    public void El_respaldo_que_se_va_a_restaurar_no_se_borra_por_antiguo()
    {
        var files = Enumerable.Range(1, BackupFiles.Keep + 1).Select(d => BackupFiles.DbFile($"202612{d:00}-020000")).ToList();
        Assert.Equal([files[0]], BackupFiles.ToDelete(files));
        Assert.Empty(BackupFiles.ToDelete(files, protect: "20261201-020000"));
    }

    [Fact]
    public void Codigo_de_la_CLI_se_normaliza_y_hashea_como_la_API()
    {
        Assert.Equal(Deployment.HashCode("ABCD2345"), Deployment.HashCode(" abcd-2345 "));
        Assert.Equal(TecnmInventario.Api.Modules.Auth.AuthSessionIssuer.HashToken("ABCD2345"), Deployment.HashCode("abcd 2345"));
    }

    [Theory]
    [InlineData("nvidia", null)]
    [InlineData("nvapi-abc123", "parece una API key")]
    [InlineData("sk-abc123", "parece una API key")]
    [InlineData("0123456789abcdef0123456789abcdef", "parece una API key")]
    [InlineData("open ai", "Nombre no válido")]
    public void Proveedor_de_IA_distingue_una_clave_de_un_nombre(string provider, string? expected)
    {
        var problem = Deployment.ProviderProblem(provider);
        if (expected is null) { Assert.Null(problem); return; }
        Assert.Contains(expected, problem);
        Assert.DoesNotContain(provider, problem);
    }

    [Fact]
    public void Sandbox_pasa_la_clave_de_IA_solo_si_existe()
    {
        Assert.Empty(Sandbox.AiEnv(new Dictionary<string, string> { ["IA_API_KEY"] = "" }));
        var env = Sandbox.AiEnv(new Dictionary<string, string> { ["IA_API_KEY"] = "k", ["IA_MODEL"] = "m" });
        Assert.Equal("k", env["Ia__ApiKey"]);
        Assert.Equal("m", env["Ia__Model"]);
    }

    [Fact]
    public void Log_ocupado_del_sandbox_usa_otro_archivo()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        var path = Path.Combine(dir, "api.log");
        using (new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var log = Sandbox.OpenLog(path))
            Assert.NotEqual(path, ((FileStream)log.BaseStream).Name);
        Directory.Delete(dir, recursive: true);
    }

    [Fact]
    public void Detecta_un_servicio_que_escucha_solo_en_IPv6()
    {
        // Vite escucha en ::1 y no en 127.0.0.1: "tecnm status" lo marcaba apagado.
        System.Net.Sockets.TcpListener listener;
        try { listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.IPv6Loopback, 0); listener.Start(); }
        catch (System.Net.Sockets.SocketException) { return; } // equipo sin IPv6: nada que probar
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        // Lo que arreglaba el bug: un socket solo-IPv6 (::1) se detecta como "escuchando".
        // No se prueba el caso libre tras Stop(): en la suite paralela otro test puede tomar el puerto.
        Assert.True(PortRules.IsListening(port));
        listener.Stop();
    }

    [Fact]
    public void Imagen_de_la_API_guarda_los_documentos_en_el_volumen_con_el_nombre_real_de_la_seccion()
    {
        // FileStorage__LocalPath no lo lee nadie: la API caía a /app/storage (solo lectura) y no subía ningún archivo.
        var dockerfile = File.ReadAllText(RepoFile("backend", "Dockerfile"));
        var compose = File.ReadAllText(RepoFile("database", "docker-compose.prod.yml"));
        Assert.Equal("Storage", TecnmInventario.Api.Common.Storage.FileStorageOptions.SectionName);
        Assert.Contains("Storage__LocalPath=/data/documents", dockerfile);
        Assert.DoesNotContain("FileStorage__", dockerfile);
        Assert.Contains("documents:/data/documents", compose);
    }

    [Fact]
    public void Puertos_por_omision_y_validacion()
    {
        var env = ProdEnv.Parse(ProdEnv.Generate("192.168.1.50"));
        Assert.Equal(new PortSet(6010, 6011, null), PortRules.Read(env));
        // Un .env.prod anterior, sin WEB_PORT/API_PORT, sigue valiendo con los puertos de siempre.
        Assert.Equal(new PortSet(6010, 6011, null), PortRules.Read(new Dictionary<string, string>()));

        Assert.Empty(PortRules.Problems(new PortSet(7000, 7001, 5435)));
        Assert.NotEmpty(PortRules.Problems(new PortSet(6010, 6010, null)));   // repetidos
        Assert.NotEmpty(PortRules.Problems(new PortSet(80, 6011, null)));     // reservado
        Assert.NotEmpty(PortRules.Problems(new PortSet(6010, 70000, null)));  // fuera de rango
        Assert.NotEmpty(PortRules.Problems(new PortSet(6010, 6011, 20128)));  // panel de IA
    }

    [Fact]
    public void Compose_y_nginx_usan_las_variables_de_puerto_y_no_numeros_fijos()
    {
        var compose = File.ReadAllText(RepoFile("database", "docker-compose.prod.yml"));
        var nginx = File.ReadAllText(RepoFile("frontend", "nginx", "default.conf.template"));
        Assert.Contains("${WEB_PORT:-6010}:${WEB_PORT:-6010}", compose);
        Assert.Contains("listen ${API_PORT} ssl;", nginx);
        Assert.DoesNotContain("listen 6010", nginx);
        Assert.DoesNotContain("listen 6011", nginx);
        // La API se niega a arrancar sin esto fuera de Development.
        Assert.Contains("AllowedHosts:", compose);
    }

    [Fact]
    public void Orden_de_scripts_sale_del_README_sin_los_de_desarrollo()
    {
        var order = SqlScripts.ProductionOrder(File.ReadAllText(RepoFile("scripts", "README.md")));

        Assert.Equal("database.sql", order[0]);
        Assert.Equal("scripts/seed-database.sql", order[1]);
        Assert.Contains("scripts/deactivate-system-account.sql", order);
        Assert.DoesNotContain(order, s => s.Contains("seed-locations-demo") || s.Contains("seed-test-users"));
        Assert.All(order, s => Assert.True(File.Exists(RepoFile(s.Split('/'))), s));
        // Todo add-*.sql va a producción, salvo los marcados OBSOLETO en el README: una palabra como
        // "opcional" en el comentario lo dejaba fuera sin aviso.
        var readme = File.ReadAllText(RepoFile("scripts", "README.md"));
        var obsolete = readme.Split('\n').Where(l => l.Contains("OBSOLETO", StringComparison.Ordinal)).ToList();
        Assert.All(Directory.GetFiles(Path.GetDirectoryName(RepoFile("scripts", "README.md"))!, "add-*.sql")
                .Select(Path.GetFileName).Where(n => !obsolete.Any(l => l.Contains(n!, StringComparison.Ordinal))),
            n => Assert.Contains($"scripts/{n}", order));
    }

    [Fact]
    public void Orden_de_scripts_termina_con_el_rol_tecnico_y_solo_logincontrol_y_no_incluye_consultas_de_solo_lectura()
    {
        var order = SqlScripts.ProductionOrder(File.ReadAllText(RepoFile("scripts", "README.md"))).ToList();

        Assert.Equal(["scripts/add-tecnico-role.sql", "scripts/solo-logincontrol.sql"], order.TakeLast(2));
        Assert.True(order.IndexOf("scripts/add-assignments-permission.sql") is >= 0 and var i && i < order.IndexOf("scripts/add-tecnico-role.sql"));
        Assert.True(order.IndexOf("scripts/add-timeline-views-and-row-locks.sql") < order.IndexOf("scripts/solo-logincontrol.sql"));
        Assert.DoesNotContain(order, s => s.Contains("check-", StringComparison.Ordinal) || s.Contains("_pendiente", StringComparison.Ordinal));
    }

    // La guía de despliegue pedía un script ya eliminado (add-users-manage-permission.sql): con ON_ERROR_STOP la
    // instalación manual se detenía ahí. Ningún documento de instalación cita un script que no exista.
    [Theory]
    [InlineData("README.md")]
    [InlineData("AGENTS.md")]
    [InlineData("docs", "DESPLIEGUE.md")]
    [InlineData("scripts", "README.md")]
    public void Los_documentos_de_instalacion_no_citan_scripts_inexistentes(params string[] document)
    {
        // Desde la raíz del repo (backend/ también tiene un AGENTS.md).
        var root = Directory.GetParent(Path.GetDirectoryName(RepoFile("scripts", "README.md"))!)!.FullName;
        var text = File.ReadAllText(Path.Combine([root, .. document]));
        var cited = System.Text.RegularExpressions.Regex.Matches(text, @"(?<![\w/.-])(?:scripts/)?([a-z][a-z0-9_-]*\.sql)\b")
            .Select(m => m.Groups[1].Value).Where(n => n != "database.sql").Distinct().ToList();

        Assert.NotEmpty(cited);
        Assert.All(cited, n => Assert.True(File.Exists(RepoFile("scripts", n)), $"{string.Join('/', document)} cita {n}, que no existe en scripts/"));
    }

    [Fact]
    public void Retencion_conserva_los_14_mas_nuevos_con_sus_documentos()
    {
        var start = new DateTime(2026, 1, 1, 2, 0, 0);
        var names = Enumerable.Range(0, 16)
            .SelectMany(i => new[] { BackupFiles.DbFile(BackupFiles.Stamp(start.AddDays(i))), BackupFiles.DocsFile(BackupFiles.Stamp(start.AddDays(i))) })
            .Append("respaldo.log")
            .ToList();

        var delete = BackupFiles.ToDelete(names);

        Assert.Equal(4, delete.Count); // los 2 más viejos, base de datos y documentos
        Assert.All(delete, f => Assert.True(f.Contains("20260101") || f.Contains("20260102"), f));
        Assert.Equal(BackupFiles.Stamp(start.AddDays(15)), BackupFiles.Stamps(names)[0]);
    }

    [Fact]
    public void Env_generado_es_valido_y_los_problemas_no_muestran_valores()
    {
        var env = ProdEnv.Parse(ProdEnv.Generate("192.168.1.50"));
        Assert.Empty(ProdEnv.Problems(env));
        Assert.True(env["JWT_SECRET"].Length >= ProdEnv.MinJwtSecret);
        Assert.DoesNotContain(";", env["POSTGRES_PASSWORD"]);

        var weak = ProdEnv.Parse("PUBLIC_HOST=x\nPOSTGRES_USER=u\nPOSTGRES_DB=d\nPOSTGRES_PASSWORD=corta123\nJWT_SECRET=");
        var problems = ProdEnv.Problems(weak);
        Assert.Contains(problems, p => p.Contains("POSTGRES_PASSWORD es débil"));
        Assert.Contains(problems, p => p.Contains("Falta JWT_SECRET"));
        Assert.DoesNotContain(problems, p => p.Contains("corta123"));
    }

    [Fact]
    public void Certificado_del_servidor_lo_firma_la_CA_y_cubre_la_IP()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"tecnm-certs-{Guid.NewGuid():N}");
        var otherDir = dir + "-otra";
        try
        {
            var now = DateTimeOffset.Now;
            Certificates.Issue(dir, "192.168.1.50", now);
            var first = File.ReadAllText(Path.Combine(dir, Certificates.CaCert));
            using var server = Certificates.ReadServer(dir)!;

            Assert.True(Certificates.IsTrusted(server, dir));
            var san = server.Extensions.OfType<X509SubjectAlternativeNameExtension>().Single();
            Assert.Contains(san.EnumerateIPAddresses(), ip => ip.ToString() == "192.168.1.50");
            Assert.Contains("localhost", san.EnumerateDnsNames());
            Assert.True(server.NotAfter <= now.AddDays(Certificates.ServerDays + 1).DateTime);

            // Regenerar conserva la CA: los equipos no reinstalan el certificado raíz.
            Certificates.Issue(dir, "192.168.1.50", now);
            Assert.Equal(first, File.ReadAllText(Path.Combine(dir, Certificates.CaCert)));

            // Un certificado de otra CA no es de confianza para esta.
            Certificates.Issue(otherDir, "192.168.1.50", now);
            using var foreign = Certificates.ReadServer(otherDir)!;
            Assert.False(Certificates.IsTrusted(foreign, dir));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
            if (Directory.Exists(otherDir)) Directory.Delete(otherDir, recursive: true);
        }
    }

    [Fact]
    public void Env_set_cambia_o_agrega_sin_tocar_lo_demas()
    {
        var text = "# comentario\nPUBLIC_HOST=a\nJWT_SECRET=x=y\n";

        var added = ProdEnv.Set(text, "COMPOSE_PROFILES", "ia");
        Assert.Equal("# comentario\nPUBLIC_HOST=a\nJWT_SECRET=x=y\nCOMPOSE_PROFILES=ia\n", added);
        Assert.True(AiGateway.Enabled(ProdEnv.Parse(added)));

        var cleared = ProdEnv.Set(added, "COMPOSE_PROFILES", "");
        Assert.Equal("# comentario\nPUBLIC_HOST=a\nJWT_SECRET=x=y\nCOMPOSE_PROFILES=\n", cleared);
        Assert.False(AiGateway.Enabled(ProdEnv.Parse(cleared)));
        Assert.Equal("x=y", ProdEnv.Parse(cleared)["JWT_SECRET"]);
    }

    [Theory]
    [InlineData("pa$s#1", "K='pa$s#1'")] // compose leería $s como variable
    [InlineData("a b \"c\" \\d", "K='a b \"c\" \\d'")]
    [InlineData("simple-1_2=3", "K=simple-1_2=3")]
    public void Env_set_protege_los_caracteres_que_compose_interpreta(string value, string line)
    {
        var text = ProdEnv.Set("K=\n", "K", value);
        Assert.Equal(line + "\n", text);
        Assert.Equal(value, ProdEnv.Parse(text)["K"]);
        Assert.Throws<CliException>(() => ProdEnv.Set(text, "K", "it's"));
        Assert.Throws<CliException>(() => ProdEnv.Set(text, "K", "a\nJWT_SECRET=x"));
    }

    [Fact]
    public void Editor_de_configuracion_valida_solo_lo_que_cambio_y_no_ofrece_lo_que_rompe_la_instalacion()
    {
        Assert.Equal(EnvEditor.Settings.Length, EnvEditor.Settings.Select(s => s.Key).Distinct().Count());
        Assert.DoesNotContain(EnvEditor.Settings, s => s.Key is "0" or "G" || s.Name is "PUBLIC_HOST" or "JWT_SECRET" or Deployment.AdminPanelKey
            || s.Name.StartsWith("POSTGRES_") || s.Name.StartsWith("OMNIROUTE_"));

        IReadOnlyList<string> Problems(params (string Key, string Value)[] changes) => EnvEditor.Problems(
            ProdEnv.Parse(changes.Aggregate(ProdEnv.Generate("h"), (t, c) => ProdEnv.Set(t, c.Key, c.Value))), changes.Select(c => c.Key));

        // Sin tocar el acceso, que falte ADMIN_EMAILS no estorba.
        Assert.Empty(Problems(("IA_MODEL", "otro")));
        Assert.Empty(Problems(("LOGINCONTROL_API_KEY", "")));
        Assert.Empty(Problems(("MAIL_ENABLED", "false")));

        (string, string) url = ("LOGINCONTROL_BASE_URL", "https://login.ejemplo.mx"), key = ("LOGINCONTROL_API_KEY", "clave-secreta"),
            module = ("LOGINCONTROL_MODULE_ID", "3f2504e0-4f89-11d3-9a0c-0305e82c3301"), admin = ("ADMIN_EMAILS", "ana@monclova.tecnm.mx");
        Assert.Empty(Problems(url, module, key, admin));
        Assert.Contains(Problems(url, module, key), p => p.Contains("ADMIN_EMAILS"));
        Assert.Contains(Problems(url, key, admin), p => p.Contains("LOGINCONTROL_MODULE_ID"));
        var bad = Problems(url, ("LOGINCONTROL_MODULE_ID", "12"), key, admin);
        Assert.Contains("LOGINCONTROL_MODULE_ID", Assert.Single(bad));
        Assert.Single(Problems(("ADMIN_EMAILS", "ana@otro.com")));

        Assert.Equal(2, Problems(("MAIL_ENABLED", "true")).Count);
        Assert.Single(Problems(("MAIL_PORT", "99999")));
        Assert.Single(Problems(("MAIL_ENABLED", "si")));
    }

    [Fact]
    public void Secretos_de_omniroute_se_agregan_una_vez_y_no_se_cambian()
    {
        var first = AiGateway.WithSecrets("PUBLIC_HOST=a\nOMNIROUTE_PASSWORD=\n");
        var env = ProdEnv.Parse(first);
        Assert.All(new[] { "OMNIROUTE_PASSWORD", "OMNIROUTE_JWT_SECRET", "OMNIROUTE_API_KEY_SECRET" },
            k => Assert.True(env[k].Length >= 40, k));
        Assert.Equal("a", env["PUBLIC_HOST"]);
        // Repetir no los cambia: cifran claves y combos guardados en el volumen de OmniRoute.
        Assert.Equal(first, AiGateway.WithSecrets(first));
    }

    [Fact]
    public void Argumentos_aceptan_nombres_de_antes_opciones_y_banderas()
    {
        var legacy = CliArgs.Parse(["ia", "instalar"]);
        Assert.Equal(["ai", "install"], legacy.Words);

        var args = CliArgs.Parse(["restore", "--backup=20261116-160800", "--yes", "--json"]);
        Assert.Equal("restore", args.Command);
        Assert.Equal("20261116-160800", args.Get("backup"));
        Assert.True(args.Has("yes") && args.Has("json"));
        Assert.Equal("menu", CliArgs.Parse([]).Command);
        Assert.Equal("backup", CliArgs.Parse(["respaldar"]).Command);
    }

    [Theory]
    [InlineData("start", "--bogus")]
    [InlineData("logs", "--tail")]
    [InlineData("restore", "--yes=si")]
    public void Opcion_invalida_es_error_de_uso(string command, string option)
    {
        var ex = Assert.Throws<CliException>(() => CliArgs.Parse([command, option]));
        Assert.Equal(ExitCodes.Usage, ex.ExitCode);
        Assert.Equal("USAGE", ex.Code);
    }

    [Fact]
    public void Destructiva_sin_yes_y_dato_faltante_tienen_su_codigo()
    {
        Assert.Equal(ExitCodes.NeedsConfirmation, CliException.NeedsYes("Restaurar reemplaza los datos.").ExitCode);
        var missing = Assert.Throws<CliException>(() => CliArgs.Parse(["restore"]).Require("backup", "fecha"));
        Assert.Equal(ExitCodes.Usage, missing.ExitCode);
        Assert.Contains("--backup", missing.Message);
    }

    [Fact]
    public void Contenedores_se_leen_en_los_dos_formatos_de_compose()
    {
        const string lines = "{\"Service\":\"api\",\"State\":\"running\",\"Health\":\"healthy\",\"Status\":\"Up 2 minutes\"}\n{\"Service\":\"db\",\"State\":\"exited\",\"Status\":\"Exited (0)\"}";
        var fromLines = Deployment.ParseContainers(lines);
        Assert.Equal(["api", "db"], fromLines.Select(c => c.Service));
        Assert.Equal("", fromLines[1].Health);

        var fromArray = Deployment.ParseContainers("[{\"Service\":\"web\",\"State\":\"running\"}]");
        Assert.Equal("web", Assert.Single(fromArray).Service);
        Assert.Empty(Deployment.ParseContainers("no es json"));
    }
}
