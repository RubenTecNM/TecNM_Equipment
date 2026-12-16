using System.Globalization;

namespace TecnmCli.Tui;

/// <summary>Panel de estado. Solo muestra lo que devolvió la última consulta real; mientras no hay una, "consultando".</summary>
internal static class StatusDashboard
{
    private const int LabelWidth = 21;

    internal sealed record Row(Health Health, string Label, string Value);

    public static List<Row> Rows(StatusInfo? s)
    {
        if (s is null) return [new(Health.Checking, "Servicio", "consultando…"), new(Health.Checking, "Docker", "consultando…")];
        return
        [
            !s.DockerAvailable ? new(Health.Down, "Servicio", "sin datos: Docker no responde")
                : !s.Installed ? new(Health.Warning, "Servicio", "no instalado: opción 9")
                : s.Healthy ? new(Health.Up, "Servicio", "en línea") : new(Health.Down, "Servicio", "detenido o sin responder"),
            s.DockerAvailable ? new(Health.Up, "Docker", "conectado") : new(Health.Down, "Docker", "no responde: inícialo"),
            .. s.Services.Select(v => v.Warning is { } w ? new Row(Health.Warning, v.Name, w) : new Row(v.Running ? Health.Up : Health.Off, v.Name, v.Running ? v.Where : "apagado")),
            s.CertificateDaysLeft is not { } days ? new(Health.Off, "Certificado", "no hay")
                : new(days < 30 ? Health.Warning : Health.Up, "Certificado", days < 0 ? "vencido" : $"vence en {days} días"),
            s.LastBackup is null ? new(s.Installed ? Health.Warning : Health.Off, "Último respaldo", "ninguno")
                : new(s.BackupWarnings is { Count: > 0 } ? Health.Warning : Health.Up, "Último respaldo", BackupDashboard.Date(s.LastBackup)),
            // La tarea de Windows o cron solo despierta cada hora a ver si toca algo: lo que importa es cuándo toca.
            .. !s.BackupScheduled ? [new(s.Installed ? Health.Warning : Health.Off, "Respaldo del plan", "no programado: opción P")]
                : s.PlanBackup is { } b ? [Backup("Respaldo del plan", b)] : Array.Empty<Row>(),
            .. s.ContinuousBackup is { } c ? [Backup("Respaldo continuo", c)] : Array.Empty<Row>(),
            // Avisos del panel de respaldos (sin punto, copia atrasada, prueba, dañados, limpieza).
            .. (s.BackupWarnings ?? []).Select(w => new Row(Health.Warning, "Aviso de respaldo", w)),
        ];
    }

    private static Row Backup(string label, BackupLine b) =>
        new(b.Aviso ? Health.Warning : b.Activo ? Health.Up : Health.Off, label, b.Texto);

    /// <param name="brief">Solo el servicio y lo que pide atención (ventanas chicas).</param>
    public static List<Span[]> Lines(StatusInfo? status, int width, bool brief, TimeSpan now)
    {
        var lines = new List<Span[]>();
        foreach (var (row, i) in Rows(status).Select((r, i) => (r, i)))
        {
            if (brief && i > 0 && row.Health is not (Health.Warning or Health.Down)) continue;
            var value = brief && i == 0 && status is { Healthy: true } ? $"{row.Value}  {status.WebUrl}" : row.Value;
            Span[] label = [StatusIndicator.Dot(row.Health, now, pulse: i == 0), new Span($" {row.Label.PadRight(LabelWidth)}", Tone.Muted)];
            // Una dirección larga baja completa a su propio renglón en vez de cortarse.
            if (Tui.Lines.Length(label) + value.Length <= width) lines.Add([.. label, new Span(value, StatusIndicator.ValueTone(row.Health))]);
            else
            {
                lines.Add(label);
                lines.AddRange(Tui.Lines.Wrap($"  {value}", width).Select(l => new[] { new Span(l, StatusIndicator.ValueTone(row.Health)) }));
            }
        }
        return lines;
    }
}

/// <summary>
/// Vuelve a consultar el estado en segundo plano mientras el dashboard está abierto. Al cerrarlo espera la consulta en curso
/// (con tope) para que no lea .env.prod mientras una operación lo escribe.
/// </summary>
internal sealed class StatusMonitor : IDisposable
{
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(8);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private volatile Reading? _last;

    private sealed record Reading(StatusInfo? Status, DateTime At);

    public StatusMonitor(Func<StatusInfo> read, StatusInfo? first = null)
    {
        if (first is not null) _last = new Reading(first, DateTime.Now);
        _loop = Task.Run(async () =>
        {
            if (first is not null) await Task.Delay(Every, _stop.Token);
            while (!_stop.IsCancellationRequested)
            {
                // Una lectura fallida (archivo ocupado) no tira el menú: se vuelve a "consultando" y se reintenta.
                try { _last = new Reading(read(), DateTime.Now); }
                catch (Exception) { _last = null; }
                await Task.Delay(Every, _stop.Token);
            }
        });
    }

    public StatusInfo? Current => _last?.Status;

    public string Title => _last is { } r ? string.Create(CultureInfo.InvariantCulture, $"Estado · hace {(int)(DateTime.Now - r.At).TotalSeconds} s") : "Estado";

    public void Dispose()
    {
        _stop.Cancel();
        try { _loop.Wait(TimeSpan.FromSeconds(5)); }
        catch (AggregateException ex) when (ex.InnerException is OperationCanceledException) { }
    }
}
