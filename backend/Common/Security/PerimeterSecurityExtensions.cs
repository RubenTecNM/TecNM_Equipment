using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace TecnmInventario.Api.Common.Security;

/// <summary>Nombres de las políticas de límite (atributos [EnableRateLimiting]): por IP, salvo las altas de ticket, por persona.</summary>
public static class RateLimitPolicies
{
    public const string Login = "auth-login";
    public const string Refresh = "auth-refresh";
    public const string TicketCreate = "tickets-create";
}

/// <summary>
/// Perímetro HTTP: IP real detrás de un proxy (ForwardedHeaders) y límites de
/// intentos (RateLimiter del framework).
/// </summary>
public static class PerimeterSecurityExtensions
{
    public const string ForwardedHeadersSection = "ForwardedHeaders";

    public static IServiceCollection AddPerimeterSecurity(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<RateLimitingOptions>(configuration.GetSection(RateLimitingOptions.SectionName));

        // Solo se confía en loopback (valores por defecto del framework, que NO
        // se limpian) más los proxies y redes configurados. Vacío por defecto.
        services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            options.ForwardLimit = 1;

            foreach (var proxy in ReadList(configuration, $"{ForwardedHeadersSection}:KnownProxies"))
            {
                options.KnownProxies.Add(IPAddress.TryParse(proxy, out var address)
                    ? address
                    : throw new InvalidOperationException(
                        $"ForwardedHeaders:KnownProxies contiene una IP no válida: '{proxy}'."));
            }

            foreach (var network in ReadList(configuration, $"{ForwardedHeadersSection}:KnownNetworks"))
            {
                options.KnownIPNetworks.Add(System.Net.IPNetwork.TryParse(network, out var parsed)
                    ? parsed
                    : throw new InvalidOperationException(
                        $"ForwardedHeaders:KnownNetworks contiene una red no válida (formato CIDR): '{network}'."));
            }
        });

        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy(RateLimitPolicies.Login, context => FixedWindow(context, ClientPartitionKey(context),
                RateLimitPolicies.Login, o => (o.LoginPermitLimit, o.LoginWindowSeconds)));
            options.AddPolicy(RateLimitPolicies.Refresh, context => FixedWindow(context, ClientPartitionKey(context),
                RateLimitPolicies.Refresh, o => (o.RefreshPermitLimit, o.RefreshWindowSeconds)));
            options.AddPolicy(RateLimitPolicies.TicketCreate, context => FixedWindow(context, UserPartitionKey(context),
                RateLimitPolicies.TicketCreate, o => (o.TicketCreatePermitLimit, o.TicketCreateWindowSeconds)));
            options.OnRejected = WriteRejectionAsync;
        });

        return services;
    }

    /// <summary>Partición del límite por IP: la IP ya corregida por ForwardedHeaders.</summary>
    public static string ClientPartitionKey(HttpContext context)
        => context.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    /// <summary>Partición por persona (exige UseAuthentication antes de UseRateLimiter); sin sesión, la IP.</summary>
    private static string UserPartitionKey(HttpContext context)
        => context.User.FindFirst(JwtRegisteredClaimNames.Sub)?.Value is { } userId ? $"user:{userId}" : ClientPartitionKey(context);

    private static RateLimitPartition<string> FixedWindow(
        HttpContext context, string partitionKey, string policy, Func<RateLimitingOptions, (int Permits, int WindowSeconds)> select)
    {
        var (permits, windowSeconds) = select(
            context.RequestServices.GetRequiredService<IOptions<RateLimitingOptions>>().Value);

        return RateLimitPartition.GetFixedWindowLimiter($"{policy}:{partitionKey}", _ =>
            new FixedWindowRateLimiterOptions
            {
                PermitLimit = permits,
                Window = TimeSpan.FromSeconds(windowSeconds),
                QueueLimit = 0,
                AutoReplenishment = true
            });
    }

    private static async ValueTask WriteRejectionAsync(OnRejectedContext context, CancellationToken cancellationToken)
    {
        var retryAfter = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var value)
            ? value
            : TimeSpan.FromMinutes(1);

        var response = context.HttpContext.Response;
        response.StatusCode = StatusCodes.Status429TooManyRequests;
        response.Headers.RetryAfter = RetryAfterSeconds(retryAfter);
        response.ContentType = "application/problem+json";

        await response.WriteAsJsonAsync(new ProblemDetails
        {
            Status = StatusCodes.Status429TooManyRequests,
            Title = "Demasiadas solicitudes",
            Detail = TooManyRequestsException.DefaultMessage,
            Instance = context.HttpContext.Request.Path
        }, options: null, contentType: "application/problem+json", cancellationToken);
    }

    /// <summary>Segundos enteros, redondeando hacia arriba y nunca menos de 1.</summary>
    public static string RetryAfterSeconds(TimeSpan retryAfter)
        => Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);

    private static IEnumerable<string> ReadList(IConfiguration configuration, string key)
        => configuration.GetSection(key).GetChildren()
            .Select(c => c.Value?.Trim())
            .Where(v => !string.IsNullOrEmpty(v))
            .Select(v => v!);
}
