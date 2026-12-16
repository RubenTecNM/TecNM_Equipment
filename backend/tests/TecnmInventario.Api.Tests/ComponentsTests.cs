using Microsoft.EntityFrameworkCore;
using TecnmInventario.Api.Common.Deletion;
using TecnmInventario.Api.Common.Domain;
using TecnmInventario.Api.Common.Errors;
using TecnmInventario.Api.Core.Entities;
using TecnmInventario.Api.Modules.Components;
using TecnmInventario.Api.Modules.Assets;

namespace TecnmInventario.Api.Tests;

/// <summary>
/// Componentes internos: reemplazar cierra el actual y abre uno del mismo
/// tipo, retirar sin reemplazo, fechas coherentes, activos dados de baja y
/// borrado lógico de capturas erróneas. Proveedor en memoria.
/// </summary>
public class ComponentsTests : IDisposable
{
    private readonly AssetFlowsHarness _h = AssetFlowsHarness.CreateInMemory();
    private readonly RecordingAuditLogService _audit = new();
    private readonly FakeCurrentUser _user = new();

    public ComponentsTests()
    {
        var now = DateTime.UtcNow;
        _h.Context.ComponentTypes.Add(new ComponentType { ComponentTypeId = 1, Code = "RAM", Name = "Memoria RAM", CreatedAt = now, UpdatedAt = now, Version = 1 });
        _h.Context.SaveChanges();
    }

    public void Dispose() => _h.Dispose();

    private Task<ComponentWriteResponse> Add(long assetId, string description, DateTime? at = null)
        => new ComponentsService(_h.Context, _user, _audit, null!, TestRunners.NoValidators, TestRunners.Inline)
            .AddComponentAsync(new AddComponentCommand(assetId, 1, description, null, at), default);

    private Task<ComponentWriteResponse> Replace(long assetId, long id, int version, string description, DateTime? at = null)
        => new ComponentsService(_h.Context, _user, _audit, null!, TestRunners.NoValidators, TestRunners.Inline)
            .ReplaceComponentAsync(new ReplaceComponentCommand(assetId, id, version, description, "SN-2", at), default);

    private Task<ComponentWriteResponse> Remove(long assetId, long id, int version, DateTime? at = null)
        => new ComponentsService(_h.Context, _user, _audit, null!, TestRunners.NoValidators, TestRunners.Inline)
            .RemoveComponentAsync(new RemoveComponentCommand(assetId, id, version, at), default);

    private Task<IReadOnlyList<GetAssetComponentsResponse>> List(long assetId, bool removed)
        => new ComponentsService(_h.Context, null!, null!, null!, TestRunners.NoValidators, TestRunners.Inline).GetAssetComponentsAsync(new GetAssetComponentsQuery(assetId, removed), default);

