using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TecnmInventario.Api.Common.Security;
using TecnmInventario.Api.Core.Entities;
using TecnmInventario.Api.Data;

namespace TecnmInventario.Api.Modules.Auth;

public sealed class AuthSessionIssuer : IAuthSessionIssuer
{
    private readonly TecnmInventarioDbContext _context;
    private readonly IJwtTokenGenerator _tokenGenerator;
    private readonly IAuthCookieWriter _cookies;
    private readonly ICurrentUserService _currentUser;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly AuthOptions _options;

    public AuthSessionIssuer(
        TecnmInventarioDbContext context,
        IJwtTokenGenerator tokenGenerator,
        IAuthCookieWriter cookies,
        ICurrentUserService currentUser,
        IHttpContextAccessor httpContextAccessor,
        IOptions<AuthOptions> options)
    {
        _context = context;
        _tokenGenerator = tokenGenerator;
        _cookies = cookies;
        _currentUser = currentUser;
        _httpContextAccessor = httpContextAccessor;
        _options = options.Value;
    }

    /// <summary>SHA-256 en hex: lo único que se guarda del refresh token.</summary>
    public static string HashToken(string rawToken) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawToken))).ToLowerInvariant();

    public Task<IssuedSession> IssueAsync(AppUser user, Guid? familyId, CancellationToken cancellationToken)
        => IssueAsync(user, familyId, null, cancellationToken);

    public async Task<IssuedSession> IssueAsync(AppUser user, Guid? familyId, CentralSession? central, CancellationToken cancellationToken)
    {
        var rawRefresh = Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var now = DateTime.UtcNow;
        var (accessToken, accessExpiresAt) = _tokenGenerator.GenerateToken(user, central);
        var refreshExpiresAt = now.AddDays(_options.RefreshTokenDays);
        if (user.Username == AuthService.LocalAdminUsername)
        {
            // Se descuenta la vida del JWT: el último que se emita vence justo al cumplirse el tope.
            var started = familyId is null ? now
                : await _context.RefreshTokens.Where(t => t.FamilyId == familyId).MinAsync(t => t.CreatedAt, cancellationToken);
            refreshExpiresAt = started + LocalAdminAccess.MaxSession - (accessExpiresAt - now);
        }

        var userAgent = _httpContextAccessor.HttpContext?.Request.Headers.UserAgent.ToString();

        var refreshToken = new RefreshToken
        {
            UserId = user.UserId,
            TokenHash = HashToken(rawRefresh),
            FamilyId = familyId ?? Guid.NewGuid(),
            ExpiresAt = refreshExpiresAt,
            CreatedAt = now,
            CreatedIp = _currentUser.IpAddress,
            UserAgent = string.IsNullOrEmpty(userAgent) ? null : userAgent[..Math.Min(userAgent.Length, 512)],
            CentralSessionId = central?.SessionId,
            CentralSessionExpiresAt = central?.ExpiresAt.UtcDateTime
        };

        _context.RefreshTokens.Add(refreshToken);
        await _context.SaveChangesAsync(cancellationToken);

        return new IssuedSession(
            refreshToken,
            await BuildProfileAsync(user, cancellationToken),
            new SessionTokens(accessToken, accessExpiresAt, rawRefresh, refreshExpiresAt));
    }

    public void WriteCookies(IssuedSession session)
    {
        var tokens = session.Tokens;
        _cookies.Write(tokens.AccessToken, tokens.AccessExpiresAt, tokens.RefreshToken, tokens.RefreshExpiresAt);
    }

    public async Task<AuthUserResponse> BuildProfileAsync(AppUser user, CancellationToken cancellationToken)
    {
        // H3: Where explícito sobre Permission (ver RolePermissionService).
        var permissions = (await _context.Roles
            .Where(r => r.RoleId == user.RoleId && !r.IsDeleted)
            .SelectMany(r => r.Permissions.Where(p => !p.IsDeleted).Select(p => p.Code))
            .ToListAsync(cancellationToken)).OrderBy(code => code, StringComparer.Ordinal).ToList();

        return new AuthUserResponse(
            user.UserId,
            user.Username,
            user.Email,
            user.FirstName,
            user.LastName,
            user.Role.Code,
            user.Role.Name,
            permissions);
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
