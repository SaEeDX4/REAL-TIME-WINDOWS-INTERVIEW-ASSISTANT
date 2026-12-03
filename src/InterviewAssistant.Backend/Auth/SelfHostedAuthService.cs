using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using InterviewAssistant.Backend.Data;
using InterviewAssistant.Backend.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace InterviewAssistant.Backend.Auth;

/// <summary>An auth failure in GoTrue's shape: HTTP status + stable error_code + human message. The clients parse exactly this.</summary>
public sealed class GoTrueException(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}

/// <summary>A freshly issued session: the user plus the token pair the endpoints serialise in GoTrue's shape.</summary>
public sealed record IssuedSession(AuthUser User, string AccessToken, string RefreshToken, Guid SessionId, int ExpiresIn);

/// <summary>
/// The self-hosted, GoTrue-compatible auth core (migration stage S2). Implements exactly the flows the shipping
/// clients call — password sign-up/sign-in, magic link (otp), PKCE code exchange, recovery, refresh-token rotation
/// with reuse detection, password update, logout — against the backend's own PostgreSQL. Error codes and JSON field
/// names mirror Supabase Auth so the unmodified clients behave identically.
/// </summary>
public sealed class SelfHostedAuthService
{
    private readonly AppDbContext _db;
    private readonly AuthSigningKeyProvider _keys;
    private readonly IAuthEmailSender _mail;
    private readonly AuthOptions _auth;
    private readonly SelfHostedAuthOptions _opt;
    private readonly ProductOptions _product;
    private readonly TimeProvider _time;
    private readonly ILogger<SelfHostedAuthService> _log;
    private readonly PasswordHasher<AuthUser> _hasher = new();

