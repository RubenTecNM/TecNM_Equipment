using TecnmCli;
using TecnmCli.Tui;
using Span = TecnmCli.Tui.Span;

namespace TecnmInventario.Api.Tests;

// Las vistas de tecnm son funciones (datos, tamaño, tiempo) → líneas: se prueban sin terminal.
public class CliScreenTests
{
    private static readonly AppInfo App = new("1.1.0", "abc1234", "SERVIDOR");
    private static readonly TimeSpan Still = TimeSpan.FromMinutes(1);

    private static StatusInfo Status(bool docker = true, bool healthy = true, string? backup = null) => new(
        Installed: true, DockerAvailable: docker, Healthy: healthy, WebUrl: "https://servidor.largo.ejemplo.edu.mx:6010", HealthUrl: "", Containers: [],
        CertificateDaysLeft: 800, LastBackup: backup, AiEnabled: true, AiHealthy: true, BackupScheduled: true,
        Services: [new("Pantallas", "https://servidor.largo.ejemplo.edu.mx:6010", healthy), new("Base de datos", "red interna de Docker", healthy)],
        PlanBackup: new(true, false, "todos los días 03:00 · próximo: mañana 03:00"), ContinuousBackup: new(true, false, "cada 10 min · último: hoy 18:40"));

    private static MenuModel Dashboard(StatusInfo? status) => new("Navegación", Menu.Main,
        (width, brief, now) => StatusDashboard.Lines(status, width, brief, now), () => "Estado", App);

    private static List<string> Text(IEnumerable<Span[]> lines) => lines.Select(l => string.Concat(l.Select(s => s.Text))).ToList();

    private static List<string> Frame(int selected, int width, int height, StatusInfo? status = null) =>
        Text(MenuView.Frame(Dashboard(status ?? Status()), selected, width, height, Still));

    [Fact]
    public void El_dashboard_cabe_en_cualquier_tamano_y_muestra_lo_elegido()
    {
        for (var width = 10; width <= 200; width += 5)
            for (var height = 3; height <= 60; height++)
                for (var selected = 0; selected < Menu.Main.Length; selected += 3)
                {
                    var frame = Frame(selected, width, height);
                    var where = $"{width}x{height}, opción {selected}";
                    Assert.True(frame.Count <= height, $"Se pasa de alto: {where}");
                    Assert.True(frame.All(l => l.Length < width), $"Se pasa de ancho: {where}");
                    Assert.True(frame.Count(l => l.Contains($"❯ {Menu.Main[selected].Key}")) == 1, $"No se ve lo elegido: {where}");
                }
    }

    [Fact]
    public void El_inicio_y_el_visor_caben_en_cualquier_tamano()
    {
        var lines = Enumerable.Range(0, 200).Select(i => new[] { new Span($"línea {i} {new string('x', i)}") }).ToList();
        for (var width = 10; width <= 200; width += 5)
            for (var height = 1; height <= 60; height++)
            {
                var splash = Text(SplashScreen.Frame(App, [("Docker", Health.Up), ("Servicios", Health.Checking)], width, height, Still));
                var viewer = Text(LogViewer.Frame("Estado y logs", ["Logs", "Estado"], 0, lines, 150, width - 1, height));
                foreach (var frame in new[] { splash, viewer })
                    Assert.True(frame.Count <= height && frame.All(l => l.Length < width), $"{width}x{height}");
            }
    }

