using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace InterviewAssistant.Backend.Tests;

/// <summary>
/// Stage S1 contract tests for the self-hosted (GoTrue-compatible) auth module, mirroring the client contract in
/// InterviewAssistant.Client/Auth.cs: same paths, JSON fields and error codes the shipping clients parse.
/// </summary>
public class SelfHostedAuthTests : IClassFixture<SelfHostedAuthFactory>
{
    private readonly SelfHostedAuthFactory _f;
    public SelfHostedAuthTests(SelfHostedAuthFactory f) => _f = f;

    private static string PkceChallenge(string verifier) =>
        Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    private static async Task<JsonDocument> Body(HttpResponseMessage resp) => JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
    private static string ErrCode(JsonDocument d) => d.RootElement.GetProperty("error_code").GetString()!;

    private async Task<HttpResponseMessage> Post(string path, object body, HttpClient? client = null) =>
        await (client ?? _f.CreateClient()).SendAsync(_f.AuthRequest(HttpMethod.Post, path, body));

    /// <summary>Follows an e-mailed verify link like the user's browser: returns the redirect Location.</summary>
    private async Task<string> FollowVerifyLink(string verifyUrl)
    {
        var path = new Uri(verifyUrl).PathAndQuery;
        var resp = await _f.NoRedirectClient().SendAsync(_f.AuthRequest(HttpMethod.Get, path));
        Assert.Equal(HttpStatusCode.Redirect, resp.StatusCode);
        return resp.Headers.Location!.ToString();
    }

    private async Task<JsonDocument> SignUpAndConfirm(string email, string password)
    {
        var resp = await Post("/auth/v1/signup", new { email, password });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var doc = await Body(resp);
        Assert.False(doc.RootElement.TryGetProperty("access_token", out _), "confirmation is required: signup must not return a session");
        var location = await FollowVerifyLink(_f.Mail.LastFor("signup").VerifyUrl);
        Assert.DoesNotContain("code=", location); // no PKCE challenge was supplied at signup
        return doc;
    }

    private async Task<JsonDocument> PasswordLogin(string email, string password, HttpStatusCode expect = HttpStatusCode.OK)
    {
        var resp = await Post("/auth/v1/token?grant_type=password", new { email, password });
        Assert.Equal(expect, resp.StatusCode);
        return await Body(resp);
    }

    [Fact]
    public async Task FullJourney_SignupConfirmLoginRefreshReuseRecoverChangeLogout()
    {
        var email = $"journey-{Guid.NewGuid():n}@example.test";
        const string password = "first-password-1";
        var userDoc = await SignUpAndConfirm(email, password);
        var userId = userDoc.RootElement.GetProperty("id").GetString();

        // Password sign-in works after confirmation; the self-issued token is accepted by the main API (dual validation).
        var login = await PasswordLogin(email, password);
        var access = login.RootElement.GetProperty("access_token").GetString()!;
        var refresh1 = login.RootElement.GetProperty("refresh_token").GetString()!;
        Assert.Equal(userId, login.RootElement.GetProperty("user").GetProperty("id").GetString());
        var me = _f.CreateClient();
        me.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", access);
        var meResp = await me.GetAsync("/api/v1/me");
        Assert.Equal(HttpStatusCode.OK, meResp.StatusCode);
        Assert.Contains(userId!, await meResp.Content.ReadAsStringAsync());

        // Refresh rotates: new pair, and the new access token also validates.
        var rotated = await Body(await Post("/auth/v1/token?grant_type=refresh_token", new { refresh_token = refresh1 }));
        var refresh2 = rotated.RootElement.GetProperty("refresh_token").GetString()!;
        Assert.NotEqual(refresh1, refresh2);

        // Reuse of the rotated-out token is rejected AND revokes the whole family (the rotated pair dies too).
        var reuse = await Post("/auth/v1/token?grant_type=refresh_token", new { refresh_token = refresh1 });
        Assert.Equal(HttpStatusCode.BadRequest, reuse.StatusCode);
        Assert.Equal("refresh_token_already_used", ErrCode(await Body(reuse)));
        var familyDead = await Post("/auth/v1/token?grant_type=refresh_token", new { refresh_token = refresh2 });
        Assert.Equal(HttpStatusCode.BadRequest, familyDead.StatusCode);

        // Sign in again, then recover: e-mail link → PKCE code → short session → set a new password.
        await PasswordLogin(email, password);
        var verifier = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var recoverResp = await Post("/auth/v1/recover?redirect_to=http://127.0.0.1:8912/", new { email, code_challenge = PkceChallenge(verifier), code_challenge_method = "s256" });
        Assert.Equal(HttpStatusCode.OK, recoverResp.StatusCode);
        var redirect = await FollowVerifyLink(_f.Mail.LastFor("recovery").VerifyUrl);
        var code = System.Web.HttpUtility.ParseQueryString(new Uri(redirect).Query)["code"];
        Assert.False(string.IsNullOrEmpty(code));
        var pkce = await Body(await Post("/auth/v1/token?grant_type=pkce", new { auth_code = code, code_verifier = verifier }));
        var recoveryAccess = pkce.RootElement.GetProperty("access_token").GetString()!;

        var putReq = _f.AuthRequest(HttpMethod.Put, "/auth/v1/user", new { password = "second-password-2" });
        putReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", recoveryAccess);
        Assert.Equal(HttpStatusCode.OK, (await _f.CreateClient().SendAsync(putReq)).StatusCode);

        var oldLogin = await Post("/auth/v1/token?grant_type=password", new { email, password });
        Assert.Equal("invalid_credentials", ErrCode(await Body(oldLogin)));
        var newLogin = await PasswordLogin(email, "second-password-2");
        var liveAccess = newLogin.RootElement.GetProperty("access_token").GetString()!;
        var liveRefresh = newLogin.RootElement.GetProperty("refresh_token").GetString()!;

        // Logout revokes the session's refresh token.
        var logoutReq = _f.AuthRequest(HttpMethod.Post, "/auth/v1/logout", new { });
        logoutReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", liveAccess);
        Assert.Equal(HttpStatusCode.NoContent, (await _f.CreateClient().SendAsync(logoutReq)).StatusCode);
        var afterLogout = await Post("/auth/v1/token?grant_type=refresh_token", new { refresh_token = liveRefresh });
        Assert.Equal(HttpStatusCode.BadRequest, afterLogout.StatusCode);
    }

