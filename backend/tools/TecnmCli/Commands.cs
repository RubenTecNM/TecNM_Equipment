using System.Text.Json;
using TecnmCli.Backups;

namespace TecnmCli;

/// <summary>Resultado de un comando directo: si salió bien y los datos para --json.</summary>
internal sealed record CommandResult(bool Ok, object? Data = null, string FailCode = "OPERATION_FAILED");

/// <summary>
/// Modo directo: "tecnm status", "tecnm backup list --json"… Nunca pregunta nada (salvo --code-stdin escrito a mano)
/// y llama a las mismas operaciones de Deployment que el menú. Con --json escribe un solo objeto en stdout.
/// </summary>
internal static class Commands
{
    public static readonly (string Usage, string Description)[] Help =
    [
        ("menu", "Menú interactivo (también: tecnm sin argumentos)"),
        ("status", "Contenedores, salud, URL, certificado, último respaldo e IA (sale con 1 si no está en línea)"),
        ("start | stop | restart", "Iniciar, detener o reiniciar el sistema"),
        ("logs [--tail N]", "Últimas líneas de api y web (80 por omisión)"),
        ("install [--host IP] [--admin-emails A,B] [--domains D]", "Instalar por primera vez (host: la IP detectada si no se indica; los accesos se pueden capturar después)"),
        ("update --yes", "Respaldar, reconstruir y reiniciar con el código actual"),
        ("backup", "Punto de recuperación ahora (base de datos y documentos), copia al segundo destino y limpieza"),
        ("backup run [--force] | backup run --scheduled", "Punto ahora si hubo cambios (--force: siempre) | lo que toque según el plan (lo usa la tarea horaria)"),
        ("backup list", "Puntos de ambos destinos con su estado, y respaldos del formato anterior"),
        ("backup plan [show]", "Ver el plan de respaldos (database/respaldos.json o los valores por omisión)"),
        ("backup plan set [--hora HH:MM] [--dias L,M,X] [--extra HH:MM,…|off] [--diarios N] [--semanales N] [--mensuales N] [--principal RUTA] [--segundo RUTA|off] [--cpu N] [--posponer N] [--prioridad baja|normal|sin-limite]",
            "Cambiar el plan: solo lo indicado; valida valores y destinos (existe o se puede crear, se puede escribir, espacio) antes de guardar"),
        ("backup init", "Crear el marcador en los destinos del plan que no lo tengan (p. ej. un disco principal nuevo)"),
        ("backup sync", "Copiar al segundo destino lo que le falte"),
        ("backup verify [--full]", "Verificar los dos destinos (--full relee todos los archivos) y reparar cada uno desde el otro"),
        ("backup test-restore", "Restaurar el último punto en un contenedor temporal y comprobarlo (producción no se toca)"),
        ("backup pin PUNTO | backup unpin PUNTO", "Fijar un punto (la limpieza no lo borra) o soltarlo"),
        ("backup continuo [status] | on | off | run", "Respaldo continuo: ver, encender, apagar o guardar un ciclo ahora"),
        ("backup continuo set [--cada MIN] [--dias N] [--completo D] [--diferencial L,M,X|off] [--tope MB]", "Cada cuántos minutos guarda, días que conserva, día del completo y noches con diferencial (también valen con on)"),
        ("backup reconstruir --hasta \"AAAA-MM-DD HH:MM\"", "Armar un punto con los datos de esa hora, sin tocar producción"),
        ("restore --hasta \"AAAA-MM-DD HH:MM\" --yes", "Reemplazar todos los datos por los que había a esa hora (saca un punto de seguridad antes)"),
        ("restore --backup PUNTO --yes", "Reemplazar todos los datos por un punto (saca uno de seguridad antes)"),
        ("admin [--admin-emails A,B] [--domains D,E]", "Ver o cambiar quién entra como ADMIN (correos) y los dominios permitidos; todos entran por LoginControl"),
        ("admin password | admin password remove --yes", "Contraseña del administrador local (se pide dos veces; con la entrada redirigida, una línea): entra sin LoginControl o mientras no responde"),
        ("cert [status] | cert trust | cert renew --yes | cert help", "Certificado HTTPS; trust = confiar en la CA en este equipo (Windows)"),
        ("schedule-backup", "Crear o actualizar la tarea que despierta cada hora el respaldo programado"),
        ("ports | ports set --web N --api N [--db N|off] --yes", "Ver o elegir los puertos de pantallas, API y base de datos"),
        ("sandbox", "Modo desarrollo en este equipo (Ctrl+C para detener)"),
        ("sandbox seed [--count N] | sandbox data | sandbox clear --yes", "Cargar (100,000 de cada tipo por omisión), contar por tabla o borrar datos de prueba SBX en la BD de desarrollo"),
        ("sandbox urls", "URLs para entrar al sandbox como ADMIN y como USUARIO_GENERAL (simulador de LoginControl)"),
        ("ai status | ai install | ai test | ai disable", "Asistente IA por OmniRoute (proveedores externos)"),
        ("tecsito", "Hablar con Tecsito, el asistente, en esta terminal (Esc para salir)"),
        ("ai keys list|add P|remove P --code-stdin", "API keys de proveedores (con LoginControl conectado, solo ADMIN: código de Perfil > Generar código para la CLI; stdin: el código y, en add, la key; --model M si no es nvidia/gemini)"),
        ("mail setup | mail test <correo> | mail disable", "Avisos de tickets por correo (SMTP; Microsoft 365: smtp.office365.com:587 con SMTP AUTH)"),
        ("help", "Esta ayuda"),
    ];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static int Run(string[] argv)
    {
        Ui.Json = argv.Contains("--json");
        var name = string.Join(' ', argv.TakeWhile(a => !a.StartsWith("--", StringComparison.Ordinal)));
        try
        {
            var args = CliArgs.Parse(argv);
            name = string.Join(' ', args.Words);
            if (args.Command == "help" || args.Has("help"))
            {
                PrintHelp();
                return Finish(name, ExitCodes.Ok, Help.Select(h => new { usage = $"tecnm {h.Usage}", description = h.Description }), null);
            }

            // La tarea programada trabaja en la carpeta de su clon aunque TECNM_ROOT apunte a otro.
            var here = Directory.GetCurrentDirectory();
            var root = (args.Has("scheduled") && File.Exists(Path.Combine(here, "database", "docker-compose.prod.yml")) ? here : Deployment.FindRoot()) ?? throw new CliException(ExitCodes.NotReady, "ROOT_NOT_FOUND",
                "No encuentro database/docker-compose.prod.yml.", "Ejecuta tecnm dentro del repositorio o define TECNM_ROOT.");
            var deployment = new Deployment(root);

            if (args.Command == "menu")
            {
                if (Ui.Json) throw CliException.Usage("El menú es para personas: no admite --json.");
                NoMoreWords(args, 1);
                return Menu.Run(deployment);
            }

            var result = Dispatch(args, deployment);
            return Finish(name, result.Ok ? ExitCodes.Ok : ExitCodes.Failed, result.Data,
                result.Ok ? null : new CliError(result.FailCode, Ui.LastError ?? "La operación falló.", null));
        }
        catch (CliException ex)
        {
            if (!Ui.Json)
            {
                Ui.Error(ex.Message);
                if (ex.Hint is not null) Ui.Info($"  → {ex.Hint}");
            }
            return Finish(name, ex.ExitCode, null, new CliError(ex.Code, ex.Message, ex.Hint));
        }
    }

