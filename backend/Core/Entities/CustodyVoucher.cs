namespace TecnmInventario.Api.Core.Entities;

/// <summary>
/// Vale de resguardo de una asignación (tabla custody_vouchers, scripts/add-custody-vouchers.sql).
/// Histórico: sin soft delete. Mapeo manual en TecnmInventarioDbContext.Custom.cs.
/// </summary>
public partial class CustodyVoucher
{
    public long CustodyVoucherId { get; set; }

    public long AssetAssignmentId { get; set; }

    public string Reason { get; set; } = null!;

    public string Status { get; set; } = null!;

    /// <summary>jsonb: lo que dice el vale, congelado al generarlo.</summary>
    public string ContentSnapshot { get; set; } = null!;

    public long? PreviousVoucherId { get; set; }

    public DateTime GeneratedAt { get; set; }

    public string? SignMethod { get; set; }

    public string? SignChannel { get; set; }

    public long? WitnessedBy { get; set; }

    public DateTime? SignedAt { get; set; }

    public long? DocumentId { get; set; }

    public string? FileSha256 { get; set; }

    public DateTime? ClosedAt { get; set; }

    public DateTime CreatedAt { get; set; }

    public long? CreatedBy { get; set; }

    public DateTime UpdatedAt { get; set; }

    public long? UpdatedBy { get; set; }

    public int Version { get; set; }

    public virtual AssetAssignment AssetAssignment { get; set; } = null!;

    public virtual AppUser? WitnessedByNavigation { get; set; }
}
