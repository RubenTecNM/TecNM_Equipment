namespace TecnmCli.Backups;

/// <summary>Job: punto|sync|verify|test-restore|gc|continuo. Outcome: hecho|sin-cambios|pospuesto|omitido|pendiente|error|dañado.</summary>
internal sealed record HistoryEntry(DateTimeOffset At, string Job, string Outcome, string? PointId, string? Detail, double? CpuSeconds, long? Bytes)
{
    /// <summary>Motivo para el historial: algunas excepciones traen el mensaje vacío y quedaba un "error" sin explicación.</summary>
    public static string Why(Exception e) => !string.IsNullOrWhiteSpace(e.Message) ? e.Message
        : $"{e.GetType().Name} sin mensaje{(e.TargetSite is { } m ? $", en {m.DeclaringType?.Name}.{m.Name}" : "")}{(e.InnerException is { } i ? $" ({Why(i)})" : "")}";
}

/// <summary>Historial en JSON Lines: una línea por corrida; las líneas que no parsean (corte a medias) se ignoran.</summary>
internal sealed class BackupHistory(string path)
{
    public void Append(HistoryEntry e) => JsonLines.Append(path, e);

    public IReadOnlyList<HistoryEntry> Read() => JsonLines.Read<HistoryEntry>(path, e => e.Job is not null && e.Outcome is not null);
}