    private static CommandResult Dispatch(CliArgs args, Deployment d)
    {
        switch (args.Command)
        {
            case "status":
                NoMoreWords(args, 1);
                var status = d.GetStatus();
                if (!Ui.Json) d.Status(status);
                return new CommandResult(status.Healthy, status, status.DockerAvailable ? "UNHEALTHY" : "DOCKER_UNAVAILABLE");
            case "start": NoMoreWords(args, 1); return new CommandResult(d.Start());
            case "stop": NoMoreWords(args, 1); return new CommandResult(d.Stop());
            case "restart": NoMoreWords(args, 1); return new CommandResult(d.Restart());
            case "logs":
                NoMoreWords(args, 1);
                var tail = args.Get("tail") is { } t ? (int.TryParse(t, out var n) && n is > 0 and <= 10_000 ? n
                    : throw CliException.Usage("--tail: un número de 1 a 10000.")) : 80;
                return new CommandResult(d.Logs(tail));
            case "install": NoMoreWords(args, 1); return new CommandResult(d.Install(args.Get("host"), args.Get("admin-emails"), args.Get("domains")));
            case "update":
                NoMoreWords(args, 1);
                RequireYes(args, "Actualizar respalda, reconstruye las imágenes y reinicia el sistema.");
                return new CommandResult(d.Update());
            case "backup" when args.Sub == "list":
                NoMoreWords(args, 2);
                var backups = d.Backups();
                if (backups.Count == 0) Ui.Warn("No hay respaldos.");
                foreach (var b in backups) Ui.Info($"{b.Stamp}  {b.Destino}  {b.Estado}");
                return new CommandResult(true, backups.Select(b => new { id = b.Stamp, destino = b.Destino, estado = b.Estado }));
            case "backup" when args.Sub == "plan":
                NoMoreWords(args, 3);
                switch (args.Words.Count > 2 ? args.Words[2] : "show")
                {
                    case "show":
                        var shownPlan = d.LoadSavedPlan();
                        if (!Ui.Json) Ui.Info(shownPlan.ToJson());
                        return new CommandResult(true, System.Text.Json.Nodes.JsonNode.Parse(shownPlan.ToJson()));
                    case "set":
                        if (!PlanOptions.Any(args.Has))
                            throw CliException.Usage($"backup plan set: indica al menos una opción (--{string.Join(", --", PlanOptions)}).");
                        var newPlan = Deployment.ApplyPlanArgs(d.LoadSavedPlan(), args);
                        d.SaveBackupPlan(newPlan);
                        Ui.Ok("Plan de respaldos guardado (database/respaldos.json). La tarea horaria lo sigue desde su próximo despertar.");
                        return new CommandResult(true, System.Text.Json.Nodes.JsonNode.Parse(newPlan.ToJson()));
                }
                throw CliException.Usage("backup plan: usa backup plan show o backup plan set --opción valor….");
            case "backup" when args.Sub == "init": NoMoreWords(args, 2); return new CommandResult(d.InitBackups());
            case "backup" when args.Sub == "test-restore": NoMoreWords(args, 2); return new CommandResult(d.TestRestore());
            case "backup" when args.Sub is "pin" or "unpin":
                NoMoreWords(args, 3);
                var pointId = args.Words.Count > 2 ? args.Words[2] : throw CliException.Usage($"backup {args.Sub}: falta el punto (consúltalos con tecnm backup list).");
                return new CommandResult(d.PinPoint(pointId, args.Sub == "pin"));
            case "backup" when args.Sub == "run":
                NoMoreWords(args, 2);
                if (args.Has("scheduled") && args.Has("force")) throw CliException.Usage("--force es para la corrida manual, no con --scheduled.");
                if (!args.Has("scheduled")) return new CommandResult(new BackupRunner(d, d.LoadBackupPlan()).RunManual(args.Has("force")) == ExitCodes.Ok);
                BackupPlan scheduledPlan;
                try { scheduledPlan = d.LoadBackupPlan(); }
                catch (CliException e) when (e.Code == "BACKUP_PLAN_INVALID")
                {
                    BackupRunner.RecordInvalidPlan(d.Root, e.Message, DateTimeOffset.Now);
                    throw;
                }
                if (scheduledPlan.Recursos.Prioridad == "baja" && OperatingSystem.IsWindows()) LowerOwnPriority(); // en Linux ya lo hace nice en el crontab
                return new CommandResult(new BackupRunner(d, scheduledPlan).RunScheduled(DateTimeOffset.Now) == ExitCodes.Ok);
            case "backup" when args.Sub == "continuo":
                NoMoreWords(args, 3);
                switch (args.Words.Count > 2 ? args.Words[2] : "status")
                {
                    case "status":
                        var info = d.Continuous();
                        if (!Ui.Json) foreach (var line in Tui.BackupPanel.ContinuousLines(info, DateTimeOffset.Now)) Ui.Info(line);
                        return new CommandResult(true, info);
                    case "on": return new CommandResult(d.ContinuousOn(Deployment.ApplyContinuousArgs(d.LoadSavedPlan().Continuo, args)));
                    case "set":
                        if (!ContinuousOptions.Any(args.Has))
                            throw CliException.Usage($"backup continuo set: indica al menos una opción (--{string.Join(", --", ContinuousOptions)}).");
                        return new CommandResult(d.ContinuousSet(Deployment.ApplyContinuousArgs(d.LoadSavedPlan().Continuo, args)));
                    case "off": return new CommandResult(d.ContinuousOff());
                    case "run":
                        if (args.Has("scheduled") && OperatingSystem.IsWindows()) LowerOwnPriority();
                        return new CommandResult(d.ContinuousCycle());
                }
                throw CliException.Usage("backup continuo: usa status, on, set, off o run.");
            case "backup" when args.Sub == "reconstruir":
                NoMoreWords(args, 2);
                var rebuilt = d.Rebuild(Deployment.ParseMoment(args.Require("hasta", "fecha y hora AAAA-MM-DD HH:MM"), DateTimeOffset.Now));
                return new CommandResult(rebuilt is not null, new { punto = rebuilt });
            case "backup" when args.Sub == "sync": NoMoreWords(args, 2); return new CommandResult(d.Sync());
            case "backup" when args.Sub == "verify": NoMoreWords(args, 2); return new CommandResult(d.Verify(args.Has("full")));
            case "backup":
                NoMoreWords(args, 1);
                Ui.Title("Respaldo");
                return new CommandResult(new BackupRunner(d, d.LoadBackupPlan()).RunManual(force: true) == ExitCodes.Ok);
            case "restore":
                NoMoreWords(args, 1);
                if (args.Get("hasta") is { } moment)
                {
                    if (args.Has("backup")) throw CliException.Usage("restore: usa --backup o --hasta, no los dos.");
                    var at = Deployment.ParseMoment(moment, DateTimeOffset.Now);
                    RequireYes(args, $"Restaurar reemplaza TODOS los datos actuales por los que había a las {moment}.");
                    return new CommandResult(d.RestoreTo(at));
                }
                var chosen = args.Require("backup", "fecha del respaldo; consúltalas con tecnm backup list");
                RequireYes(args, $"Restaurar reemplaza TODOS los datos actuales por los del respaldo {chosen}.");
                return new CommandResult(d.Restore(chosen));
            case "admin" when args.Sub == "password":
                NoMoreWords(args, 3);
                if (args.Words.Count == 3)
                {
                    if (args.Words[2] != "remove") throw CliException.Usage("admin password: usa admin password o admin password remove --yes.");
                    RequireYes(args, "Sin contraseña, el administrador local solo entrará desde el servidor.");
                    return new CommandResult(d.SetLocalPassword(null));
                }
                return new CommandResult(d.SetLocalPassword(Console.IsInputRedirected ? (Console.In.ReadLine() ?? "").TrimEnd('\r')
                    : AskLocalPassword() ?? throw CliException.Usage("Las contraseñas no coinciden; no se cambió nada.")));
            case "admin":
                NoMoreWords(args, 1);
                if (args.Get("admin-emails") is null && args.Get("domains") is null)
                {
                    var (admins, domains) = d.ShowAccess();
                    return new CommandResult(true, new { admins, domains });
                }
                return new CommandResult(d.SetAccess(args.Get("admin-emails"), args.Get("domains")));
            case "cert":
                NoMoreWords(args, 2);
                switch (args.Sub ?? "status")
                {
                    case "status":
                        var cert = d.CertificateStatus();
                        return new CommandResult(cert is not null, cert, "NO_CERTIFICATE");
                    case "renew":
                        RequireYes(args, "Regenerar el certificado reinicia la pantalla web unos segundos.");
                        return new CommandResult(d.RenewCertificate());
                    case "trust": return new CommandResult(d.TrustCertificate());
                    case "help":
                        d.CertificateHelp();
                        d.CustomCertificateHelp();
                        return new CommandResult(true);
                }
                throw CliException.Usage($"cert {args.Sub}: usa cert status, cert trust, cert renew --yes o cert help.");
            case "ports":
                NoMoreWords(args, 2);
                if (args.Sub is null) { var shown = d.ShowPorts(); return new CommandResult(true, shown); }
                if (args.Sub != "set") throw CliException.Usage("ports: usa ports o ports set --web N --api N [--db N|off] --yes.");
                RequireYes(args, "Cambiar puertos reconstruye las pantallas y reinicia web y api.");
                var now = d.Ports;
                return new CommandResult(d.SetPorts(new PortSet(
                    PortArg(args, "web") ?? now.Web, PortArg(args, "api") ?? now.Api,
                    args.Get("db") is "off" ? null : PortArg(args, "db") ?? now.Db)));
            case "schedule-backup": NoMoreWords(args, 1); return new CommandResult(d.ScheduleBackup());
            case "sandbox":
                NoMoreWords(args, 2);
                switch (args.Sub)
                {
                    case null: return new CommandResult(Sandbox.Run(d));
                    case "seed":
                        var count = args.Get("count") is { } c ? (int.TryParse(c, out var seedN) ? seedN : throw CliException.Usage("--count: un número.")) : SandboxData.DefaultCount;
                        return new CommandResult(SandboxData.Seed(count), new { total = SandboxData.Count() });
                    case "data":
                        var tables = SandboxData.Summary();
                        return new CommandResult(tables is not null, tables);
                    case "urls":
                        if (SandboxSetup.Prepare(d) is not { } devEnv) return new CommandResult(false);
                        SandboxSetup.PrintLaunchUrls(devEnv);
                        return new CommandResult(true);
                    case "clear":
                        RequireYes(args, "Borra todos los datos de prueba (SBX) de la BD de desarrollo.");
                        return new CommandResult(SandboxData.Clear(), new { total = SandboxData.Count() });
                }
                throw CliException.Usage("sandbox: usa sandbox, sandbox seed [--count N], sandbox data, sandbox clear --yes o sandbox urls.");
            case "tecsito":
                NoMoreWords(args, 1);
                // Con Ctrl+C también se sale ordenadamente (cierra la sesión).
                using (new Tui.OperationScope()) return new CommandResult(d.Tecsito());
            case "ai" when args.Sub == "keys": return AiKeys(args, d);
            case "ai":
                NoMoreWords(args, 2);
                switch (args.Sub)
                {
                    case "status": var ai = d.AiStatus(); return new CommandResult(ai.Healthy || !ai.Enabled, ai, "AI_UNHEALTHY");
                    case "install": return new CommandResult(d.AiInstall());
                    case "test": return new CommandResult(d.AiTest());
                    case "disable": return new CommandResult(d.AiDisable());
                }
                throw CliException.Usage("ai: usa ai status, ai install, ai test o ai disable.");
            case "mail":
                switch (args.Sub)
                {
                    case "setup": NoMoreWords(args, 2); return new CommandResult(d.MailSetup());
                    case "test" when args.Words.Count == 3: return new CommandResult(d.MailTest(args.Words[2]));
                    case "disable": NoMoreWords(args, 2); return new CommandResult(d.MailDisable());
                }
                throw CliException.Usage("mail: usa mail setup, mail test <correo> o mail disable.");
        }
        throw CliException.Usage($"Comando desconocido: {args.Command}.");
    }

