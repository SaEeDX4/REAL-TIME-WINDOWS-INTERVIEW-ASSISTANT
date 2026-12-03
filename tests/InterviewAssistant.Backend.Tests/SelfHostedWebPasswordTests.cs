using System.Net;
using System.Text.Json;

namespace InterviewAssistant.Backend.Tests;

/// <summary>
/// Stage 5 contract tests for the WEB set-password flow: a recovery link opened in a plain browser (no app
/// PKCE in play, non-loopback redirect) lands on a self-contained set-password page; the page's GET never
/// consumes the code, its POST sets the password (confirming an unconfirmed account and revoking existing
/// sessions), retryable failures (mismatch, weak password) leave the code usable, and the app's PKCE
/// recovery flow is byte-for-byte the old behaviour.
/// </summary>
public class SelfHostedWebPasswordTests : IClassFixture<SelfHostedAuthFactory>
{
    private readonly SelfHostedAuthFactory _f;
    public SelfHostedWebPasswordTests(SelfHostedAuthFactory f) => _f = f;

    private static async Task<JsonDocument> Body(HttpResponseMessage resp) => JsonDocument.Parse(await resp.Content.ReadAsStringAsync());

    private async Task<HttpResponseMessage> Post(string path, object body) =>
        await _f.CreateClient().SendAsync(_f.AuthRequest(HttpMethod.Post, path, body));

    private async Task<HttpResponseMessage> PostForm(string path, Dictionary<string, string> fields) =>
        await _f.CreateClient().PostAsync(path, new FormUrlEncodedContent(fields));

    /// <summary>Signs up and confirms through the signup verify link (no PKCE challenge involved).</summary>
    private async Task SignUpAndConfirm(string email, string password)
    {
        Assert.Equal(HttpStatusCode.OK, (await Post("/auth/v1/signup", new { email, password })).StatusCode);
        var path = new Uri(_f.Mail.LastFor("signup").VerifyUrl).PathAndQuery;
        var resp = await _f.NoRedirectClient().SendAsync(_f.AuthRequest(HttpMethod.Get, path));
        Assert.Equal(HttpStatusCode.Redirect, resp.StatusCode);
    }

    /// <summary>Requests a recovery WITHOUT a code challenge and with a non-loopback redirect (the web flow's shape) and returns the e-mailed verify path.</summary>
    private async Task<string> WebRecoveryVerifyPath(string email)
    {
        var resp = await Post("/auth/v1/recover?redirect_to=https://selfhost.test/auth/confirmed", new { email });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        return new Uri(_f.Mail.LastFor("recovery").VerifyUrl).PathAndQuery;
    }

    /// <summary>Follows the verify link of a web recovery: asserts it redirects to the set-password page and returns the token_hash.</summary>
    private async Task<string> FollowVerifyToResetPage(string verifyPath)
    {
        var resp = await _f.NoRedirectClient().SendAsync(_f.AuthRequest(HttpMethod.Get, verifyPath));
        Assert.Equal(HttpStatusCode.Redirect, resp.StatusCode);
        var location = resp.Headers.Location!.ToString();
        Assert.StartsWith("/auth/v1/reset-password?token_hash=", location);
        return System.Web.HttpUtility.ParseQueryString(new Uri("https://selfhost.test" + location).Query)["token_hash"]!;
    }

    private async Task<HttpResponseMessage> SubmitReset(string tokenHash, string password, string confirm) =>
        await PostForm("/auth/v1/reset-password", new()
        {
            ["token_hash"] = tokenHash,
            ["password"] = password,
            ["confirm_password"] = confirm,
        });

    [Fact]
    public async Task WebRecovery_SetsPasswordConfirmsAccountAndConsumesCode()
    {
        var email = $"webpw-{Guid.NewGuid():n}@example.test";
        // Sign up but do NOT confirm: the account starts unconfirmed (password sign-in would be refused).
        Assert.Equal(HttpStatusCode.OK, (await Post("/auth/v1/signup", new { email, password = "signup-password-1" })).StatusCode);
        var unconfirmed = await Post("/auth/v1/token?grant_type=password", new { email, password = "signup-password-1" });
        Assert.Equal("email_not_confirmed", (await Body(unconfirmed)).RootElement.GetProperty("error_code").GetString());

        var tokenHash = await FollowVerifyToResetPage(await WebRecoveryVerifyPath(email));

        // GET of the page serves the form and does NOT consume the code (proven by everything below working).
        var page = await _f.CreateClient().GetAsync("/auth/v1/reset-password?token_hash=" + Uri.EscapeDataString(tokenHash));
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("text/html", page.Content.Headers.ContentType?.MediaType);
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains("Interview Assistant", html);
        Assert.Contains("name=\"password\"", html);
        Assert.DoesNotContain("Supabase", html);

        // A typo (mismatched confirmation) is retryable: error page, code untouched.
        var mismatch = await SubmitReset(tokenHash, "brand-new-password-1", "brand-new-password-2");
        Assert.Equal(HttpStatusCode.BadRequest, mismatch.StatusCode);
        Assert.Contains("do not match", await mismatch.Content.ReadAsStringAsync());

        // A weak password is retryable too.
        var weak = await SubmitReset(tokenHash, "123", "123");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, weak.StatusCode); // the module's canonical weak_password status
        Assert.Contains("at least", await weak.Content.ReadAsStringAsync());