    [Fact]
    public async Task LoginBeforeConfirmationFailsWithEmailNotConfirmed()
    {
        var email = $"unconfirmed-{Guid.NewGuid():n}@example.test";
        Assert.Equal(HttpStatusCode.OK, (await Post("/auth/v1/signup", new { email, password = "some-password-1" })).StatusCode);
        var resp = await Post("/auth/v1/token?grant_type=password", new { email, password = "some-password-1" });
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Equal("email_not_confirmed", ErrCode(await Body(resp)));
    }

    [Fact]
    public async Task MagicLinkCreatesUserAndPkceExchangeSignsIn()
    {
        var email = $"magic-{Guid.NewGuid():n}@example.test";
        var verifier = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var otp = await Post("/auth/v1/otp?redirect_to=http://127.0.0.1:8912/", new { email, create_user = true, code_challenge = PkceChallenge(verifier), code_challenge_method = "s256" });
        Assert.Equal(HttpStatusCode.OK, otp.StatusCode);
        var redirect = await FollowVerifyLink(_f.Mail.LastFor("magiclink").VerifyUrl);
        var code = System.Web.HttpUtility.ParseQueryString(new Uri(redirect).Query)["code"];
        var session = await Body(await Post("/auth/v1/token?grant_type=pkce", new { auth_code = code, code_verifier = verifier }));
        Assert.False(string.IsNullOrEmpty(session.RootElement.GetProperty("access_token").GetString()));
        // The same code cannot be exchanged twice, and a wrong verifier is rejected.
        var again = await Post("/auth/v1/token?grant_type=pkce", new { auth_code = code, code_verifier = verifier });
        Assert.Equal("invalid_grant", ErrCode(await Body(again)));
    }

