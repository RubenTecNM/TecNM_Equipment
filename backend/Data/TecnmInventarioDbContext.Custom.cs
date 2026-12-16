using Microsoft.EntityFrameworkCore;
using TecnmInventario.Api.Core.Entities;

namespace TecnmInventario.Api.Data;

public partial class TecnmInventarioDbContext
{
    // Tablas de sesión (scripts/add-auth-sessions.sql). Se mapean aquí, no en el
    // archivo generado, para no editar el scaffold. Si se vuelve a hacer scaffold
    // con estas tablas, excluirlas (-t) o borrar este mapeo para no duplicarlo.
    public virtual DbSet<RefreshToken> RefreshTokens { get; set; }

    public virtual DbSet<CliAuthCode> CliAuthCodes { get; set; }

    // Correo saliente (scripts/add-mail-outbox.sql).
    public virtual DbSet<MailOutbox> MailOutbox { get; set; }

    public virtual DbSet<CustodyVoucher> CustodyVouchers { get; set; }

    public virtual DbSet<UserExternalLogin> UserExternalLogins { get; set; }

    // Mesa de ayuda (scripts/add-tickets.sql). Mismo criterio que arriba:
    // mapeo a mano, fuera del archivo generado.
    public virtual DbSet<Ticket> Tickets { get; set; }

    public virtual DbSet<TicketComment> TicketComments { get; set; }

    public virtual DbSet<TicketCategory> TicketCategories { get; set; }

    // Notificaciones (scripts/add-notifications.sql). Mapeo a mano, fuera del scaffold.
    public virtual DbSet<Notification> Notifications { get; set; }

    // Vistas de línea de tiempo y funciones de bloqueo (scripts/add-timeline-views-and-row-locks.sql).
    public virtual DbSet<AssetTimelineRef> AssetTimelineRefs { get; set; }

    public virtual DbSet<IncidentTimelineRef> IncidentTimelineRefs { get; set; }

    public IQueryable<LockedAssetRowResult> LockAssetRow(long assetId)
        => FromExpression(() => LockAssetRow(assetId));

    public IQueryable<LockedLicenseRow> LockSoftwareLicense(long licenseId)
        => FromExpression(() => LockSoftwareLicense(licenseId));

    // Permisos delegados (scripts/add-user-permission-grants.sql). Mismo criterio: fuera del scaffold.
    // El filtro "SoftDelete" lo pone ConfigureSoftDeleteFilters (tiene IsDeleted).
    public virtual DbSet<UserPermissionGrant> UserPermissionGrants { get; set; }

    // Entidades con is_deleted pendientes de recibir el filtro "SoftDelete".
    // Vacía desde la fase 4d: AppUser y Permission ya tienen el filtro (H2);
    // Role está exento a propósito (ver SoftDeleteExemptSecurity).
    // ⚠ No eliminar esta lista hasta que todos los filtros estén aplicados.
    public static readonly IReadOnlySet<string> SoftDeletePendingPhase =
        new HashSet<string>(StringComparer.Ordinal);

