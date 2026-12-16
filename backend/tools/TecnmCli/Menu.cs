using System.Diagnostics;
using System.Reflection;
using TecnmCli.Backups;
using TecnmCli.Tui;

namespace TecnmCli;

/// <summary>
/// Modo interactivo: dashboard + navegación. Solo pide datos y confirma; cada opción llama a la misma operación de Deployment
/// que su comando directo. Cómo se ve está en Tui/; qué hace, en Deployment y Sandbox.
/// </summary>
internal static class Menu
{
    /// <summary>Cómo terminó una opción: Done = solo se vio o se canceló antes de empezar (no hay resultado que anunciar).</summary>
    internal enum Outcome { Back, Done, Ok, Failed }

    // Las teclas de siempre: quien ya usaba el menú no tiene que aprender nada.
    internal static readonly MenuItem[] Main =
    [
        new("1", "Iniciar", "Servicio", "start", "Enciende los contenedores y espera a que la API responda."),
        new("2", "Detener", "Servicio", "stop", "Apaga el sistema. Los datos se conservan, pero nadie podrá entrar.", Danger: true),
        new("3", "Reiniciar", "Servicio", "restart", "Apaga y enciende. El sistema deja de responder unos segundos.", Danger: true),
        new("4", "Estado y logs", "Servicio", "status   ·   tecnm logs", "Logs en vivo de la API y la web, y el estado de cada contenedor."),
        new("6", "Respaldar ahora", "Respaldos", "backup", "Punto de recuperación (base de datos y documentos) en el destino principal, copia al segundo y limpieza."),
        new("7", "Restaurar respaldo", "Respaldos", "restore --backup <punto> --yes", "Reemplaza TODOS los datos por los de un punto. Antes saca uno de seguridad.", Danger: true),
        new("P", "Panel de respaldos", "Respaldos", "backup plan [show|set …]", "Horarios, retención, destinos y recursos; historial, verificación, prueba de restauración y avisos."),
        new("9", "Instalar por primera vez", "Instalación", "install --host <ip>", "Crea la configuración, el certificado y los contenedores."),
        new("5", "Actualizar versión", "Instalación", "update --yes", "Respalda, reconstruye con el código de esta carpeta y reinicia.", Danger: true),
        new("8", "Administradores y dominios de correo", "Instalación", "admin [--admin-emails A,B] [--domains D] | admin password", "Quién entra como administrador, qué correos se aceptan y la contraseña de respaldo."),
        new("O", "Configuración de puertos", "Instalación", "ports | ports set --web N --api N --db N --yes", "Puertos de la web, la API y la base de datos."),
        new("C", "Certificado HTTPS", "Instalación", "cert status | cert trust | cert renew --yes | cert help", "Vigencia, renovación y cómo confiar en él."),
        new("I", "Asistente IA", "Instalación", "ai status | ai install | ai test | ai disable", "Tecsito: proveedores, claves y prueba."),
        new("A", "Administración de claves", "Administración", null, "Toda la configuración, con contraseñas a la vista."),
        new("V", "Editar configuración", "Administración", null, "Cambia database/.env.prod: LoginControl, administradores, correo e IA."),
        new("E", "Acceso al sistema", "Administración", null, "Abre el sistema en el navegador como administrador."),
        new("S", "Sandbox", "Desarrollo", "sandbox", "Copia de desarrollo en este equipo, con datos de prueba."),
        new("T", "Hablar con Tecsito", "Ayuda", "tecsito", "Pregúntale al asistente por equipos, tickets o cómo se hace algo."),
        new("D", "Documentación", "Ayuda", null, "Guía de despliegue y README, aquí mismo."),
        new("?", "Comandos disponibles", "Ayuda", "help", "Todo lo que se puede hacer sin menú."),
        new("0", "Salir", " "),
    ];