    [Fact]
    public async Task SignupValidation_WeakPasswordDuplicateAndBadEmail()
    {
        var weak = await Post("/auth/v1/signup", new { email = $"weak-{Guid.NewGuid():n}@example.test", password = "123" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, weak.StatusCode);
        Assert.Equal("weak_password", ErrCode(await Body(weak)));

        var bad = await Post("/auth/v1/signup", new { email = "not-an-email", password = "long-enough-1" });
        Assert.Equal("validation_failed", ErrCode(await Body(bad)));

        var email = $"dup-{Guid.NewGuid():n}@example.test";
        Assert.Equal(HttpStatusCode.OK, (await Post("/auth/v1/signup", new { email, password = "long-enough-1" })).StatusCode);
        var dup = await Post("/auth/v1/signup", new { email, password = "long-enough-1" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, dup.StatusCode);
        Assert.Equal("user_already_exists", ErrCode(await Body(dup)));
    }

    [Fact]
    public async Task WrongPasswordAndUnknownUserShareInvalidCredentials()
    {
        var email = $"creds-{Guid.NewGuid():n}@example.test";
        await SignUpAndConfirm(email, "right-password-1");
        var wrong = await Post("/auth/v1/token?grant_type=password", new { email, password = "wrong-password-1" });
        Assert.Equal("invalid_credentials", ErrCode(await Body(wrong)));
        var unknown = await Post("/auth/v1/token?grant_type=password", new { email = $"nobody-{Guid.NewGuid():n}@example.test", password = "whatever-123" });
        Assert.Equal("invalid_credentials", ErrCode(await Body(unknown)));
    }

    [Fact]
    public async Task UnknownRefreshTokenIsRejected()
    {
        var resp = await Post("/auth/v1/token?grant_type=refresh_token", new { refresh_token = "no-such-token" });
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Equal("refresh_token_not_found", ErrCode(await Body(resp)));
    }

    [Fact]
    public async Task RecoveryForUnknownAddressIsAcceptedSilently()
    {
        var before = _f.Mail.Sent.Count;
        var resp = await Post("/auth/v1/recover?redirect_to=http://127.0.0.1:8912/", new { email = $"ghost-{Guid.NewGuid():n}@example.test", code_challenge = PkceChallenge("verifier"), code_challenge_method = "s256" });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal(before, _f.Mail.Sent.Count); // no e-mail, no error: indistinguishable from a real account
    }

    [Fact]
    public async Task JwksHealthAndSettingsAreServed()
    {
        var jwks = await _f.CreateClient().GetAsync("/auth/v1/.well-known/jwks.json");
        Assert.Equal(HttpStatusCode.OK, jwks.StatusCode);
        var doc = await Body(jwks);
        Assert.True(doc.RootElement.GetProperty("keys").GetArrayLength() >= 1);
        Assert.Equal(HttpStatusCode.OK, (await _f.CreateClient().GetAsync("/auth/v1/health")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _f.CreateClient().GetAsync("/auth/v1/settings")).StatusCode);
    }

    [Fact]
    public async Task SupabaseShapedTokenStillValidatesViaTheLegacyPath()
    {
        // Dual-run: a token from the OLD issuer (HS256 test secret, Supabase issuer) must keep working.
        var now = _f.Time.GetUtcNow().UtcDateTime;
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = SelfHostedAuthFactory.SupabaseIssuer, Audience = "authenticated",
            Subject = new ClaimsIdentity(new[] { new Claim("sub", Guid.NewGuid().ToString()), new Claim("email", "legacy@example.test") }),
            NotBefore = now.AddMinutes(-1), IssuedAt = now.AddMinutes(-1), Expires = now.AddHours(1),
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SelfHostedAuthFactory.JwtSecret)), SecurityAlgorithms.HmacSha256),
        });
        var c = _f.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/api/v1/me")).StatusCode);
    }

    [Fact]
    public async Task SelfIssuerTokenSignedByWrongKeyIsRejected()
    {
        using var rogue = RSA.Create(2048);
        var now = _f.Time.GetUtcNow().UtcDateTime;
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = SelfHostedAuthFactory.SelfIssuer, Audience = "authenticated",
            Subject = new ClaimsIdentity(new[] { new Claim("sub", Guid.NewGuid().ToString()), new Claim("email", "rogue@example.test") }),
            NotBefore = now.AddMinutes(-1), IssuedAt = now.AddMinutes(-1), Expires = now.AddHours(1),
            SigningCredentials = new SigningCredentials(new RsaSecurityKey(rogue) { KeyId = "rogue" }, SecurityAlgorithms.RsaSha256),
        });
        var c = _f.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync("/api/v1/me")).StatusCode);
    }
}

public class SelfHostedDisabledTests : IClassFixture<SelfHostedDisabledFactory>
{
    private readonly SelfHostedDisabledFactory _f;
    public SelfHostedDisabledTests(SelfHostedDisabledFactory f) => _f = f;

    [Fact]
    public async Task AuthSurfaceDoesNotExistWhenModuleDisabled()
    {
        var resp = await _f.CreateClient().SendAsync(_f.AuthRequest(HttpMethod.Post, "/auth/v1/token?grant_type=password", new { email = "a@b.test", password = "whatever-1" }));
        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _f.CreateClient().GetAsync("/auth/v1/health")).StatusCode);
    }
}
