namespace TecnmInventario.Api.Modules.Tickets;

public sealed class TicketOptions
{
    public const string SectionName = "Tickets";

    /// <summary>Días que un ticket RESUELTO espera la confirmación del usuario antes de cerrarse solo.</summary>
    public int AutoCloseDays { get; set; } = 3;

    /// <summary>Tickets que un solicitante sin tickets.manage puede levantar en 24 horas; 0 = sin límite.</summary>
    public int MaxPerUserPerDay { get; set; } = 10;
}