    public static int Run(Deployment d)
    {
        var app = new AppInfo(typeof(Menu).Assembly.GetName().Version?.ToString(3) ?? "", d.PendingCommit()?.Split(' ')[0], Environment.MachineName);
        var first = Ui.Interactive ? SplashScreen.Show(d, app) : null;
        string? last = null;
        while (true)
        {
            var key = ChooseMain(d, app, first, last);
            (first, last) = (null, key);
            if (key is "0" or "") return ExitCodes.Ok;
            RunOption(key, d);
            if (Console.IsInputRedirected && Console.In.Peek() == -1) return ExitCodes.Ok;
        }
    }

    private static string ChooseMain(Deployment d, AppInfo app, StatusInfo? first, string? last)
    {
        if (!Ui.Interactive)
            return Ui.ChooseText(Main, StatusDashboard.Rows(d.GetStatus()).Select(r => $"  {r.Label,-21} {r.Value}").Prepend($"TECNM · {AppInfo.Name} · {app.Context}"));
        using var monitor = new StatusMonitor(() => d.GetStatus(), first);
        return MenuView.Show(new MenuModel("Navegación", Main,
            (width, brief, now) => StatusDashboard.Lines(monitor.Current, width, brief, now), () => monitor.Title, app), last);
    }

    private static void RunOption(string key, Deployment d)
    {
        var label = Main.FirstOrDefault(i => i.Key == key)?.Label ?? "";
        var clock = Stopwatch.StartNew();
        Ui.LastError = null;
        using var scope = new OperationScope();
        Outcome outcome;
        try
        {
            outcome = Execute(key, d);
        }
        catch (OperationCanceledException)
        {
            outcome = Outcome.Failed;
        }
        catch (CliException ex)
        {
            Ui.Error(ex.Message);
            if (ex.Hint is not null) Ui.Info($"  → {ex.Hint}");
            outcome = Outcome.Failed;
        }
        // Un archivo ocupado o un programa que no arranca no debe cerrar el menú.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Ui.Error(ex.Message);
            outcome = Outcome.Failed;
        }
        var cancelled = scope.Cancelled;
        // Desde aquí Ctrl+C vuelve a cerrar tecnm.
        scope.Dispose();
        if (outcome == Outcome.Back) return;
        if (Ui.Interactive && outcome != Outcome.Done) NotificationService.Result(label, outcome == Outcome.Ok, cancelled, clock.Elapsed, Ui.LastError);
        Ui.Pause();
    }

    private static Outcome Result(bool ok) => ok ? Outcome.Ok : Outcome.Failed;

    private static Outcome Show(Action show)
    {
        show();
        return Outcome.Done;
    }

    private static Outcome Execute(string key, Deployment d)
    {
        switch (key)
        {
            case "1": Ui.Title("Iniciar"); return Result(d.Start());
            case "2":
                return Ui.Confirm("Se apaga el sistema y nadie podrá entrar hasta que lo inicies. ¿Detenerlo?", danger: true) ? Result(d.Stop()) : Outcome.Back;
            case "3":
                return Ui.Confirm("El sistema deja de responder mientras reinicia. ¿Continuar?", danger: true) ? Result(d.Restart()) : Outcome.Back;
            case "4": return Logs(d);
            case "5":
                if (d.ActivityNote() is { } activity) Ui.Info(activity);
                return Ui.Confirm($"Se respalda, se reconstruyen las imágenes con {d.PendingCommit() ?? "el código actual"} y se reinicia. ¿Continuar?", danger: true)
                    ? Result(d.Update()) : Outcome.Back;
            case "6":
                Ui.Title("Respaldo");
                return Result(new BackupRunner(d, d.LoadBackupPlan()).RunManual(force: true) == ExitCodes.Ok);
            case "7": return Restore(d);
            case "8": return Admins(d);
            case "9":
                return d.IsInstalled ? Reinstall(d)
                    : Result(d.Install(Ui.Ask("IP o nombre con el que entrarán los usuarios (sin puerto)", Deployment.DefaultHost)));
            case "A":
                if (!AdminPanelGate(d)) return Outcome.Done;
                return Show(d.ShowConfiguration);
            case "V": return AdminPanelGate(d) ? EditEnv(d) : Outcome.Done;
            case "E": return AdminPanelGate(d) ? Result(d.OpenAsLocalAdmin()) : Outcome.Done;
            case "C": return Certificate(d);
            case "O": return Ports(d);
            case "P":
                BackupPanel.Run(d);
                return Outcome.Back;
            case "S": return SandboxMenu(d);
            case "I": return Ai(d);
            case "T": return d.Tecsito() ? Outcome.Back : Outcome.Failed;
            case "D": return View("Documentación", Document(d, "Despliegue", "docs", "DESPLIEGUE.md"), Document(d, "README", "README.md"));
            case "?": return View("Comandos de tecnm (sin menú)", new ViewerPage("Comandos", CommandHelp));
            default: return Show(() => Ui.Warn("Opción no válida."));
        }
    }

    // ---------------------------------------------------------------- visores

    /// <summary>Visor en una terminal; sin ella, imprime las páginas una tras otra.</summary>
    private static Outcome View(string title, params ViewerPage[] pages)
    {
        if (Ui.Interactive)
        {
            LogViewer.Show(title, pages);
            return Outcome.Back;
        }
        foreach (var page in pages)
        {
            Ui.Title(page.Title);
            foreach (var note in page.Load()) Ui.Info(note.Text);
        }
        return Outcome.Done;
    }

    private static Outcome Logs(Deployment d) => View("Estado y logs",
        new ViewerPage("Logs en vivo", () => d.ReadLogs(500).Select(LogViewer.LogLine).ToList(), TimeSpan.FromSeconds(3), Follow: true),
        new ViewerPage("Estado", () => Ui.Capture(() => d.Status(d.GetStatus())), TimeSpan.FromSeconds(5)));

    private static ViewerPage Document(Deployment d, string title, params string[] path) => new(title, () =>
        File.ReadAllLines(Path.Combine([d.Root, .. path])).Select(l => new Note(Lines.Clean(l), l.StartsWith('#') ? Tone.Primary : Tone.Text)).ToList());

    private static List<Note> CommandHelp() =>
    [
        .. Commands.Help.SelectMany(h => new[] { new Note($"tecnm {h.Usage}", Tone.Info), new Note($"    {h.Description}") }),
        new(""),
        new("Opciones: --json (salida JSON) · --yes (confirma) · sin argumentos abre este menú.", Tone.Muted),
    ];

    // --------------------------------------------------------------- opciones

    /// <summary>Opción 9 con .env.prod ya creado: repite o completa la instalación, pero con aviso y respaldo.</summary>
    private static Outcome Reinstall(Deployment d)
    {
        Ui.Warn("El sistema ya está instalado. Tus datos y database/.env.prod se conservan.");
        if (!Ui.Confirm($"Se respalda, se reconstruye con {d.PendingCommit() ?? "el código actual"} y se reinicia. ¿Continuar?", danger: true)) return Outcome.Back;
        // Una instalación a medias puede no tener base que respaldar: se deja completar, pero solo si lo confirman.
        var backedUp = d.Backup();
        OperationScope.Token.ThrowIfCancellationRequested();
        if (!backedUp && !Ui.Confirm("No se pudo respaldar (normal si la instalación quedó a medias). ¿Continuar SIN respaldo?", danger: true)) return Outcome.Failed;
        return Result(d.Install(null));
    }

    internal static Outcome Restore(Deployment d)
    {
        var backups = d.Backups();
        if (backups.Count == 0) return Show(() => Ui.Warn("No hay respaldos: toma uno con la opción 6 o revisa los destinos (opción P)."));
        if (BackupDashboard.Choose(backups, d.BackupScheduled(), d.ReadBackupPlan().Retencion, d.BackupWarnings()) is not { } chosen) return Outcome.Back;

        Ui.Warn($"Se reemplazarán TODOS los datos actuales por los del respaldo {BackupDashboard.Date(chosen)}.");
        return Ui.Ask("Escribe RESTAURAR para confirmar") == "RESTAURAR" ? Result(d.Restore(chosen)) : Show(() => Ui.Warn("Cancelado."));
    }

    private static Outcome Admins(Deployment d)
    {
        MenuItem[] items =
        [
            new("1", "Cambiar correos y dominios", "LoginControl", "admin --admin-emails A,B --domains D"),
            new("2", "Crear o cambiar la contraseña", "Administrador local", "admin password", "Para entrar si LoginControl no está conectado o no responde."),
            new("3", "Quitar la contraseña", "Administrador local", "admin password remove --yes", Danger: true),
            new("0", "Regresar", " "),
        ];
        // El menú ocupa toda la pantalla: lo que hay configurado va dentro de él.
        var (admins, domainsNow) = d.ShowAccess();
        Note[] info =
        [
            new(admins.Length == 0 ? "Sin correos de administrador" : $"Administradores: {string.Join(", ", admins)}", admins.Length == 0 ? Tone.Warning : Tone.Text),
            new(domainsNow.Length == 0 ? "Sin dominios de correo" : $"Dominios: {string.Join(", ", domainsNow)}", domainsNow.Length == 0 ? Tone.Warning : Tone.Text),
        ];
        switch (Ui.Choose("Administradores", items, info))
        {
            case "1":
                var emails = Ui.Ask("Correos de los administradores (separados por comas; vacío = no cambiar)");
                var domains = Ui.Ask("Dominios de correo permitidos (separados por comas; vacío = no cambiar)");
                return emails.Length + domains.Length == 0 ? Outcome.Back
                    : Result(d.SetAccess(emails.Length == 0 ? null : emails, domains.Length == 0 ? null : domains));
            case "2":
                if (Commands.AskLocalPassword() is { } password) return Result(d.SetLocalPassword(password));
                Ui.Error("No coinciden; no se cambió nada.");
                return Outcome.Failed;
            case "3": return Ui.Confirm("¿Quitarla? Sin LoginControl solo se entrará desde el servidor (opción E).") ? Result(d.SetLocalPassword(null)) : Outcome.Done;
            default: return Outcome.Back;
        }
    }

    /// <summary>
    /// Sin LoginControl la sección abre directo (la primera vez se crea su contraseña); conectado, pide la contraseña.
    /// Si se conectó sin haberla creado, la crea un ADMIN con el código de su perfil.
    /// </summary>
    private static bool AdminPanelGate(Deployment d)
    {
        if (!d.IsInstalled) { Ui.Warn("Instala el sistema primero (opción 9)."); return false; }
        if (!d.HasAdminPassword)
        {
            if (d.CentralConfigured && !AdminGate(d)) return false;
            Ui.Title("Crea la contraseña de esta sección");
            Ui.Info($"Se pedirá aquí cuando LoginControl esté conectado. Mínimo {Deployment.MinAdminPassword} caracteres.");
            var password = Ui.Secret("Contraseña nueva");
            if (password.Length < Deployment.MinAdminPassword) { Ui.Error("Es muy corta."); return false; }
            if (Ui.Secret("Repítela") != password) { Ui.Error("No coinciden."); return false; }
            d.SetAdminPassword(password);
            Ui.Ok("Contraseña guardada.");
            return true;
        }
        if (!d.CentralConfigured) return true;

        Ui.Title("Solo administradores");
        for (var attempt = 1; attempt <= Deployment.CodeAttempts; attempt++)
        {
            if (d.CheckAdminPassword(Ui.Secret("Contraseña de la sección Administración"))) return true;
            Ui.Error($"Contraseña incorrecta ({attempt}/{Deployment.CodeAttempts}).");
        }
        Ui.Info($"¿La olvidaste? Borra la línea {Deployment.AdminPanelKey} de database/.env.prod y vuelve a entrar aquí.");
        return false;
    }

    /// <summary>Los cambios se juntan y se guardan de una vez: LoginControl, por ejemplo, necesita sus tres datos.</summary>
    private static Outcome EditEnv(Deployment d)
    {
        var changes = new Dictionary<string, string>();
        while (true)
        {
            MenuItem[] items =
            [
                .. EnvEditor.Settings.Select(s => new MenuItem(s.Key, changes.ContainsKey(s.Name) ? $"{s.Name} *" : s.Name, s.Section, null,
                    $"{s.Description} Guardado: {d.EnvDisplay(s)}")),
                new("G", "Guardar y aplicar", "Cambios", null, "Guarda todo junto y reinicia lo necesario: unos segundos sin servicio.", Danger: true),
                new("0", "Regresar", " "),
            ];
            var pending = changes.Count == 0 ? new Note("Sin cambios.", Tone.Muted) : new Note($"Sin guardar (*): {string.Join(", ", changes.Keys)}", Tone.Warning);
            var key = Ui.Choose("Editar configuración", items,
                [pending, new Note("Puertos: opción O. Host, base de datos y claves internas no se cambian aquí.", Tone.Muted)], "Cambios");
            if (key == "G")
            {
                if (changes.Count == 0) { Ui.Warn("No hay cambios que guardar."); Ui.Pause(); continue; }
                if (!Ui.Confirm($"Se guarda {string.Join(", ", changes.Keys)} y se vuelve a crear la API (si el sistema está apagado, se enciende). ¿Continuar?", danger: true)) continue;
                try
                {
                    return Result(d.SaveEnv(changes));
                }
                // Datos incompletos: se corrigen sin volver a escribir lo demás.
                catch (CliException ex) when (ex.ExitCode == ExitCodes.Usage && Ui.Interactive)
                {
                    Ui.Error(ex.Message);
                    Ui.Pause();
                    continue;
                }
            }
            if (EnvEditor.Settings.FirstOrDefault(s => s.Key == key) is not { } setting)
            {
                if (changes.Count == 0 || !Ui.Interactive || Ui.Confirm("Hay cambios sin guardar. ¿Descartarlos?", danger: true)) return Outcome.Back;
                continue;
            }

            Ui.Title(setting.Name);
            Ui.Info($"{setting.Description}\nGuardado: {d.EnvDisplay(setting)}");
            var question = "Valor nuevo (Enter = no cambiar, - = vaciar)";
            var answer = (setting.Secret ? Ui.Secret(question) : Ui.Ask(question)).Trim();
            if (answer.Length == 0) continue;
            var value = answer == "-" ? "" : answer;
            if (value.Contains('\'')) { Ui.Error("No puede llevar comillas simples."); Ui.Pause(); continue; }
            if (value == d.EnvValue(setting.Name)) changes.Remove(setting.Name);
            else changes[setting.Name] = value;
        }
    }

    private static Outcome SandboxMenu(Deployment d)
    {
        MenuItem[] items =
        [
            new("1", "Iniciar el sandbox", "Sandbox", "sandbox", "Base de datos, API y pantallas de desarrollo."),
            new("2", "Cargar datos de prueba", "Sandbox", "sandbox seed [--count N]", "100,000 de cada tipo por omisión."),
            new("5", "Ver cuántos datos hay por tabla", "Sandbox", "sandbox data"),
            new("3", "Borrar los datos de prueba", "Sandbox", "sandbox clear --yes", "Solo los marcados SBX; no toca producción.", Danger: true),
            new("4", "Ver las URLs de entrada", "Sandbox", "sandbox urls", "Para entrar como ADMIN y como usuario general."),
            new("0", "Regresar", " "),
        ];
        var count = ProgressDisplay.Busy("Consultando el sandbox…", SandboxData.Count);
        var running = Sandbox.IsRunning;
        switch (Ui.Choose("Sandbox", items,
            [new Note(running ? $"● Corriendo en {Sandbox.WebUrl}" : "○ Apagado", running ? Tone.Success : Tone.Muted), new Note($"Activos de prueba cargados: {count}")], "Sandbox"))
        {
            case "1":
                if (!running) return Result(Sandbox.Run(d));
                Ui.Ok($"Ya está corriendo en {Sandbox.WebUrl}");
                return LaunchUrls(d);
            case "2":
                if (int.TryParse(Ui.Ask("¿Cuántos?", SandboxData.DefaultCount.ToString()), out var n)) return Result(SandboxData.Seed(n));
                return Show(() => Ui.Error("Escribe un número."));
            case "5": return Show(() => SandboxData.Summary());
            case "4": return LaunchUrls(d);
            case "3":
                return Ui.Confirm("Se borran todos los datos de prueba (SBX) de la BD de desarrollo. ¿Continuar?", danger: true)
                    ? Result(SandboxData.Clear()) : Outcome.Back;
            default: return Outcome.Back;
        }
    }

    private static Outcome LaunchUrls(Deployment d)
    {
        if (SandboxSetup.Prepare(d) is not { } env) return Outcome.Failed;
        return Show(() => SandboxSetup.PrintLaunchUrls(env));
    }

    private static Outcome Ports(Deployment d)
    {
        var now = d.ShowPorts();
        if (!Ui.Confirm("¿Cambiarlos?")) return Outcome.Back;
        int Ask(string label, int current) => int.TryParse(Ui.Ask(label, current.ToString()), out var n) ? n : -1;
        var web = Ask("Puerto de las pantallas", now.Web);
        var api = Ask("Puerto de la API", now.Api);
        var dbText = Ui.Ask("Puerto de la base de datos en 127.0.0.1 (off = no publicar)", now.Db?.ToString() ?? "off");
        int? db = dbText == "off" ? null : int.TryParse(dbText, out var n) ? n : -1;
        return Ui.Confirm("Se reconstruyen las pantallas y se reinician web y api. ¿Continuar?", danger: true)
            ? Result(d.SetPorts(new PortSet(web, api, db))) : Outcome.Back;
    }

    private static Outcome Certificate(Deployment d)
    {
        MenuItem[] items =
        [
            new("1", "Regenerar el del servidor", "Certificado HTTPS", "cert renew --yes", "Con la misma CA: los equipos no reinstalan nada.", Danger: true),
            new("2", "Cómo instalar el certificado raíz", "Certificado HTTPS", "cert help", "Pasos para Windows, Android y iPhone."),
            new("3", "Usar uno entregado por sistemas", "Certificado HTTPS", "cert help"),
            new("4", "Confiar en la CA en este equipo", "Certificado HTTPS", "cert trust", "Quita la advertencia del navegador en este equipo."),
            new("0", "Regresar", " "),
        ];
        switch (Ui.Choose("Certificado HTTPS", items, Ui.Capture(() => d.CertificateStatus()).Skip(1).ToList(), "Vigencia"))
        {
            case "1":
                return Ui.Confirm("Se reinicia la pantalla web unos segundos. ¿Continuar?", danger: true) ? Result(d.RenewCertificate()) : Outcome.Back;
            case "2": return Show(d.CertificateHelp);
            case "3": return Show(d.CustomCertificateHelp);
            case "4": return Result(d.TrustCertificate());
            default: return Outcome.Back;
        }
    }

    private static Outcome Ai(Deployment d)
    {
        var line = d.IsInstalled ? ProgressDisplay.Busy("Consultando el asistente…", d.AiStatusLine) : "IA: instala el sistema primero";
        MenuItem[] items =
        [
            new("1", "Instalar / encender OmniRoute", "Asistente IA", "ai install", "Enciende el gateway y pide la clave de un proveedor."),
            new("2", "Estado y memoria", "Asistente IA", "ai status"),
            new("3", "Probar", "Asistente IA", "ai test", "Manda una pregunta corta y dice qué modelo contestó."),
            new("4", "Apagar", "Asistente IA", "ai disable", "Conserva claves y combos. Tecsito desaparece del sistema.", Danger: true),
            new("5", "Claves API de proveedores", "Asistente IA", "ai keys list | add <proveedor> | remove <proveedor>"),
            new("0", "Regresar", " "),
        ];
        switch (Ui.Choose("Asistente IA", items, [new Note(line)], "Estado"))
        {
            case "1": return Result(d.AiInstall(askKeys: true));
            case "2": return Show(() => d.AiStatus());
            case "3": return Result(d.AiTest());
            case "4": return Ui.Confirm("Tecsito y la carga masiva con IA dejan de funcionar. ¿Apagar?", danger: true) ? Result(d.AiDisable()) : Outcome.Back;
            case "5": return AiKeys(d);
            default: return Outcome.Back;
        }
    }

    /// <summary>Candado: código de un solo uso que un ADMIN genera en su perfil (3 intentos).</summary>
    private static bool AdminGate(Deployment d)
    {
        Ui.Title("Solo administradores");
        Ui.Info("Entra al inventario con LoginControl, abre Perfil > Generar código para la CLI y escribe el código aquí.");
        Ui.Info($"  {d.WebUrl}/profile");
        for (var attempt = 1; attempt <= Deployment.CodeAttempts; attempt++)
        {
            if (d.RedeemCliCode(Ui.Secret("Código para la CLI"))) { Ui.Ok("Acceso concedido."); return true; }
            Ui.Error($"Código incorrecto, usado o vencido ({attempt}/{Deployment.CodeAttempts}).");
        }
        return false;
    }

    private static Outcome AiKeys(Deployment d)
    {
        // Sin LoginControl nadie puede entrar a generar un código: no se pide nada.
        if (d.CentralConfigured && !AdminPanelGate(d)) return Outcome.Done;
        MenuItem[] items =
        [
            new("1", "Ver claves conectadas", "Claves API", "ai keys list"),
            new("2", "Agregar o cambiar una clave", "Claves API", "ai keys add <proveedor> [--model M]", "Primero el nombre del proveedor; después, la clave."),
            new("3", "Quitar una clave", "Claves API", "ai keys remove <proveedor>", Danger: true),
            new("4", "Mostrar la clave de la API de IA", "Claves API"),
            new("0", "Regresar", " "),
        ];
        while (true)
        {
            switch (Ui.Choose("Claves API de proveedores", items))
            {
                case "1": d.AiKeysList(); break;
                case "2":
                    var provider = Ui.Ask("Proveedor (nvidia, gemini, openai, mistral…)").Trim().ToLowerInvariant();
                    if (provider.Length == 0) break;
                    if (Deployment.ProviderProblem(provider) is { } problem) { Ui.Warn(problem); break; }
                    var apiKey = Ui.Secret($"API key de {provider}");
                    var model = Deployment.HasDefaultModel(provider) ? null : Ui.Ask($"Modelo de {provider} (p. ej. gpt-4o-mini)");
                    d.AiKeyAdd(provider, apiKey, model);
                    break;
                case "3":
                    var rm = Ui.Ask("Proveedor a quitar").Trim().ToLowerInvariant();
                    if (rm.Length > 0 && Ui.Confirm($"¿Quitar la clave de {rm}?", danger: true)) d.AiKeyRemove(rm);
                    break;
                case "4":
                    Ui.Info(d.AiGatewayKey() is { } shown ? $"IA_API_KEY: {shown}" : "No hay IA_API_KEY: corre ai install.");
                    Ui.Info("Las claves de los proveedores no se pueden mostrar: OmniRoute solo las guarda cifradas (solo prefijo).");
                    break;
                default: return Outcome.Back;
            }
            Ui.Pause();
        }
    }
}