    public SelfHostedAuthService(AppDbContext db, AuthSigningKeyProvider keys, IAuthEmailSender mail, IOptions<AuthOptions> auth, IOptions<ProductOptions> product, TimeProvider time, ILogger<SelfHostedAuthService> log)
    {
        _db = db; _keys = keys; _mail = mail; _auth = auth.Value; _opt = auth.Value.SelfHosted; _product = product.Value; _time = time; _log = log;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    // ---------- sign-up ----------

    /// <summary>Creates the account. Returns a session when no confirmation is required; otherwise sends the confirmation e-mail and returns a null session.</summary>
    public async Task<(AuthUser User, IssuedSession? Session)> SignUpAsync(string email, string password, string? redirectTo, CancellationToken ct)
    {
        email = NormalizeEmail(email);
        ValidateEmail(email);
        ValidatePassword(password);
        if (await _db.AuthUsers.AnyAsync(u => u.Email == email, ct))
            throw new GoTrueException(422, "user_already_exists", "User already registered");
        var user = new AuthUser { Id = Guid.NewGuid(), Email = email, CreatedUtc = Now, UpdatedUtc = Now };
        user.PasswordHash = _hasher.HashPassword(user, password);
        _db.AuthUsers.Add(user);
        await _db.SaveChangesAsync(ct);
        if (_opt.RequireEmailConfirmation)
        {
            await SendOneTimeAsync(user, "signup", null, redirectTo ?? DefaultConfirmedRedirect(), ct);
            return (user, null);
        }
        user.EmailConfirmedUtc = Now;
        await _db.SaveChangesAsync(ct);
        return (user, await CreateSessionAsync(user, "password", ct));
    }

    // ---------- token grants ----------

    public async Task<IssuedSession> PasswordGrantAsync(string email, string password, CancellationToken ct)
    {
        email = NormalizeEmail(email);
        var user = await _db.AuthUsers.FirstOrDefaultAsync(u => u.Email == email, ct);
        // One identical failure for unknown address, magic-link-only account and wrong password (no enumeration).
        var verify = user?.PasswordHash == null ? PasswordVerificationResult.Failed : _hasher.VerifyHashedPassword(user, user.PasswordHash, password);
        if (user == null || verify == PasswordVerificationResult.Failed)
            throw new GoTrueException(400, "invalid_credentials", "Invalid login credentials");
        ThrowIfBanned(user);
        if (_opt.RequireEmailConfirmation && user.EmailConfirmedUtc == null)
            throw new GoTrueException(400, "email_not_confirmed", "Email not confirmed");
        if (verify == PasswordVerificationResult.SuccessRehashNeeded)
        {
            user.PasswordHash = _hasher.HashPassword(user, password);
            await _db.SaveChangesAsync(ct);
        }
        return await CreateSessionAsync(user, "password", ct);
    }

    public async Task<IssuedSession> PkceGrantAsync(string authCode, string codeVerifier, CancellationToken ct)
    {
        var row = await _db.AuthOneTimeCodes.FirstOrDefaultAsync(c => c.AuthCodeHash == Hash(authCode), ct);
        if (row == null || row.AuthCodeConsumedUtc != null || row.ExpiresUtc <= Now || row.CodeChallenge == null)
            throw new GoTrueException(400, "invalid_grant", "Invalid grant: failed to parse or verify the authorization code");
        if (!FixedEquals(PkceChallenge(codeVerifier), row.CodeChallenge))
            throw new GoTrueException(400, "invalid_grant", "Invalid grant: PKCE verification failed");
        row.AuthCodeConsumedUtc = Now;
        var user = await _db.AuthUsers.FirstAsync(u => u.Id == row.UserId, ct);
        ThrowIfBanned(user);
        if (row.Purpose == "signup" && user.EmailConfirmedUtc == null) user.EmailConfirmedUtc = Now;
        await _db.SaveChangesAsync(ct);
        return await CreateSessionAsync(user, row.Purpose == "recovery" ? "recovery" : "pkce", ct);
    }

    /// <summary>
    /// Rotates the refresh token: the presented token dies and a new pair is issued in the same session/family.
    /// Presenting an ALREADY-ROTATED token is treated as theft (GoTrue semantics): the whole family is revoked and
    /// the client is told refresh_token_already_used, which it handles by signing the user out.
    /// </summary>
    public async Task<IssuedSession> RefreshGrantAsync(string refreshToken, CancellationToken ct)
    {
        var row = await _db.AuthRefreshTokens.FirstOrDefaultAsync(t => t.TokenHash == Hash(refreshToken), ct);
        if (row == null) throw new GoTrueException(400, "refresh_token_not_found", "Invalid refresh token");
        if (row.RotatedUtc != null)
        {
            await RevokeFamilyAsync(row.FamilyId, ct);
            _log.LogWarning("Refresh-token reuse detected for user {UserId}; the whole token family was revoked", row.UserId);
            throw new GoTrueException(400, "refresh_token_already_used", "Invalid refresh token: already used");
        }
        if (row.RevokedUtc != null) throw new GoTrueException(400, "session_not_found", "Session not found");
        if (row.ExpiresUtc <= Now) throw new GoTrueException(400, "session_expired", "Session expired");
        var user = await _db.AuthUsers.FirstAsync(u => u.Id == row.UserId, ct);
        ThrowIfBanned(user);
        row.RotatedUtc = Now;
        var session = await IssueTokensAsync(user, row.SessionId, row.FamilyId, row.AuthenticatedUtc, "refresh_token", ct, save: false);
        await _db.SaveChangesAsync(ct);
        return session;
    }

    // ---------- one-time e-mail flows ----------

    /// <summary>Magic link (POST /otp). With create_user, an unknown address gets an account (GoTrue behaviour the desktop relies on).</summary>
    public async Task SendMagicLinkAsync(string email, bool createUser, string? codeChallenge, string redirectTo, CancellationToken ct)
    {
        email = NormalizeEmail(email);
        ValidateEmail(email);
        var user = await _db.AuthUsers.FirstOrDefaultAsync(u => u.Email == email, ct);
        if (user == null)
        {
            if (!createUser) throw new GoTrueException(422, "user_not_found", "User not found");
            user = new AuthUser { Id = Guid.NewGuid(), Email = email, CreatedUtc = Now, UpdatedUtc = Now };
            _db.AuthUsers.Add(user);
            await _db.SaveChangesAsync(ct);
        }
        ThrowIfBanned(user);
        await SendOneTimeAsync(user, "magiclink", codeChallenge, redirectTo, ct);
    }

    /// <summary>Password recovery (POST /recover). Enumeration-safe: unknown addresses succeed silently, exactly like GoTrue.</summary>
    public async Task SendRecoveryAsync(string email, string? codeChallenge, string redirectTo, CancellationToken ct)
    {
        email = NormalizeEmail(email);
        ValidateEmail(email);
        var user = await _db.AuthUsers.FirstOrDefaultAsync(u => u.Email == email, ct);
        if (user == null) return;
        await SendOneTimeAsync(user, "recovery", codeChallenge, redirectTo, ct);
    }

    /// <summary>
    /// GET /verify: consumes the e-mailed token. For PKCE flows it mints the single-use auth code and redirects to the
    /// client's redirect_to with ?code= (the loopback listener on the desktop). For a plain signup confirmation it just
    /// confirms the address and redirects without a code. Returns the redirect URL.
    /// </summary>
    public async Task<string> VerifyEmailTokenAsync(string tokenHash, string type, string redirectTo, CancellationToken ct)
    {
        var purpose = type switch { "signup" or "email" => "signup", "magiclink" => "magiclink", "recovery" => "recovery", _ => "" };
        var row = await _db.AuthOneTimeCodes.FirstOrDefaultAsync(c => c.EmailTokenHash == Hash(tokenHash) && c.Purpose == purpose, ct);
        if (row == null || row.EmailTokenConsumedUtc != null || row.ExpiresUtc <= Now)
            throw new GoTrueException(400, "otp_expired", "Email link is invalid or has expired");
        row.EmailTokenConsumedUtc = Now;
        var user = await _db.AuthUsers.FirstAsync(u => u.Id == row.UserId, ct);
        if (purpose == "signup" && user.EmailConfirmedUtc == null) user.EmailConfirmedUtc = Now;
        var target = redirectTo.Length > 0 ? redirectTo : row.RedirectTo;
        if (row.CodeChallenge != null)
        {
            var code = NewSecret();
            row.AuthCodeHash = Hash(code);
            await _db.SaveChangesAsync(ct);
            return target + (target.Contains('?') ? "&" : "?") + "code=" + Uri.EscapeDataString(code);
        }
        await _db.SaveChangesAsync(ct);
        return target;
    }

    // ---------- web set-password flow (stage 5) ----------

    /// <summary>How a GET /verify hit is handled: the standard GoTrue flow, or the browser set-password page.</summary>
    public enum VerifyFlow { Standard, WebRecovery }

    /// <summary>
    /// Decides — WITHOUT consuming anything — whether a /verify hit belongs to the web set-password flow.
    /// The rule: type=recovery AND the stored code carries NO PKCE code challenge (no app flow in play) AND
    /// the effective redirect target (the redirect_to parameter, else the one stored with the code) is NOT a
    /// loopback URL. Desktop recovery always supplies a code challenge and a loopback redirect_to, so it can
    /// never take the web branch; a recovery requested without a challenge (e.g. by an operator preparing an
    /// account) and opened in a plain browser always does. Unknown/consumed/expired codes report Standard so
    /// <see cref="VerifyEmailTokenAsync"/> raises the canonical otp_expired error for them.
    /// </summary>
    public async Task<VerifyFlow> PeekVerifyFlowAsync(string tokenHash, string type, string redirectTo, CancellationToken ct)
    {
        if (type != "recovery") return VerifyFlow.Standard;
        var row = await _db.AuthOneTimeCodes.FirstOrDefaultAsync(c => c.EmailTokenHash == Hash(tokenHash) && c.Purpose == "recovery", ct);
        if (row == null || row.EmailTokenConsumedUtc != null || row.ExpiresUtc <= Now) return VerifyFlow.Standard;
        if (row.CodeChallenge != null) return VerifyFlow.Standard;
        var target = redirectTo.Length > 0 ? redirectTo : row.RedirectTo;
        return IsLoopbackUrl(target) ? VerifyFlow.Standard : VerifyFlow.WebRecovery;
    }

    /// <summary>
    /// POST of the web set-password page: validates the recovery code, sets the password, confirms the account
    /// if it was unconfirmed, and revokes ALL of the user's refresh tokens (every family — the standard
    /// post-reset session hygiene). Retryable rejections (weak password) happen BEFORE the code is consumed,
    /// so the owner can simply try again from the same link; the code is consumed only on success.
    /// </summary>
    public async Task<AuthUser> ResetPasswordWithRecoveryTokenAsync(string tokenHash, string newPassword, CancellationToken ct)
    {
        var row = await _db.AuthOneTimeCodes.FirstOrDefaultAsync(c => c.EmailTokenHash == Hash(tokenHash) && c.Purpose == "recovery", ct);
        if (row == null || row.EmailTokenConsumedUtc != null || row.ExpiresUtc <= Now)
            throw new GoTrueException(400, "otp_expired", "This password reset link is invalid or has expired.");
        ValidatePassword(newPassword);
        var user = await _db.AuthUsers.FirstAsync(u => u.Id == row.UserId, ct);
        ThrowIfBanned(user);
        row.EmailTokenConsumedUtc = Now;
        user.PasswordHash = _hasher.HashPassword(user, newPassword);
        if (user.EmailConfirmedUtc == null) user.EmailConfirmedUtc = Now;
        user.UpdatedUtc = Now;
        var tokens = await _db.AuthRefreshTokens.Where(t => t.UserId == user.Id && t.RevokedUtc == null).ToListAsync(ct);
        foreach (var t in tokens) t.RevokedUtc = Now;
        await _db.SaveChangesAsync(ct);
        return user;
    }

    private static bool IsLoopbackUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
         (IPAddress.TryParse(uri.Host, out var ip) && IPAddress.IsLoopback(ip)));