    /// <summary>La pide dos veces; null si no coinciden.</summary>
    internal static string? AskLocalPassword()
    {
        var password = Ui.Secret($"Contraseña nueva (mínimo {Deployment.MinLocalPassword} caracteres)");
        return Deployment.LocalPasswordProblem(password) is null && Ui.Secret("Repítela") != password ? null : password;
    }

    private static CommandResult AiKeys(CliArgs args, Deployment d)
    {
        var action = args.Words.Count > 2 ? args.Words[2] : throw CliException.Usage("ai keys: usa list, add <proveedor> o remove <proveedor>.");
        NoMoreWords(args, action == "list" ? 3 : 4);
        // Sin LoginControl nadie puede generar el código: no se exige.
        if (d.CentralConfigured && !args.Has("code-stdin")) throw CliException.Usage("Falta --code-stdin: el código se lee de la entrada. Genéralo en el sistema: Perfil > Generar código para la CLI.");
        string Line(string prompt) => Console.IsInputRedirected ? (Console.In.ReadLine() ?? "").TrimEnd('\r') : Ui.Secret(prompt);
        if (args.Has("code-stdin") && Line("Código para la CLI") is var code && d.CentralConfigured && !d.RedeemCliCode(code))
            throw new CliException(ExitCodes.Failed, "ADMIN_REQUIRED", "Código incorrecto, usado o vencido.", $"Entra al inventario con LoginControl, ve a Perfil > Generar código para la CLI ({d.WebUrl}/profile).");

        string Provider() => args.Words.Count > 3 ? args.Words[3] : throw CliException.Usage($"ai keys {action}: falta el proveedor.");
        switch (action)
        {
            case "list": var keys = d.AiKeysList(); return new CommandResult(keys is not null, keys?.Select(k => new { k.Provider, k.Name, k.Active, key = k.MaskedKey }));
            case "add": return new CommandResult(d.AiKeyAdd(Provider(), Line($"API key de {Provider()}"), args.Get("model")));
            case "remove": return new CommandResult(d.AiKeyRemove(Provider()));
        }
        throw CliException.Usage("ai keys: usa list, add <proveedor> o remove <proveedor>.");
    }