    [Fact]
    public void El_chat_de_Tecsito_cabe_en_cualquier_tamano_y_siempre_muestra_lo_que_se_escribe()
    {
        var history = Enumerable.Range(0, 40).SelectMany(i => TecsitoChat.Said("Tecsito", $"respuesta {i} {new string('x', i * 5)}", Tone.Primary)).ToList();
        foreach (var mood in Enum.GetValues<TecsitoMood>())
            for (var width = 10; width <= 200; width += 5)
                for (var height = 1; height <= 60; height++)
                {
                    var up = int.MaxValue;
                    var frame = Text(TecsitoChat.Frame(history, new string('a', 400) + "Z", mood, "modelo", ref up, width, height, Still));
                    Assert.True(frame.Count <= height && frame.All(l => l.Length < width), $"{width}x{height}");
                    Assert.True(height < 2 || frame.Any(l => l.Contains("Z")), $"No se ve lo escrito: {width}x{height}");
                    Assert.InRange(up, 0, 10_000);
                }
    }

    [Fact]
    public void Tecsito_se_mueve_parpadea_y_no_cambia_de_tamano()
    {
        foreach (var mood in Enum.GetValues<TecsitoMood>())
        {
            var frames = Enumerable.Range(0, 100).Select(i => Text(TecsitoIcon.Lines(mood, TimeSpan.FromMilliseconds(i * 80)))).ToList();
            Assert.All(frames, f => Assert.True(f.Count == TecsitoIcon.Height && f.All(l => l.Length == TecsitoIcon.Width)));
            Assert.True(frames.Select(f => string.Concat(f)).Distinct().Count() >= 3, $"{mood} no se anima");
        }
    }

    [Fact]
    public void La_respuesta_de_Tecsito_llega_sin_secuencias_y_avisa_que_un_borrador_no_se_crea()
    {
        Assert.Equal(["Tecsito", "  Hay 3 laptops", "  - una", ""],
            TecsitoChat.Said("Tecsito", "Hay **3** \x1b[31mlaptops\n\n- una", Tone.Primary).Select(n => n.Text));

        var json = System.Text.Json.Nodes.JsonNode.Parse("""
            {"answer":"Listo","model":"m","steps":[{"tool":"buscar_activos","summary":"activos LAPTOP","error":null},
             {"tool":"proponer_ticket","summary":"borrador","error":null},{"tool":"x","summary":"No se pudo consultar","error":"sin permiso"}]}
            """);
        var reply = Deployment.TecsitoAnswer(json);
        Assert.Equal("Listo", reply.Answer);
        Assert.Equal(4, reply.Notes.Count);
        Assert.Contains("sin permiso", reply.Notes[2]);
        Assert.Contains("no se crea", reply.Notes[3]);
        Assert.DoesNotContain(Deployment.TecsitoAnswer(System.Text.Json.Nodes.JsonNode.Parse("""{"answer":"ok","steps":[{"tool":"proponer_ticket","error":"falló"}]}""")).Notes, n => n.Contains("borrador"));
    }

    [Theory]
    [InlineData(120, 30, "████████╗")]
    [InlineData(120, 24, "████████╗")]
    [InlineData(80, 24, "▀█▀ █▀▀")]
    public void Siempre_lleva_el_nombre_en_letras(int width, int height, string letters) =>
        Assert.Contains(Frame(0, width, height), l => l.Contains(letters));

    [Theory]
    [InlineData(120, 30)]
    [InlineData(80, 24)]
    public void El_destello_cruza_las_letras_sin_mover_nada_y_descansa(int width, int height)
    {
        List<Span[]> At(int ms) => MenuView.Frame(Dashboard(Status()), 0, width, height, TimeSpan.FromMilliseconds(ms));
        bool Shines(List<Span[]> frame) => frame.Any(l => l.Any(s => s.Tone == Tone.Shine));
        var (sweep, rest) = (At(1000), At(2500));
        Assert.True(Shines(sweep));
        Assert.False(Shines(rest));
        Assert.True(Shines(At(5000)));
        Assert.Equal(Text(rest), Text(sweep));
    }

    [Fact]
    public void Mover_la_seleccion_no_mueve_el_resto_de_la_pantalla()
    {
        var first = Frame(0, 120, 30);
        for (var selected = 1; selected < Menu.Main.Length; selected++)
        {
            var frame = Frame(selected, 120, 30);
            Assert.Equal(first.Count, frame.Count);
            // Cambian a lo más los dos renglones del menú y el panel de detalle.
            Assert.InRange(first.Zip(frame).Count(p => p.First != p.Second), 1, 7);
        }
    }