    // ---------- authenticated user operations ----------

    public async Task<AuthUser> GetUserAsync(Guid userId, CancellationToken ct)
    {
        var user = await _db.AuthUsers.FirstOrDefaultAsync(u => u.Id == userId, ct) ?? throw new GoTrueException(404, "user_not_found", "User not found");
        ThrowIfBanned(user);
        return user;
    }

    /// <summary>PUT /user: sets a new password for the session's user (used after recovery and from Account).</summary>
    public async Task<AuthUser> UpdatePasswordAsync(Guid userId, string newPassword, CancellationToken ct)
    {
        ValidatePassword(newPassword);
        var user = await GetUserAsync(userId, ct);
        user.PasswordHash = _hasher.HashPassword(user, newPassword);
        user.UpdatedUtc = Now;
        await _db.SaveChangesAsync(ct);
        return user;
    }

    /// <summary>POST /logout: revokes every refresh token of the caller's session (GoTrue's default global scope ends the session).</summary>
    public async Task LogoutAsync(Guid userId, string? sessionIdClaim, CancellationToken ct)
    {
        var tokens = await _db.AuthRefreshTokens.Where(t => t.UserId == userId && t.RevokedUtc == null).ToListAsync(ct);
        foreach (var t in tokens)
            if (sessionIdClaim == null || t.SessionId.ToString() == sessionIdClaim) t.RevokedUtc = Now;
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>Resolves the user id of a self-issued access token already validated by the JWT middleware.</summary>
    public static Guid UserIdOf(ClaimsPrincipal p) =>
        Guid.TryParse(p.FindFirst("sub")?.Value ?? p.FindFirst(ClaimTypes.NameIdentifier)?.Value, out var id)
            ? id : throw new GoTrueException(401, "invalid_token", "Invalid token");

    // ---------- internals ----------

    private async Task SendOneTimeAsync(AuthUser user, string purpose, string? codeChallenge, string redirectTo, CancellationToken ct)
    {
        var token = NewSecret();
        _db.AuthOneTimeCodes.Add(new AuthOneTimeCode
        {
            Id = Guid.NewGuid(), UserId = user.Id, Purpose = purpose, EmailTokenHash = Hash(token),
            CodeChallenge = codeChallenge, RedirectTo = redirectTo,
            CreatedUtc = Now, ExpiresUtc = Now.AddMinutes(_opt.OneTimeCodeLifetimeMinutes),
        });
        await _db.SaveChangesAsync(ct);
        var type = purpose == "signup" ? "signup" : purpose;
        var verify = $"{_opt.Issuer.TrimEnd('/')}/verify?token_hash={Uri.EscapeDataString(token)}&type={type}&redirect_to={Uri.EscapeDataString(redirectTo)}";
        await _mail.SendAsync(new AuthEmail(user.Email, purpose, verify), ct);
    }

    private async Task<IssuedSession> CreateSessionAsync(AuthUser user, string method, CancellationToken ct) =>
        await IssueTokensAsync(user, Guid.NewGuid(), Guid.NewGuid(), Now, method, ct, save: true);

    private async Task<IssuedSession> IssueTokensAsync(AuthUser user, Guid sessionId, Guid familyId, DateTime authenticatedUtc, string method, CancellationToken ct, bool save)
    {
        var refresh = NewSecret();
        _db.AuthRefreshTokens.Add(new AuthRefreshToken
        {
            Id = Guid.NewGuid(), UserId = user.Id, SessionId = sessionId, FamilyId = familyId, TokenHash = Hash(refresh),
            AuthenticatedUtc = authenticatedUtc, CreatedUtc = Now, ExpiresUtc = Now.AddDays(_opt.RefreshTokenLifetimeDays),
        });
        user.LastSignInUtc = Now;
        user.UpdatedUtc = Now;
        if (save) await _db.SaveChangesAsync(ct);
        var now = _time.GetUtcNow();
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = _opt.Issuer,
            Audience = _auth.Audience,
            Subject = new ClaimsIdentity(new[]
            {
                new Claim("sub", user.Id.ToString()),
                new Claim("email", user.Email),
                new Claim("role", "authenticated"),
                new Claim("session_id", sessionId.ToString()),
                new Claim("aal", "aal1"),
            }),
            Claims = new Dictionary<string, object>
            {
                ["amr"] = new object[] { new Dictionary<string, object> { ["method"] = method, ["timestamp"] = new DateTimeOffset(authenticatedUtc, TimeSpan.Zero).ToUnixTimeSeconds() } },
            },
            NotBefore = now.UtcDateTime, IssuedAt = now.UtcDateTime,
            Expires = now.UtcDateTime.AddSeconds(_opt.AccessTokenLifetimeSeconds),
            SigningCredentials = _keys.Credentials,
        };
        var access = new JsonWebTokenHandler().CreateToken(descriptor);
        return new IssuedSession(user, access, refresh, sessionId, _opt.AccessTokenLifetimeSeconds);
    }