    /// <summary>Prioridad "baja": el propio CLI (hash de documentos, copias) cede la CPU a la aplicación.</summary>
    private static void LowerOwnPriority()
    {
        try { System.Diagnostics.Process.GetCurrentProcess().PriorityClass = System.Diagnostics.ProcessPriorityClass.BelowNormal; }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or PlatformNotSupportedException) { }
    }

    private static readonly string[] ContinuousOptions = ["cada", "dias", "completo", "diferencial", "tope"];
    private static readonly string[] PlanOptions =
        ["hora", "dias", "extra", "diarios", "semanales", "mensuales", "principal", "segundo", "cpu", "posponer", "prioridad"];

    private static int? PortArg(CliArgs args, string name) => args.Get(name) is not { } v ? null
        : int.TryParse(v, out var n) ? n : throw CliException.Usage($"--{name}: un número de puerto.");

    private static void NoMoreWords(CliArgs args, int allowed)
    {
        if (args.Words.Count > allowed)
            throw CliException.Usage($"Sobra «{args.Words[allowed]}» en «tecnm {string.Join(' ', args.Words)}».");
    }

    private static void RequireYes(CliArgs args, string what)
    {
        if (!args.Has("yes")) throw CliException.NeedsYes(what);
    }

    private static void PrintHelp()
    {
        if (Ui.Json) return;
        Ui.Info("tecnm: administración del sistema de inventario (producción).\n");
        foreach (var (usage, description) in Help) Ui.Info($"  tecnm {usage}\n      {description}");
        Ui.Info("\nOpciones generales: --json (un objeto JSON en stdout) · --yes (confirma operaciones que reemplazan o reinician)");
        Ui.Info("Códigos de salida: 0 bien · 1 falló · 2 uso incorrecto · 3 falta --yes · 4 falta un requisito (Docker, instalación)");
        Ui.Info("Los nombres de antes siguen sirviendo: respaldar, estado, iniciar, detener, ia instalar --desde …");
    }

    private static int Finish(string command, int exitCode, object? data, CliError? error)
    {
        if (Ui.Json)
            Console.WriteLine(JsonSerializer.Serialize(new CliOutput(command, exitCode == ExitCodes.Ok, exitCode, data, Ui.Messages, error), JsonOptions));
        return exitCode;
    }
}

internal sealed record CliError(string Code, string Message, string? Hint);

internal sealed record CliOutput(string Command, bool Ok, int ExitCode, object? Data, IReadOnlyList<CliMessage> Messages, CliError? Error);
