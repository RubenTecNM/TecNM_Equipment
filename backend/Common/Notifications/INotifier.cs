namespace TecnmInventario.Api.Common.Notifications;

/// <summary>
/// Crea avisos en notifications dentro de la transacción actual y empuja el toque
/// { unread } por SignalR después del commit. Nunca rompe la operación de negocio.
/// </summary>
public interface INotifier
{
    /// <summary>
    /// Calcula destinatarios e inserta sus filas en el DbContext actual (guarda con SaveChanges
    /// dentro de la transacción en curso). Devuelve los destinatarios avisados. Cuando la
    /// transacción la administra TransactionRunner, el toque se registra en OnCommit; cuando el
    /// servicio abrió su propia transacción (ownTransaction = true) debe llamar a NudgeAsync
    /// después de su CommitAsync.
    /// </summary>
    Task<IReadOnlyList<long>> AddAsync(
        string type, NotificationContext ctx, string title, string? body, string? link,
        CancellationToken ct, bool ownTransaction = false);

    /// <summary>"Vale pendiente de firma" al resguardante: mismo aviso al asignar, al cambiar piezas o al generarlo.</summary>
    Task<IReadOnlyList<long>> AddVoucherPendingAsync(
        long voucherId, long? actorId, CancellationToken ct, bool ownTransaction = false)
        => AddAsync(
            NotificationTypes.VoucherPending,
            new NotificationContext(actorId, VoucherId: voucherId),
            "Vale de resguardo pendiente de firma",
            "Firma tu vale para confirmar el equipo que tienes asignado.",
            "/my-assets", ct, ownTransaction);

    /// <summary>Empuja un toque { unread } a los usuarios indicados (para transacciones propias).</summary>
    Task NudgeAsync(IEnumerable<long> userIds, CancellationToken ct);

    /// <summary>
    /// Inserta un aviso para una lista explícita de destinatarios (revisor horario).
    /// Respeta dedupe_key: si ya existe para el usuario, no lo repite. Devuelve cuántos agregó.
    /// </summary>
    Task<int> AddForUsersAsync(
        IEnumerable<long> userIds, string type, string title, string? body, string? link,
        string? entityType, long? entityId, string? dedupeKey, CancellationToken ct);
}