    private async Task RevokeFamilyAsync(Guid familyId, CancellationToken ct)
    {
        var tokens = await _db.AuthRefreshTokens.Where(t => t.FamilyId == familyId && t.RevokedUtc == null).ToListAsync(ct);
        foreach (var t in tokens) t.RevokedUtc = Now;
        await _db.SaveChangesAsync(ct);
    }

    private void ThrowIfBanned(AuthUser user)
    {
        if (user.BannedUntilUtc is { } until && until > Now)
            throw new GoTrueException(403, "user_banned", "User is banned");
    }

    /// <summary>Where a signup confirmation lands when the client passed no redirect_to: the backend's own /auth/confirmed page.</summary>
    private string DefaultConfirmedRedirect() =>
        _product.PublicBaseUrl.Length > 0 ? _product.PublicBaseUrl.TrimEnd('/') + "/auth/confirmed" : _opt.Issuer;

    private void ValidateEmail(string email)
    {
        var at = email.IndexOf('@');
        if (email.Length is 0 or > 320 || at < 1 || email.IndexOf('@', at + 1) >= 0 || !email[(at + 1)..].Contains('.') || email.Any(char.IsWhiteSpace))
            throw new GoTrueException(422, "validation_failed", "Unable to validate email address: invalid format");
    }

    private void ValidatePassword(string password)
    {
        if (password.Length < _opt.MinimumPasswordLength)
            throw new GoTrueException(422, "weak_password", $"Password should be at least {_opt.MinimumPasswordLength} characters.");
    }

    private static string NormalizeEmail(string email) => email.Trim().ToLowerInvariant();
    private static string NewSecret() => Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
    private static string Hash(string secret) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));
    private static string PkceChallenge(string verifier) => Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
    private static bool FixedEquals(string a, string b) =>
        a.Length == b.Length && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(a), Encoding.ASCII.GetBytes(b));
}
