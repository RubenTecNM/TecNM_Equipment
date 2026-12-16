using System.Security.Cryptography;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TecnmInventario.Api.Common.Authorization;
using TecnmInventario.Api.Common.Behaviors;
using TecnmInventario.Api.Common.Domain;
using TecnmInventario.Api.Common.Errors;
using TecnmInventario.Api.Common.Security;
using TecnmInventario.Api.Common.Storage;
using TecnmInventario.Api.Core.Entities;
using TecnmInventario.Api.Modules.Assets;
using TecnmInventario.Api.Modules.CustodyVouchers;

namespace TecnmInventario.Api.Tests.Integration;

/// <summary>
/// Firmar el vale (cuenta propia o en persona), subir el escaneo físico, descargar el PDF y generar
/// vales para asignaciones viejas. PostgreSQL real (asignar exige transacción; CHECKs y triggers reales).
/// </summary>
[Trait("Category", "Integration")]
public sealed class CustodyVoucherSignTests : PostgresTestBase, IAsyncDisposable
{
    private const long Admin = AssetFlowsHarness.UserId;          // tiene assignments.manage
    private const long Resguardante = AssetFlowsHarness.TechnicianId; // a quien se asigna
    private const long Ajeno = 99;

    private PostgresDatabase? _db;
    private AssetFlowsHarness _h = null!;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"tecnm-vales-{Guid.NewGuid():N}");
    private LocalDiskFileStorageService _storage = null!;

    public CustodyVoucherSignTests(PostgresContainerFixture fixture)
        : base(fixture)
    {
        QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;
    }

    private async Task StartAsync()
    {
        _db = await CreateDatabaseAsync();
        _h = await AssetFlowsHarness.CreatePostgresAsync(_db);
        _storage = new LocalDiskFileStorageService(Options.Create(new FileStorageOptions { LocalPath = _root }));
    }

    public async ValueTask DisposeAsync()
    {
        if (_db is null) return;
        _h.Dispose();
        await _db.DisposeAsync();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class User(long id, string role) : ICurrentUserService
    {
        public long? UserId => id;
        public string? Username => $"u{id}";
        public string? RoleCode => role;
        public System.Net.IPAddress? IpAddress => null;
    }

    private sealed class Perms : IRolePermissionService
    {
        public Task<bool> HasPermissionAsync(string roleCode, string permissionCode, CancellationToken cancellationToken)
            => Task.FromResult(roleCode == "ADMIN" || (roleCode == "TECNICO" && permissionCode is "assignments.manage" or "assets.view"));

        public void InvalidateCache(string roleCode) { }
    }

    private static readonly IValidationRunner Validators = new ValidationRunner(new ServiceCollection()
        .AddScoped<IValidator<SignCustodyVoucherCommand>, SignCustodyVoucherValidator>()
        .AddScoped<IValidator<UploadCustodyVoucherScanCommand>, UploadCustodyVoucherScanValidator>()
        .BuildServiceProvider());

    private CustodyVouchersService As(long userId, string role)
        => new(_h.Context, new User(userId, role), new Api.Common.Audit.AuditLogService(_h.Context, new User(userId, role)),
            new Perms(), _storage, new TransactionHooks(NullLogger<TransactionHooks>.Instance), Validators, TestRunners.Inline);

    private async Task<CustodyVoucher> AssignAsync()
    {
        var asset = _h.AddAsset(AssetStatusCodes.Disponible);
        var r = await _h.Assign.CreateAssetAssignmentAsync(
            new CreateAssetAssignmentCommand(asset.AssetId, asset.Version, Resguardante, 1, AssetFlowsHarness.LocationA, null, null), default);
        return await Fresh(r.AssetAssignmentId);
    }

    private Task<CustodyVoucher> Fresh(long assignmentId)
        => _h.Context.CustodyVouchers.AsNoTracking().OrderByDescending(v => v.CustodyVoucherId)
            .FirstAsync(v => v.AssetAssignmentId == assignmentId);

    private static string Signature() => Convert.ToBase64String(TestPng.Create(300, 100, stroke: true));

    private static IFormFile File(byte[] bytes, string name) => new FormFile(new MemoryStream(bytes), 0, bytes.Length, "file", name);

    private async Task<byte[]> StoredBytes(long documentId)
    {
        var key = await _h.Context.Documents.AsNoTracking().Where(d => d.DocumentId == documentId).Select(d => d.StorageKey).SingleAsync();
        await using var s = await _storage.OpenReadAsync(key, default);
        using var ms = new MemoryStream();
        await s.CopyToAsync(ms);
        return ms.ToArray();
    }

    [DockerFact]
    public async Task El_resguardante_firma_desde_su_cuenta()
    {
        await StartAsync();
        var v = await AssignAsync();

        var signed = await As(Resguardante, "USUARIO_GENERAL").SignAsync(new SignCustodyVoucherCommand(v.CustodyVoucherId, v.Version, Signature()), default);

        Assert.Equal((CustodyVoucherStatusCodes.Firmado, CustodyVoucherSignMethods.Digital, CustodyVoucherSignChannels.CuentaPropia),
            (signed.Status, signed.SignMethod, signed.SignChannel));
        Assert.Null(signed.WitnessedByName);
        var row = await Fresh(v.AssetAssignmentId);
        var stored = await StoredBytes(row.DocumentId!.Value);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(stored)), row.FileSha256);
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(stored, 0, 4));
    }

    [DockerFact]
    public async Task El_tecnico_firma_en_persona_como_testigo()
    {
        await StartAsync();
        var v = await AssignAsync();

        var signed = await As(Admin, "ADMIN").SignAsync(new SignCustodyVoucherCommand(v.CustodyVoucherId, v.Version, Signature()), default);

        Assert.Equal(CustodyVoucherSignChannels.Presencial, signed.SignChannel);
        Assert.Equal(Admin, (await Fresh(v.AssetAssignmentId)).WitnessedBy);
        Assert.NotNull(signed.WitnessedByName);
    }

    [DockerFact]
    public async Task Firma_vacia_o_invalida_da_400()
    {
        await StartAsync();
        var v = await AssignAsync();
        var svc = As(Admin, "ADMIN");

        foreach (var bad in new[] { "xx", Convert.ToBase64String(TestPng.Create(300, 100, stroke: false)) })
        {
            await Assert.ThrowsAsync<TecnmInventario.Api.Common.Errors.ValidationException>(() => svc.SignAsync(new SignCustodyVoucherCommand(v.CustodyVoucherId, v.Version, bad), default));
        }

        Assert.Equal(CustodyVoucherStatusCodes.Pendiente, (await Fresh(v.AssetAssignmentId)).Status);
    }

    [DockerFact]
    public async Task Doble_firma_da_409()
    {
        await StartAsync();
        var v = await AssignAsync();
        await As(Admin, "ADMIN").SignAsync(new SignCustodyVoucherCommand(v.CustodyVoucherId, v.Version, Signature()), default);

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
            As(Resguardante, "USUARIO_GENERAL").SignAsync(new SignCustodyVoucherCommand(v.CustodyVoucherId, v.Version, Signature()), default));
    }

    [DockerFact]
    public async Task Ajeno_sin_permiso_no_firma_ni_descarga()
    {
        await StartAsync();
        var v = await AssignAsync();
        var svc = As(Ajeno, "USUARIO_GENERAL");

        await Assert.ThrowsAsync<ForbiddenAccessException>(() => svc.SignAsync(new SignCustodyVoucherCommand(v.CustodyVoucherId, v.Version, Signature()), default));
        await Assert.ThrowsAsync<ForbiddenAccessException>(() => svc.GetPdfAsync(new GetCustodyVoucherPdfQuery(v.CustodyVoucherId), default));
        await Assert.ThrowsAsync<ForbiddenAccessException>(() =>
            svc.UploadScanAsync(new UploadCustodyVoucherScanCommand(v.CustodyVoucherId, v.Version, File("%PDF-1.7 x"u8.ToArray(), "v.pdf")), default));
    }

    [DockerFact]
    public async Task Firmado_no_se_vuelve_a_firmar_ni_subir()
    {
        await StartAsync();
        var v = await AssignAsync();
        await As(Admin, "ADMIN").SignAsync(new SignCustodyVoucherCommand(v.CustodyVoucherId, v.Version, Signature()), default);
        var now = await Fresh(v.AssetAssignmentId);

        await Assert.ThrowsAsync<BusinessRuleViolationException>(() =>
            As(Admin, "ADMIN").SignAsync(new SignCustodyVoucherCommand(now.CustodyVoucherId, now.Version, Signature()), default));
        await Assert.ThrowsAsync<BusinessRuleViolationException>(() =>
            As(Admin, "ADMIN").UploadScanAsync(new UploadCustodyVoucherScanCommand(now.CustodyVoucherId, now.Version, File("%PDF-1.7 x"u8.ToArray(), "v.pdf")), default));
    }

    [DockerFact]
    public async Task Escaneo_fisico_marca_FISICO()
    {
        await StartAsync();
        var v = await AssignAsync();
        var svc = As(Admin, "ADMIN");

        await Assert.ThrowsAsync<TecnmInventario.Api.Common.Errors.ValidationException>(() =>
            svc.UploadScanAsync(new UploadCustodyVoucherScanCommand(v.CustodyVoucherId, v.Version, File("hola"u8.ToArray(), "v.txt")), default));

        var scan = "%PDF-1.7 escaneo"u8.ToArray();
        var signed = await svc.UploadScanAsync(new UploadCustodyVoucherScanCommand(v.CustodyVoucherId, v.Version, File(scan, "vale firmado.pdf")), default);

        Assert.Equal((CustodyVoucherSignMethods.Fisico, (string?)null), (signed.SignMethod, signed.SignChannel));
        var row = await Fresh(v.AssetAssignmentId);
        Assert.Equal(Admin, row.WitnessedBy);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(scan)), row.FileSha256);
    }

    [DockerFact]
    public async Task PDF_firmado_es_el_guardado_y_el_pendiente_se_genera()
    {
        await StartAsync();
        var v = await AssignAsync();
        var pending = await As(Resguardante, "USUARIO_GENERAL").GetPdfAsync(new GetCustodyVoucherPdfQuery(v.CustodyVoucherId), default);
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(pending.Content, 0, 4));

        await As(Admin, "ADMIN").SignAsync(new SignCustodyVoucherCommand(v.CustodyVoucherId, v.Version, Signature()), default);
        var a = await As(Admin, "ADMIN").GetPdfAsync(new GetCustodyVoucherPdfQuery(v.CustodyVoucherId), default);
        var b = await As(Resguardante, "USUARIO_GENERAL").GetPdfAsync(new GetCustodyVoucherPdfQuery(v.CustodyVoucherId), default);

        Assert.Equal(a.Content, b.Content);
        Assert.Equal((await Fresh(v.AssetAssignmentId)).FileSha256, Convert.ToHexStringLower(SHA256.HashData(a.Content)));
    }

    [DockerFact]
    public async Task Asignacion_vieja_sin_vale_genera_uno_y_no_dos()
    {
        await StartAsync();
        var asset = _h.AddAsset(AssetStatusCodes.Asignado);
        var old = _h.AddAssignment(asset.AssetId); // anterior a los vales: sin vale
        var svc = As(Admin, "ADMIN");

        var issued = await svc.IssueForAssignmentAsync(new IssueCustodyVoucherCommand(asset.AssetId, old.AssetAssignmentId), default);

        Assert.Equal(CustodyVoucherStatusCodes.Pendiente, issued.Status);
        await Assert.ThrowsAsync<BusinessRuleViolationException>(() =>
            svc.IssueForAssignmentAsync(new IssueCustodyVoucherCommand(asset.AssetId, old.AssetAssignmentId), default));
        Assert.Single(await svc.GetAssignmentVouchersAsync(new GetAssignmentVouchersQuery(asset.AssetId, old.AssetAssignmentId), default));
    }

    [DockerFact]
    public async Task Mis_vales_trae_solo_los_del_resguardante()
    {
        await StartAsync();
        await AssignAsync();

        Assert.Single(await As(Resguardante, "USUARIO_GENERAL").GetMyVouchersAsync(new GetMyCustodyVouchersQuery(), default));
        Assert.Empty(await As(Ajeno, "USUARIO_GENERAL").GetMyVouchersAsync(new GetMyCustodyVouchersQuery(), default));
    }
}