    // H1 (fase 4d.2): Role queda exento del filtro global, igual que los
    // catálogos de SoftDeleteExemptCatalogs. AppUser.RoleId -> Role es una FK
    // requerida y no existe endpoint que borre roles; con el filtro activo,
    // un rol borrado por SQL directo haría desaparecer ENTERA la fila de
    // cualquier usuario con ese rol en toda consulta que navegue u.Role
    // (login -> "credenciales inválidas" aunque sean correctas; GetUsers,
    // refresh y GetMe con el mismo problema). La autorización sigue cerrada
    // sin el filtro: RolePermissionService ya excluye roles borrados con un
    // Where(!r.IsDeleted) explícito (no depende de este filtro global).
    // Consecuencia aceptada: un usuario activo con rol borrado se autentica
    // pero recibe 403 en todo endpoint con permiso.
    public static readonly IReadOnlySet<string> SoftDeleteExemptSecurity =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "Role",
        };

    // F1 (fase 4c.3, decisión opción B): catálogos que NUNCA llevan filtro
    // global "SoftDelete", a diferencia de SoftDeletePendingPhase (que es
    // temporal). Las 15 originales son el extremo requerido de una FK de Asset,
    // Incident, Location u otra entidad operativa: con filtro global, un
    // catálogo borrado lógicamente convertiría el Include/Select en INNER
    // JOIN y haría desaparecer filas activas de listados y escrituras
    // (ver Guardian_RelacionesRequeridasHaciaPrincipalesConSoftDelete). No
    // existen endpoints que los borren hoy. F2: un catálogo borrado
    // lógicamente deja de ofrecerse para registros nuevos (los validadores
    // ya comprueban "!IsDeleted") pero los registros existentes lo siguen
    // mostrando con su nombre, sin excepción.
    public static readonly IReadOnlySet<string> SoftDeleteExemptCatalogs =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "AssetStatus",
            "AssetType",
            "AssignmentType",
            "ComponentType",
            "DisposalReason",
            "IncidentPriority",
            "IncidentStatus",
            "IncidentType",
            "LicenseType",
            "LocationType",
            "MaintenanceType",
            // 3FN (normalize-3nf.sql): Asset.ModelId es REQUERIDA; un modelo borrado
            // sigue identificando tipo y fabricante de sus equipos.
            "Model",
            "MovementReason",
            "RelationType",
            "Service",
            "SoftwareType",
            // Mesa de ayuda (merge con Ero-2): Ticket.TicketCategoryId es una FK
            // REQUERIDA; con filtro global, una categoría borrada por SQL haría
            // desaparecer sus tickets de listados, detalle y estadísticas. No
            // existe endpoint que borre categorías, y los combos y el validador
            // ya filtran "!IsDeleted" a mano (GetCatalogsHandler, AiCatalog,
            // CreateTicketHandler), igual que el resto de catálogos (F2).
            "TicketCategory",
        };

    partial void OnModelCreatingPartial(ModelBuilder modelBuilder)
    {
        // Los filtros de soft-delete viven aquí y sobreviven a un re-scaffold
        // del archivo generado (TecnmInventarioDbContext.cs).
        ConfigureSoftDeleteFilters(modelBuilder);

        modelBuilder.Entity<AssetTimelineRef>(e =>
        {
            e.HasNoKey().ToView("v_asset_timeline_refs", "inventario");
            e.Property(x => x.AuditLogId).HasColumnName("audit_log_id");
            e.Property(x => x.AssetKey).HasColumnName("asset_key");
        });
        modelBuilder.Entity<IncidentTimelineRef>(e =>
        {
            e.HasNoKey().ToView("v_incident_timeline_refs", "inventario");
            e.Property(x => x.AuditLogId).HasColumnName("audit_log_id");
            e.Property(x => x.IncidentKey).HasColumnName("incident_key");
        });
        modelBuilder.Entity<LockedAssetRowResult>(e =>
        {
            e.HasNoKey().ToView(null);
            e.Property(x => x.AssetId).HasColumnName("asset_id");
            e.Property(x => x.AssetStatusId).HasColumnName("asset_status_id");
            e.Property(x => x.AssetStatusCode).HasColumnName("asset_status_code");
            e.Property(x => x.Version).HasColumnName("version");
        });
        modelBuilder.Entity<LockedLicenseRow>(e =>
        {
            e.HasNoKey().ToView(null);
            e.Property(x => x.LicenseId).HasColumnName("license_id");
        });
        modelBuilder.HasDbFunction(typeof(TecnmInventarioDbContext).GetMethod(nameof(LockAssetRow), [typeof(long)])!)
            .HasName("lock_asset_row").HasSchema("inventario");
        modelBuilder.HasDbFunction(typeof(TecnmInventarioDbContext).GetMethod(nameof(LockSoftwareLicense), [typeof(long)])!)
            .HasName("lock_software_license").HasSchema("inventario");


        // asset_os_history es historial (varias filas por activo). El scaffold la mapeó uno a uno por el
        // índice único parcial ux_current_asset_os_v2 (solo el vigente); con uno a uno, EF cortaría el
        // anterior al agregar otro. Se quita la navegación inversa y queda muchos a uno.
        modelBuilder.Entity<Asset>().Ignore(a => a.AssetOsHistory);
        modelBuilder.Entity<AssetOsHistory>()
            .HasOne(d => d.Asset).WithMany()
            .HasForeignKey(d => d.AssetId)
            .OnDelete(DeleteBehavior.ClientSetNull)
            .HasConstraintName("asset_os_history_asset_id_fkey");

        // Licencia asignada a una persona (scripts/add-license-user-assignments.sql).
        modelBuilder.Entity<SoftwareLicenseAssignment>(entity =>
        {
            entity.Property(e => e.UserId).HasColumnName("user_id");
            entity.HasOne(e => e.User).WithMany()
                .HasForeignKey(e => e.UserId)
                .OnDelete(DeleteBehavior.ClientSetNull)
                .HasConstraintName("software_license_assignments_user_id_fkey");
        });

        // Columnas agregadas por scripts/add-inventory-counts.sql (fuera del scaffold).
        modelBuilder.Entity<InventorySession>(entity =>
        {
            entity.Property(e => e.LocationId).HasColumnName("location_id");
            entity.HasOne(e => e.Location).WithMany()
                .HasForeignKey(e => e.LocationId)
                .OnDelete(DeleteBehavior.ClientSetNull);
        });

        modelBuilder.Entity<InventoryRecord>(entity =>
        {
            entity.Property(e => e.ExpectedLocationId).HasColumnName("expected_location_id");
            entity.Property(e => e.CheckedAt).HasColumnName("checked_at");
            entity.Property(e => e.CheckedBy).HasColumnName("checked_by");
            entity.Property(e => e.Adjustment).HasMaxLength(20).HasColumnName("adjustment");
            entity.Property(e => e.AdjustedAt).HasColumnName("adjusted_at");
            entity.Property(e => e.AdjustedBy).HasColumnName("adjusted_by");
            entity.Property(e => e.IncidentId).HasColumnName("incident_id");
            entity.HasOne(e => e.ExpectedLocation).WithMany()
                .HasForeignKey(e => e.ExpectedLocationId)
                .OnDelete(DeleteBehavior.ClientSetNull);
        });

        modelBuilder.Entity<Notification>(entity =>
        {
            entity.HasKey(e => e.NotificationId);
            entity.ToTable("notifications", "inventario");

            entity.Property(e => e.NotificationId).UseIdentityAlwaysColumn().HasColumnName("notification_id");
            entity.Property(e => e.UserId).HasColumnName("user_id");
            entity.Property(e => e.Type).HasMaxLength(40).HasColumnName("type");
            entity.Property(e => e.Title).HasMaxLength(160).HasColumnName("title");
            entity.Property(e => e.Body).HasMaxLength(500).HasColumnName("body");
            entity.Property(e => e.Link).HasMaxLength(300).HasColumnName("link");
            entity.Property(e => e.EntityType).HasMaxLength(40).HasColumnName("entity_type");
            entity.Property(e => e.EntityId).HasColumnName("entity_id");
            entity.Property(e => e.DedupeKey).HasMaxLength(120).HasColumnName("dedupe_key");
            entity.Property(e => e.ReadAt).HasColumnName("read_at");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()").HasColumnName("created_at");
            entity.Property(e => e.CreatedBy).HasColumnName("created_by");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("now()").HasColumnName("updated_at");
            entity.Property(e => e.UpdatedBy).HasColumnName("updated_by");
            entity.Property(e => e.IsActive).HasDefaultValue(true).HasColumnName("is_active");
            entity.Property(e => e.IsDeleted).HasColumnName("is_deleted");
            entity.Property(e => e.DeletedAt).HasColumnName("deleted_at");
            entity.Property(e => e.DeletedBy).HasColumnName("deleted_by");
            entity.Property(e => e.Version).HasDefaultValue(1).HasColumnName("version");

            entity.HasOne(e => e.User).WithMany()
                .HasForeignKey(e => e.UserId)
                .OnDelete(DeleteBehavior.ClientSetNull)
                .HasConstraintName("notifications_user_id_fkey");
        });

        modelBuilder.Entity<TicketCategory>(entity =>
        {
            entity.HasKey(e => e.TicketCategoryId);
            entity.ToTable("ticket_categories", "inventario");

            entity.HasIndex(e => e.Code).IsUnique();

            entity.Property(e => e.TicketCategoryId).UseIdentityAlwaysColumn().HasColumnName("ticket_category_id");
            entity.Property(e => e.Code).HasMaxLength(40).HasColumnName("code");
            entity.Property(e => e.Name).HasMaxLength(120).HasColumnName("name");
            entity.Property(e => e.Description).HasColumnName("description");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()").HasColumnName("created_at");
            entity.Property(e => e.CreatedBy).HasColumnName("created_by");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("now()").HasColumnName("updated_at");
            entity.Property(e => e.UpdatedBy).HasColumnName("updated_by");
            entity.Property(e => e.IsDeleted).HasColumnName("is_deleted");
            entity.Property(e => e.DeletedAt).HasColumnName("deleted_at");
            entity.Property(e => e.DeletedBy).HasColumnName("deleted_by");
            entity.Property(e => e.Version).HasDefaultValue(1).HasColumnName("version");
        });

        modelBuilder.Entity<Ticket>(entity =>
        {
            entity.HasKey(e => e.TicketId);
            entity.ToTable("tickets", "inventario");

            entity.Property(e => e.TicketId).UseIdentityAlwaysColumn().HasColumnName("ticket_id");
            entity.Property(e => e.RequesterId).HasColumnName("requester_id");
            entity.Property(e => e.AssignedTo).HasColumnName("assigned_to");
            entity.Property(e => e.TicketCategoryId).HasColumnName("ticket_category_id");
            entity.Property(e => e.IncidentPriorityId).HasColumnName("incident_priority_id");
            entity.Property(e => e.Status).HasMaxLength(20).HasColumnName("status");
            entity.Property(e => e.AssetId).HasColumnName("asset_id");
            entity.Property(e => e.LocationId).HasColumnName("location_id");
            entity.Property(e => e.IncidentId).HasColumnName("incident_id");
            entity.Property(e => e.Title).HasMaxLength(200).HasColumnName("title");
            entity.Property(e => e.Description).HasColumnName("description");
            entity.Property(e => e.Resolution).HasColumnName("resolution");
            entity.Property(e => e.ResolvedAt).HasColumnName("resolved_at");
            entity.Property(e => e.ClosedAt).HasColumnName("closed_at");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()").HasColumnName("created_at");
            entity.Property(e => e.CreatedBy).HasColumnName("created_by");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("now()").HasColumnName("updated_at");
            entity.Property(e => e.UpdatedBy).HasColumnName("updated_by");
            entity.Property(e => e.Version).HasDefaultValue(1).HasColumnName("version");

            entity.HasOne(e => e.Requester).WithMany()
                .HasForeignKey(e => e.RequesterId)
                .OnDelete(DeleteBehavior.ClientSetNull);
            entity.HasOne(e => e.AssignedToNavigation).WithMany()
                .HasForeignKey(e => e.AssignedTo)
                .OnDelete(DeleteBehavior.ClientSetNull);
            entity.HasOne(e => e.TicketCategory).WithMany()
                .HasForeignKey(e => e.TicketCategoryId)
                .OnDelete(DeleteBehavior.ClientSetNull);
            entity.HasOne(e => e.IncidentPriority).WithMany()
                .HasForeignKey(e => e.IncidentPriorityId)
                .OnDelete(DeleteBehavior.ClientSetNull);
            entity.HasOne(e => e.Asset).WithMany()
                .HasForeignKey(e => e.AssetId)
                .OnDelete(DeleteBehavior.ClientSetNull);
            entity.HasOne(e => e.Location).WithMany()
                .HasForeignKey(e => e.LocationId)
                .OnDelete(DeleteBehavior.ClientSetNull);
            entity.HasOne(e => e.Incident).WithMany()
                .HasForeignKey(e => e.IncidentId)
                .OnDelete(DeleteBehavior.ClientSetNull);
        });

        modelBuilder.Entity<TicketComment>(entity =>
        {
            entity.HasKey(e => e.TicketCommentId);
            entity.ToTable("ticket_comments", "inventario");

            entity.Property(e => e.TicketCommentId).UseIdentityAlwaysColumn().HasColumnName("ticket_comment_id");
            entity.Property(e => e.TicketId).HasColumnName("ticket_id");
            entity.Property(e => e.AuthorId).HasColumnName("author_id");
            entity.Property(e => e.Body).HasColumnName("body");
            entity.Property(e => e.IsInternal).HasColumnName("is_internal");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()").HasColumnName("created_at");

            entity.HasOne(e => e.Ticket).WithMany(t => t.Comments)
                .HasForeignKey(e => e.TicketId)
                .OnDelete(DeleteBehavior.ClientSetNull);
            entity.HasOne(e => e.Author).WithMany()
                .HasForeignKey(e => e.AuthorId)
                .OnDelete(DeleteBehavior.ClientSetNull);
        });

        modelBuilder.Entity<CliAuthCode>(entity =>
        {
            entity.HasKey(e => e.CliAuthCodeId);
            entity.ToTable("cli_auth_codes", "inventario");

            entity.HasIndex(e => e.CodeHash).IsUnique();

            entity.Property(e => e.CliAuthCodeId).UseIdentityAlwaysColumn().HasColumnName("cli_auth_code_id");
            entity.Property(e => e.UserId).HasColumnName("user_id");
            entity.Property(e => e.CodeHash).HasMaxLength(64).IsFixedLength().HasColumnName("code_hash");
            entity.Property(e => e.ExpiresAt).HasColumnName("expires_at");
            entity.Property(e => e.UsedAt).HasColumnName("used_at");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()").HasColumnName("created_at");
        });

        modelBuilder.Entity<MailOutbox>(entity =>
        {
            entity.HasKey(e => e.MailOutboxId);
            entity.ToTable("mail_outbox", "inventario");

            entity.Property(e => e.MailOutboxId).UseIdentityAlwaysColumn().HasColumnName("mail_outbox_id");
            entity.Property(e => e.ToAddress).HasMaxLength(254).HasColumnName("to_address");
            entity.Property(e => e.Subject).HasMaxLength(200).HasColumnName("subject");
            entity.Property(e => e.Body).HasColumnName("body");
            entity.Property(e => e.Attempts).HasColumnName("attempts");
            entity.Property(e => e.NextAttemptAt).HasColumnName("next_attempt_at");
            entity.Property(e => e.SentAt).HasColumnName("sent_at");
            entity.Property(e => e.LastError).HasMaxLength(500).HasColumnName("last_error");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()").HasColumnName("created_at");
        });

        modelBuilder.Entity<CustodyVoucher>(entity =>
        {
            entity.HasKey(e => e.CustodyVoucherId);
            entity.ToTable("custody_vouchers", "inventario");

            entity.Property(e => e.CustodyVoucherId).UseIdentityAlwaysColumn().HasColumnName("custody_voucher_id");
            entity.Property(e => e.AssetAssignmentId).HasColumnName("asset_assignment_id");
            entity.Property(e => e.Reason).HasMaxLength(30).HasColumnName("reason");
            entity.Property(e => e.Status).HasMaxLength(20).HasColumnName("status");
            entity.Property(e => e.ContentSnapshot).HasColumnType("jsonb").HasColumnName("content_snapshot");
            entity.Property(e => e.PreviousVoucherId).HasColumnName("previous_voucher_id");
            entity.Property(e => e.GeneratedAt).HasColumnName("generated_at");
            entity.Property(e => e.SignMethod).HasMaxLength(10).HasColumnName("sign_method");
            entity.Property(e => e.SignChannel).HasMaxLength(20).HasColumnName("sign_channel");
            entity.Property(e => e.WitnessedBy).HasColumnName("witnessed_by");
            entity.Property(e => e.SignedAt).HasColumnName("signed_at");
            entity.Property(e => e.DocumentId).HasColumnName("document_id");
            entity.Property(e => e.FileSha256).HasMaxLength(64).IsFixedLength().HasColumnName("file_sha256");
            entity.Property(e => e.ClosedAt).HasColumnName("closed_at");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()").HasColumnName("created_at");
            entity.Property(e => e.CreatedBy).HasColumnName("created_by");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("now()").HasColumnName("updated_at");
            entity.Property(e => e.UpdatedBy).HasColumnName("updated_by");
            entity.Property(e => e.Version).HasDefaultValue(1).HasColumnName("version");

            entity.HasOne(e => e.AssetAssignment).WithMany()
                .HasForeignKey(e => e.AssetAssignmentId)
                .OnDelete(DeleteBehavior.ClientSetNull)
                .HasConstraintName("fk_custody_vouchers_assignment");
            entity.HasOne(e => e.WitnessedByNavigation).WithMany()
                .HasForeignKey(e => e.WitnessedBy)
                .OnDelete(DeleteBehavior.ClientSetNull)
                .HasConstraintName("fk_custody_vouchers_witnessed_by");
        });

        modelBuilder.Entity<RefreshToken>(entity =>
        {
            entity.HasKey(e => e.RefreshTokenId);
            entity.ToTable("refresh_tokens", "inventario");

            entity.HasIndex(e => e.TokenHash).IsUnique();

            entity.Property(e => e.RefreshTokenId).UseIdentityAlwaysColumn().HasColumnName("refresh_token_id");
            entity.Property(e => e.UserId).HasColumnName("user_id");
            entity.Property(e => e.TokenHash).HasMaxLength(64).IsFixedLength().HasColumnName("token_hash");
            entity.Property(e => e.FamilyId).HasColumnName("family_id");
            entity.Property(e => e.ExpiresAt).HasColumnName("expires_at");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()").HasColumnName("created_at");
            entity.Property(e => e.RevokedAt).HasColumnName("revoked_at");
            entity.Property(e => e.ReplacedById).HasColumnName("replaced_by_id");
            entity.Property(e => e.CreatedIp).HasColumnName("created_ip");
            entity.Property(e => e.UserAgent).HasMaxLength(512).HasColumnName("user_agent");
            entity.Property(e => e.CentralSessionId).HasColumnName("central_session_id");
            entity.Property(e => e.CentralSessionExpiresAt).HasColumnName("central_session_expires_at");

            entity.HasOne(e => e.User).WithMany()
                .HasForeignKey(e => e.UserId)
                .OnDelete(DeleteBehavior.ClientSetNull);
        });

        modelBuilder.Entity<UserExternalLogin>(entity =>
        {
            entity.HasKey(e => e.UserExternalLoginId);
            entity.ToTable("user_external_logins", "inventario");

            entity.HasIndex(e => new { e.Provider, e.Subject }).IsUnique();
            entity.HasIndex(e => new { e.UserId, e.Provider }).IsUnique();

            entity.Property(e => e.UserExternalLoginId).UseIdentityAlwaysColumn().HasColumnName("user_external_login_id");
            entity.Property(e => e.UserId).HasColumnName("user_id");
            entity.Property(e => e.Provider).HasMaxLength(20).HasColumnName("provider");
            entity.Property(e => e.Subject).HasMaxLength(255).HasColumnName("subject");
            entity.Property(e => e.Email).HasMaxLength(254).HasColumnName("email");
            entity.Property(e => e.LinkedAt).HasDefaultValueSql("now()").HasColumnName("linked_at");

            entity.HasOne(e => e.User).WithMany()
                .HasForeignKey(e => e.UserId)
                .OnDelete(DeleteBehavior.ClientSetNull);
        });

        modelBuilder.Entity<UserPermissionGrant>(entity =>
        {
            entity.HasKey(e => e.UserPermissionGrantId);
            entity.ToTable("user_permission_grants", "inventario");

            entity.Property(e => e.UserPermissionGrantId).UseIdentityAlwaysColumn().HasColumnName("user_permission_grant_id");
            entity.Property(e => e.UserId).HasColumnName("user_id");
            entity.Property(e => e.PermissionId).HasColumnName("permission_id");
            entity.Property(e => e.ExpiresAt).HasColumnName("expires_at");
            entity.Property(e => e.Notes).HasMaxLength(300).HasColumnName("notes");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()").HasColumnName("created_at");
            entity.Property(e => e.CreatedBy).HasColumnName("created_by");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("now()").HasColumnName("updated_at");
            entity.Property(e => e.UpdatedBy).HasColumnName("updated_by");
            entity.Property(e => e.IsDeleted).HasDefaultValue(false).HasColumnName("is_deleted");
            entity.Property(e => e.DeletedAt).HasColumnName("deleted_at");
            entity.Property(e => e.DeletedBy).HasColumnName("deleted_by");
            entity.Property(e => e.Version).HasDefaultValue(1).HasColumnName("version");

            entity.HasOne(e => e.User).WithMany().HasForeignKey(e => e.UserId).OnDelete(DeleteBehavior.ClientSetNull);
            entity.HasOne(e => e.Permission).WithMany().HasForeignKey(e => e.PermissionId).OnDelete(DeleteBehavior.ClientSetNull);
            entity.HasOne(e => e.CreatedByNavigation).WithMany().HasForeignKey(e => e.CreatedBy).OnDelete(DeleteBehavior.ClientSetNull);
        });

        // Columnas de scripts/add-maintenance-workflow.sql. MaintenanceRecord es una
        // entidad generada: sus propiedades nuevas viven en Core/Entities/Extensions
        // (partial) y se mapean aquí, sin tocar el archivo generado (regla 8).
        // Las FK son NULL (no entran en el guardián de relaciones requeridas).
        modelBuilder.Entity<MaintenanceRecord>(entity =>
        {
            entity.Property(e => e.Status)
                .HasMaxLength(20)
                .HasDefaultValue("PROGRAMADO")
                .HasColumnName("status");
            entity.Property(e => e.StartedAt).HasColumnName("started_at");
            entity.Property(e => e.IncidentId).HasColumnName("incident_id");
            entity.Property(e => e.Cost).HasPrecision(14, 2).HasColumnName("cost");
            entity.Property(e => e.StatusBeforeId).HasColumnName("status_before_id");
            entity.Property(e => e.StatusAfterId).HasColumnName("status_after_id");
            entity.Property(e => e.CancelledAt).HasColumnName("cancelled_at");
            entity.Property(e => e.CancellationReason).HasMaxLength(500).HasColumnName("cancellation_reason");

            entity.HasOne(e => e.Incident).WithMany()
                .HasForeignKey(e => e.IncidentId)
                .OnDelete(DeleteBehavior.ClientSetNull)
                .HasConstraintName("fk_maintenance_records_incident");

            entity.HasOne(e => e.StatusBefore).WithMany()
                .HasForeignKey(e => e.StatusBeforeId)
                .OnDelete(DeleteBehavior.ClientSetNull)
                .HasConstraintName("fk_maintenance_records_status_before");

            entity.HasOne(e => e.StatusAfter).WithMany()
                .HasForeignKey(e => e.StatusAfterId)
                .OnDelete(DeleteBehavior.ClientSetNull)
                .HasConstraintName("fk_maintenance_records_status_after");
        });

        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            var versionProp = entityType.FindProperty("Version");
            if (versionProp is not null && versionProp.ClrType == typeof(int))
                versionProp.IsConcurrencyToken = true;
        }
    }

    private static void ConfigureSoftDeleteFilters(ModelBuilder modelBuilder)
    {
        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            var isDeletedProp = entityType.FindProperty("IsDeleted");
            if (isDeletedProp is null)
                continue;

            var filters = entityType.GetDeclaredQueryFilters().ToList();

            // Un filtro sin nombre (IsAnonymous=true) no puede ignorarse con
            // IgnoreQueryFilters(["SoftDelete"]) y reintroduciría el bug sin que
            // el guardián lo detecte. Fallar en la construcción del modelo fuerza
            // a que el desarrollador lo migre a HasQueryFilter("SoftDelete", ...).
            var anonymous = filters.Where(f => f.IsAnonymous).ToList();
            if (anonymous.Count > 0)
            {
                throw new InvalidOperationException(
                    $"La entidad '{entityType.ClrType.Name}' tiene {anonymous.Count} filtro(s) " +
                    $"sin nombre (IsAnonymous=true). Todos los filtros de soft-delete deben " +
                    $"declararse con HasQueryFilter(\"SoftDelete\", ...) para ser ignorables " +
                    $"por nombre. Muévelos a TecnmInventarioDbContext.Custom.cs.");
            }

            // Si ya tiene el filtro nombrado "SoftDelete", no hace falta nada más.
            if (filters.Any(f => !f.IsAnonymous))
                continue;

            if (SoftDeletePendingPhase.Contains(entityType.ClrType.Name))
                continue;

            if (SoftDeleteExemptCatalogs.Contains(entityType.ClrType.Name))
                continue;

            if (SoftDeleteExemptSecurity.Contains(entityType.ClrType.Name))
                continue;

            var clrType = entityType.ClrType;
            var param = System.Linq.Expressions.Expression.Parameter(clrType, "e");
            var body = System.Linq.Expressions.Expression.Not(
                System.Linq.Expressions.Expression.Property(param, "IsDeleted"));
            var lambda = System.Linq.Expressions.Expression.Lambda(body, param);

            modelBuilder.Entity(clrType).HasQueryFilter("SoftDelete", lambda);
        }
    }
}