    [Fact]
    public void Menu_sin_teclas_repetidas_y_con_descripcion_en_todas()
    {
        Assert.Equal(Menu.Main.Length, Menu.Main.Select(i => i.Key).Distinct().Count());
        Assert.All(Menu.Main.Where(i => i.Key != "0"), i => Assert.False(string.IsNullOrEmpty(i.Description)));
    }

    [Fact]
    public void El_estado_solo_dice_lo_que_se_consulto()
    {
        Assert.All(StatusDashboard.Rows(null), r => Assert.Equal(Health.Checking, r.Health));
        var down = StatusDashboard.Rows(Status(docker: false, healthy: false));
        Assert.Equal(Health.Down, down.Single(r => r.Label == "Docker").Health);
        Assert.DoesNotContain(down, r => r.Value.Contains("en línea"));
        Assert.Equal("2026-12-09 00:53", StatusDashboard.Rows(Status(backup: "20261209-005356")).Single(r => r.Label == "Último respaldo").Value);
    }

    [Fact]
    public void Un_servicio_encendido_al_que_le_falta_algo_avisa_y_no_sale_en_verde()
    {
        var status = Status() with { Services = [new("Asistente IA", "http://127.0.0.1:20128", true, "encendido sin clave de proveedor: opción I")] };

        var row = StatusDashboard.Rows(status).Single(r => r.Label == "Asistente IA");

        Assert.Equal(Health.Warning, row.Health);
        Assert.Contains("sin clave", row.Value);
        Assert.Contains("sin clave", string.Join('\n', Text(StatusDashboard.Lines(status, 100, brief: true, Still))));
    }

    [Fact]
    public void Resumido_conserva_el_servicio_y_los_avisos()
    {
        var brief = string.Join('\n', Text(StatusDashboard.Lines(Status(), 100, brief: true, Still)));
        Assert.Contains("en línea", brief);
        Assert.Contains("ninguno", brief);
        Assert.DoesNotContain("Respaldo del plan", brief); // sano: no ocupa espacio en ventanas chicas
        Assert.DoesNotContain("Base de datos", brief);
    }

    [Fact]
    public void Los_logs_no_pueden_mandar_secuencias_a_la_terminal()
    {
        Assert.Equal("api  | rojo fin", Lines.Clean("api  | \x1b[31mrojo\x1b[0m fin\r\a"));
        Assert.Equal(Tone.Danger, LogViewer.LogLine("api-1 | fail: algo").Tone);
        Assert.Equal(Tone.Warning, LogViewer.LogLine("api-1 | warn: algo").Tone);
        Assert.Equal(Tone.Text, LogViewer.LogLine("web-1 | \"GET / HTTP/1.1\" 200").Tone);
    }

    [Fact]
    public void Los_pasos_se_detienen_en_el_primero_que_falla()
    {
        var ran = new List<string>();
        Assert.Equal("falló b", ProgressDisplay.Steps("Prueba", ["a", "b", "c"], s => { ran.Add(s); return s == "b" ? "falló b" : null; }));
        Assert.Equal(["a", "b"], ran);
    }

    [Fact]
    public void Esperar_termina_por_exito_por_tiempo_o_porque_ya_no_tiene_caso()
    {
        var tries = 0;
        var (soon, never) = (TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(30));
        Assert.True(ProgressDisplay.WaitFor("", () => ++tries == 3, TimeSpan.FromSeconds(10), soon));
        Assert.False(ProgressDisplay.WaitFor("", () => false, never, soon));
        Assert.False(ProgressDisplay.WaitFor("", () => false, TimeSpan.FromMinutes(5), soon, giveUp: () => true));
    }
}
