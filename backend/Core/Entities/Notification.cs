namespace TecnmInventario.Api.Core.Entities;

/// <summary>
/// Aviso por usuario (tabla notifications, scripts/add-notifications.sql).
/// Mapeo manual en TecnmInventarioDbContext.Custom.cs: no es parte del scaffold.
/// </summary>
public partial class Notification
{
    public long NotificationId { get; set; }

    public long UserId { get; set; }

    public string Type { get; set; } = null!;

    public string Title { get; set; } = null!;

    public string? Body { get; set; }

    public string? Link { get; set; }

    public string? EntityType { get; set; }

    public long? EntityId { get; set; }

    public string? DedupeKey { get; set; }

    public DateTime? ReadAt { get; set; }

    public DateTime CreatedAt { get; set; }

    public long? CreatedBy { get; set; }

    public DateTime UpdatedAt { get; set; }

    public long? UpdatedBy { get; set; }

    public bool IsActive { get; set; } = true;

    public bool IsDeleted { get; set; }

    public DateTime? DeletedAt { get; set; }

    public long? DeletedBy { get; set; }

    public int Version { get; set; }

    public virtual AppUser User { get; set; } = null!;
}