        // The real submit: success page, password set, account confirmed as a side effect.
        var ok = await SubmitReset(tokenHash, "brand-new-password-1", "brand-new-password-1");
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Contains("Password set", await ok.Content.ReadAsStringAsync());

        var login = await Post("/auth/v1/token?grant_type=password", new { email, password = "brand-new-password-1" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var oldLogin = await Post("/auth/v1/token?grant_type=password", new { email, password = "signup-password-1" });
        Assert.Equal("invalid_credentials", (await Body(oldLogin)).RootElement.GetProperty("error_code").GetString());

        // The code is single-use: a second submit is a final error, not the form.
        var reuse = await SubmitReset(tokenHash, "another-password-1", "another-password-1");
        Assert.Equal(HttpStatusCode.BadRequest, reuse.StatusCode);
        Assert.Contains("invalid or has expired", await reuse.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task WebRecovery_RevokesExistingSessions()
    {
        var email = $"webpw-revoke-{Guid.NewGuid():n}@example.test";
        await SignUpAndConfirm(email, "first-password-1");
        var login = await Body(await Post("/auth/v1/token?grant_type=password", new { email, password = "first-password-1" }));
        var refresh = login.RootElement.GetProperty("refresh_token").GetString()!;

        var tokenHash = await FollowVerifyToResetPage(await WebRecoveryVerifyPath(email));
        Assert.Equal(HttpStatusCode.OK, (await SubmitReset(tokenHash, "second-password-1", "second-password-1")).StatusCode);

        // The pre-reset session's refresh token is dead after the password reset.
        var rotated = await Post("/auth/v1/token?grant_type=refresh_token", new { refresh_token = refresh });
        Assert.Equal(HttpStatusCode.BadRequest, rotated.StatusCode);
    }

    [Fact]
    public async Task WebRecovery_ExpiredCodeIsRejected()
    {
        var email = $"webpw-expired-{Guid.NewGuid():n}@example.test";
        await SignUpAndConfirm(email, "first-password-1");
        var verifyPath = await WebRecoveryVerifyPath(email);
        var tokenHash = System.Web.HttpUtility.ParseQueryString(new Uri("https://selfhost.test" + verifyPath).Query)["token_hash"]!;

        _f.Time.Advance(TimeSpan.FromMinutes(61)); // OneTimeCodeLifetimeMinutes is 60

        var resp = await SubmitReset(tokenHash, "second-password-1", "second-password-1");
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Contains("invalid or has expired", await resp.Content.ReadAsStringAsync());
        // And the password was NOT changed.
        Assert.Equal(HttpStatusCode.OK, (await Post("/auth/v1/token?grant_type=password", new { email, password = "first-password-1" })).StatusCode);
    }

    [Fact]
    public async Task PkceRecovery_StillRedirectsToLoopbackWithCode()
    {
        var email = $"webpw-pkce-{Guid.NewGuid():n}@example.test";
        await SignUpAndConfirm(email, "first-password-1");
        var verifier = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var challenge = Microsoft.IdentityModel.Tokens.Base64UrlEncoder.Encode(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(verifier)));
        var resp = await Post("/auth/v1/recover?redirect_to=http://127.0.0.1:8912/", new { email, code_challenge = challenge, code_challenge_method = "s256" });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var verifyPath = new Uri(_f.Mail.LastFor("recovery").VerifyUrl).PathAndQuery;
        var verify = await _f.NoRedirectClient().SendAsync(_f.AuthRequest(HttpMethod.Get, verifyPath));
        Assert.Equal(HttpStatusCode.Redirect, verify.StatusCode);
        var location = verify.Headers.Location!.ToString();
        Assert.StartsWith("http://127.0.0.1:8912/", location); // the app's loopback listener, NOT the web page
        Assert.Contains("code=", location);
        Assert.DoesNotContain("reset-password", location);
    }
}