    [Fact]
    public async Task Reemplazar_cierra_el_actual_y_crea_uno_del_mismo_tipo()
    {
        var asset = _h.AddAsset(AssetStatusCodes.EnMantenimiento);
        var first = await Add(asset.AssetId, "8 GB DDR4", DateTime.UtcNow.AddDays(-30));

        var second = await Replace(asset.AssetId, first.AssetComponentId, first.Version, "16 GB DDR4");

        Assert.Equal(first.AssetComponentId, second.ReplacedAssetComponentId);
        var current = Assert.Single(await List(asset.AssetId, removed: false));
        Assert.Equal(("16 GB DDR4", "RAM"), (current.Description, current.ComponentTypeCode));
        var history = await List(asset.AssetId, removed: true);
        Assert.NotNull(history.Single(c => c.AssetComponentId == first.AssetComponentId).RemovedAt);
        Assert.Equal(new[] { "INSERT", "UPDATE", "INSERT" }, _audit.Entries.Select(e => e.Action));

        await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => Replace(asset.AssetId, first.AssetComponentId, first.Version, "32 GB"));
    }

    [Fact]
    public async Task Fechas_incoherentes_version_vieja_y_otro_equipo_rechazados()
    {
        var asset = _h.AddAsset(AssetStatusCodes.EnMantenimiento);
        var c = await Add(asset.AssetId, "8 GB", DateTime.UtcNow.AddDays(-1));

        await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => Replace(asset.AssetId, c.AssetComponentId, c.Version, "16 GB", DateTime.UtcNow.AddDays(-10)));
        await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => Remove(asset.AssetId, c.AssetComponentId, c.Version, DateTime.UtcNow.AddDays(-10)));
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => Remove(asset.AssetId, c.AssetComponentId, 9));

        var other = _h.AddAsset(AssetStatusCodes.EnMantenimiento);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Remove(other.AssetId, c.AssetComponentId, c.Version));
    }

    [Fact]
    public async Task Retirar_sin_reemplazo_y_segunda_vez_rechazado()
    {
        var asset = _h.AddAsset(AssetStatusCodes.EnMantenimiento);
        var c = await Add(asset.AssetId, "Tarjeta WiFi");

        await Remove(asset.AssetId, c.AssetComponentId, c.Version);
        Assert.Empty(await List(asset.AssetId, removed: false));
        await Assert.ThrowsAsync<BusinessRuleViolationException>(() => Remove(asset.AssetId, c.AssetComponentId, c.Version));
    }

    [Fact]
    public async Task Activo_dado_de_baja_no_cambia_componentes_pero_se_corrige_captura()
    {
        var asset = _h.AddAsset(AssetStatusCodes.EnMantenimiento);
        var c = await Add(asset.AssetId, "SSD 512 GB");
        var status = _h.Context.AssetStatuses.Single(s => s.Code == AssetStatusCodes.DadoDeBaja);
        _h.Context.Assets.Single(a => a.AssetId == asset.AssetId).AssetStatusId = status.AssetStatusId;
        _h.Context.SaveChanges();

        await Assert.ThrowsAsync<BusinessRuleViolationException>(() => Add(asset.AssetId, "HDD"));
        await Assert.ThrowsAsync<BusinessRuleViolationException>(() => Remove(asset.AssetId, c.AssetComponentId, c.Version));

        var deleter = new SoftDeleteAuditor(_h.Context, _audit, _user, new FakeTransactionScopeFactory(), new RecordingLogger<SoftDeleteAuditor>());
        await new ComponentsService(_h.Context, null!, null!, deleter, TestRunners.NoValidators, TestRunners.Inline)
            .DeleteComponentAsync(new DeleteComponentCommand(asset.AssetId, c.AssetComponentId, c.Version), default);

        Assert.Empty(await List(asset.AssetId, removed: true));
        Assert.Contains(_audit.Entries, e => e.Action == "DELETE" && e.TableName == "asset_components");
    }

    [Theory]
    [InlineData(AssetStatusCodes.Disponible)]
    [InlineData(AssetStatusCodes.Asignado)]
    [InlineData(AssetStatusCodes.ConFalla)]
    public async Task Fuera_de_mantenimiento_no_se_cambian_componentes(string status)
    {
        var asset = _h.AddAsset(status);
        var ex = await Assert.ThrowsAsync<BusinessRuleViolationException>(() => Add(asset.AssetId, "8 GB DDR4"));
        Assert.Contains("mantenimiento", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Validador_exige_descripcion_o_serie_y_fecha_no_futura()
    {
        var validator = new AddComponentValidator(_h.Context);

        Assert.False((await validator.ValidateAsync(new AddComponentCommand(1, 1, " ", null, null))).IsValid);
        Assert.True((await validator.ValidateAsync(new AddComponentCommand(1, 1, null, "SN-1", null))).IsValid);
        Assert.False((await validator.ValidateAsync(new AddComponentCommand(1, 1, "RAM", null, DateTime.UtcNow.AddDays(5)))).IsValid);
        Assert.False((await validator.ValidateAsync(new AddComponentCommand(1, 99, "RAM", null, null))).IsValid);
    }

    private Task<ComponentWriteResponse> Update(long assetId, long id, int version, string? description, string? serial, DateTime installedAt)
        => new ComponentsService(_h.Context, _user, _audit, null!, TestRunners.NoValidators, TestRunners.Inline)
            .UpdateComponentAsync(new UpdateComponentCommand(assetId, id, version, description, serial, installedAt), default);

    [Fact]
    public async Task Editar_corrige_datos_audita_y_sin_cambios_no_escribe()
    {
        var asset = _h.AddAsset(AssetStatusCodes.EnMantenimiento);
        var at = DateTime.UtcNow.AddDays(-10);
        var added = await Add(asset.AssetId, "8 GB", at);
        var audits = _audit.Entries.Count;

        var same = await Update(asset.AssetId, added.AssetComponentId, added.Version, "8 GB", null, at);
        Assert.Equal(added.Version, same.Version);
        Assert.Equal(audits, _audit.Entries.Count);

        await Update(asset.AssetId, added.AssetComponentId, added.Version, "8 GB DDR4 Kingston", "KVR-123", at);
        var current = Assert.Single(await List(asset.AssetId, removed: false));
        Assert.Equal(("8 GB DDR4 Kingston", "KVR-123"), (current.Description, current.SerialNumber));
        Assert.Equal(audits + 1, _audit.Entries.Count);
    }

    [Fact]
    public async Task Editar_un_retirado_o_en_activo_dado_de_baja_se_rechaza()
    {
        var asset = _h.AddAsset(AssetStatusCodes.EnMantenimiento);
        var added = await Add(asset.AssetId, "SSD", DateTime.UtcNow.AddDays(-5));
        var removed = await Remove(asset.AssetId, added.AssetComponentId, added.Version);
        await Assert.ThrowsAsync<BusinessRuleViolationException>(() =>
            Update(asset.AssetId, added.AssetComponentId, removed.Version, "SSD 1TB", null, DateTime.UtcNow.AddDays(-5)));

        var disposed = _h.AddAsset(AssetStatusCodes.DadoDeBaja);
        await Assert.ThrowsAsync<BusinessRuleViolationException>(() =>
            Update(disposed.AssetId, 999, 1, "x", null, DateTime.UtcNow));
    }

    [Fact]
    public async Task Buscar_activos_encuentra_el_equipo_por_serie_de_componente_instalado()
    {
        var withRam = _h.AddAsset(AssetStatusCodes.EnMantenimiento);
        var other = _h.AddAsset(AssetStatusCodes.EnMantenimiento);
        var ram = await Add(withRam.AssetId, "RAM", DateTime.UtcNow.AddDays(-3));
        await Update(withRam.AssetId, ram.AssetComponentId, ram.Version, "RAM", "ZZ-SERIE-77", DateTime.UtcNow.AddDays(-3));

        var found = await new AssetsService(_h.Context, null!, null!, null!, TestRunners.NoValidators, TestRunners.Inline).GetAssetsAsync(new GetAssetsQuery(1, 20, Search: "zz-serie-77"), default);

        var item = Assert.Single(found.Items);
        Assert.Equal(withRam.AssetId, item.AssetId);
        Assert.NotEqual(other.AssetId, item.AssetId);
    }
}
