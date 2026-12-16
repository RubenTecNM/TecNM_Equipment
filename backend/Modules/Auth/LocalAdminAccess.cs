using System.Security.Cryptography;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using TecnmInventario.Api.Common.Security;

namespace TecnmInventario.Api.Modules.Auth;

/// <summary>
/// ¿Puede usarse ahora la cuenta admin:local? Sin LoginControl configurado, sí; configurado, solo mientras no responda
/// (red, timeout o 5xx). Lo consultan la entrada con contraseña, cada petición y cada refresh de esa cuenta: al volver
/// LoginControl, su sesión termina sola.
/// </summary>
public sealed class LocalAdminAccess(
    IHttpClientFactory httpClients, IMemoryCache cache, IOptions<AuthOptions> options, ILogger<LocalAdminAccess> logger)
{
    private const string CacheKey = "logincontrol-responde";
    private static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    /// <summary>Tope de la sesión local, contado desde la entrada: renovar no la alarga.</summary>
    public static readonly TimeSpan MaxSession = TimeSpan.FromHours(1);

    public async Task<bool> IsAllowedAsync(CancellationToken cancellationToken)
    {
        var central = options.Value.LoginControl;
        if (!central.IsConfigured) return true;
        if (cache.TryGetValue(CacheKey, out bool responds)) return !responds;

        responds = await RespondsAsync(central.BaseUrl, cancellationToken);
        if (!responds) logger.LogWarning("LoginControl no responde: se habilita el acceso del administrador local");
        cache.Set(CacheKey, responds, CacheFor);
        return !responds;
    }

    private async Task<bool> RespondsAsync(string baseUrl, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(Timeout);
            using var response = await httpClients.CreateClient("CentralLogin")
                .GetAsync(baseUrl, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            return (int)response.StatusCode < 500;
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return false;
        }
    }

    /// <summary>Formato que escribe la CLI (TecnmCli.AdminPassword): "sal.hash" en hex, PBKDF2-SHA256 con 600,000 vueltas.</summary>
    public static bool VerifyPassword(string password, string stored)
    {
        if (stored.Split('.') is not [{ Length: 32 } salt, { Length: 64 } hash]) return false;
        try
        {
            return CryptographicOperations.FixedTimeEquals(
                Rfc2898DeriveBytes.Pbkdf2(password, Convert.FromHexString(salt), 600_000, HashAlgorithmName.SHA256, 32),
                Convert.FromHexString(hash));
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
