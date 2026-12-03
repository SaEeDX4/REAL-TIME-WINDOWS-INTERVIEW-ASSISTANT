using System.Text.Json;
using System.Text.Json.Nodes;
using InterviewAssistant.Backend.Data;
using InterviewAssistant.Backend.Infrastructure;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace InterviewAssistant.Backend.Auth;

/// <summary>
/// The GoTrue-compatible HTTP surface of the self-hosted auth module, mapped under /auth/v1 ONLY when
/// Auth:SelfHosted:Enabled is set (Program.cs). Response shapes and error codes mirror Supabase Auth so the
/// shipping clients (Auth.cs) work unmodified: they read access_token / refresh_token / expires_in / user.{id,email}
/// from token responses and error_code / msg from failures.
/// </summary>
public static class SelfHostedAuthEndpoints
{
    public static void MapSelfHostedAuth(this WebApplication app)
    {
        var g = app.MapGroup("/auth/v1");

        g.MapGet("/health", () => Results.Json(new JsonObject { ["status"] = "ok", ["name"] = "gotrue-compatible-selfhosted", ["version"] = "1.0.0" }));

        g.MapGet("/.well-known/jwks.json", (AuthSigningKeyProvider keys) =>
            Results.Content(keys.JwksJson(), "application/json"));

        g.MapGet("/settings", (IOptions<AuthOptions> auth) =>
        {
            var o = auth.Value.SelfHosted;
            return Results.Json(new JsonObject
            {
                ["external"] = new JsonObject { ["email"] = true },
                ["disable_signup"] = false,
                ["mailer_autoconfirm"] = !o.RequireEmailConfirmation,
                ["phone_autoconfirm"] = false,
                ["sms_enabled"] = false,
                ["saml_enabled"] = false,
                ["password_min_length"] = o.MinimumPasswordLength,
            });
        });

        g.MapPost("/signup", async (HttpContext ctx, SelfHostedAuthService svc, IOptions<AuthOptions> auth, CancellationToken ct) =>
        {
            if (!CheckApiKey(ctx, auth)) return ApiKeyError();
            var body = await ReadBody(ctx, ct);
            var (user, session) = await svc.SignUpAsync(Str(body, "email") ?? "", Str(body, "password") ?? "",
                ctx.Request.Query.TryGetValue("redirect_to", out var r) ? r.ToString() : null, ct);
            return session == null ? Results.Json(UserJson(user)) : Results.Json(SessionJson(session));
        });

        g.MapPost("/token", async (HttpContext ctx, SelfHostedAuthService svc, IOptions<AuthOptions> auth, CancellationToken ct) =>
        {
            if (!CheckApiKey(ctx, auth)) return ApiKeyError();
            var body = await ReadBody(ctx, ct);
            var grant = ctx.Request.Query.TryGetValue("grant_type", out var gv) ? gv.ToString() : "";
            var session = grant switch
            {
                "password" => await svc.PasswordGrantAsync(Str(body, "email") ?? "", Str(body, "password") ?? "", ct),
                "pkce" => await svc.PkceGrantAsync(Str(body, "auth_code") ?? "", Str(body, "code_verifier") ?? "", ct),
                "refresh_token" => await svc.RefreshGrantAsync(Str(body, "refresh_token") ?? "", ct),
                _ => throw new GoTrueException(400, "unsupported_grant_type", $"Unsupported grant_type: {grant}"),
            };
            return Results.Json(SessionJson(session));
        });

        g.MapPost("/otp", async (HttpContext ctx, SelfHostedAuthService svc, IOptions<AuthOptions> auth, CancellationToken ct) =>
        {
            if (!CheckApiKey(ctx, auth)) return ApiKeyError();
            var body = await ReadBody(ctx, ct);
            await svc.SendMagicLinkAsync(Str(body, "email") ?? "", Bool(body, "create_user", true),
                Str(body, "code_challenge"), RedirectTo(ctx, body), ct);
            return Results.Json(new JsonObject());
        });

        g.MapPost("/recover", async (HttpContext ctx, SelfHostedAuthService svc, IOptions<AuthOptions> auth, CancellationToken ct) =>
        {
            if (!CheckApiKey(ctx, auth)) return ApiKeyError();
            var body = await ReadBody(ctx, ct);
            await svc.SendRecoveryAsync(Str(body, "email") ?? "", Str(body, "code_challenge"), RedirectTo(ctx, body), ct);
            return Results.Json(new JsonObject());
        });

        g.MapGet("/verify", async (HttpContext ctx, SelfHostedAuthService svc, CancellationToken ct) =>
        {
            var q = ctx.Request.Query;
            var tokenHash = q.TryGetValue("token_hash", out var t) ? t.ToString() : "";
            var type = q.TryGetValue("type", out var ty) ? ty.ToString() : "";
            var redirectTo = q.TryGetValue("redirect_to", out var r) ? r.ToString() : "";
            // Web set-password flow (stage 5): a recovery link opened in a plain browser — no app PKCE in
            // play, non-loopback redirect; see SelfHostedAuthService.PeekVerifyFlowAsync for the exact rule —
            // goes to the set-password page with the token INTACT. /verify must not consume it here; the
            // page's POST consumes it when the password is actually set.
            if (await svc.PeekVerifyFlowAsync(tokenHash, type, redirectTo, ct) == SelfHostedAuthService.VerifyFlow.WebRecovery)
                return Results.Redirect("/auth/v1/reset-password?token_hash=" + Uri.EscapeDataString(tokenHash));
            var target = await svc.VerifyEmailTokenAsync(tokenHash, type, redirectTo, ct);
            return Results.Redirect(target);
        });

        // The browser set-password page (stage 5): how an owner sets a password from a phone browser with no
        // app and no e-mail client round-trip beyond opening the link. GET never consumes the code.
        g.MapGet("/reset-password", (HttpContext ctx) =>
        {
            var tokenHash = ctx.Request.Query.TryGetValue("token_hash", out var t) ? t.ToString() : "";
            return tokenHash.Length == 0
                ? Html(ResetPasswordPages.Error("This password reset link is invalid or has expired."), 400)
                : Html(ResetPasswordPages.Form(tokenHash, null), 200);
        });

        g.MapPost("/reset-password", async (HttpContext ctx, SelfHostedAuthService svc, CancellationToken ct) =>
        {
            if (!ctx.Request.HasFormContentType)
                return Html(ResetPasswordPages.Error("This password reset link is invalid or has expired."), 400);
            var form = await ctx.Request.ReadFormAsync(ct);
            var tokenHash = form["token_hash"].ToString();
            var password = form["password"].ToString();
            var confirm = form["confirm_password"].ToString();
            if (tokenHash.Length == 0)
                return Html(ResetPasswordPages.Error("This password reset link is invalid or has expired."), 400);
            // A mismatch is the owner's typo, not a spent link: show the form again, code untouched.
            if (password != confirm)
                return Html(ResetPasswordPages.Form(tokenHash, "The two passwords do not match. Please try again."), 400);
            try
            {
                await svc.ResetPasswordWithRecoveryTokenAsync(tokenHash, password, ct);
                return Html(ResetPasswordPages.Success(), 200);
            }
            catch (GoTrueException ex)
            {
                // A weak password is likewise retryable (the service did not consume the code): back to the
                // form. Anything else (invalid/expired/used link) is final and gets the plain error page.
                return ex.Code == "weak_password"
                    ? Html(ResetPasswordPages.Form(tokenHash, ex.Message), ex.Status)
                    : Html(ResetPasswordPages.Error(ex.Message), ex.Status);
            }
        });

        g.MapGet("/user", async (HttpContext ctx, SelfHostedAuthService svc, AuthSigningKeyProvider keys, IOptions<AuthOptions> auth, TimeProvider time, CancellationToken ct) =>
        {
            if (!CheckApiKey(ctx, auth)) return ApiKeyError();
            var user = await svc.GetUserAsync(SelfHostedAuthService.UserIdOf(await ValidateSelfToken(ctx, keys, auth, time)), ct);
            return Results.Json(UserJson(user));
        });

        g.MapPut("/user", async (HttpContext ctx, SelfHostedAuthService svc, AuthSigningKeyProvider keys, IOptions<AuthOptions> auth, TimeProvider time, CancellationToken ct) =>
        {
            if (!CheckApiKey(ctx, auth)) return ApiKeyError();
            var body = await ReadBody(ctx, ct);
            var user = await svc.UpdatePasswordAsync(SelfHostedAuthService.UserIdOf(await ValidateSelfToken(ctx, keys, auth, time)), Str(body, "password") ?? "", ct);
            return Results.Json(UserJson(user));
        });

        g.MapPost("/logout", async (HttpContext ctx, SelfHostedAuthService svc, AuthSigningKeyProvider keys, IOptions<AuthOptions> auth, TimeProvider time, CancellationToken ct) =>
        {
            if (!CheckApiKey(ctx, auth)) return ApiKeyError();
            var principal = await ValidateSelfToken(ctx, keys, auth, time);
            await svc.LogoutAsync(SelfHostedAuthService.UserIdOf(principal), principal.FindFirst("session_id")?.Value, ct);
            return Results.NoContent();
        });
    }

    /// <summary>Translates GoTrueExceptions thrown anywhere under /auth/v1 into GoTrue's error JSON. Registered by Program.cs when the module is enabled.</summary>
    public static async Task GoTrueErrorMiddleware(HttpContext ctx, Func<Task> next)
    {
        try { await next(); }
        catch (GoTrueException ex)
        {
            ctx.Response.StatusCode = ex.Status;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync(new JsonObject
            {
                ["code"] = ex.Status,
                ["error_code"] = ex.Code,
                ["msg"] = ex.Message,
                ["error"] = ex.Code,
                ["error_description"] = ex.Message,
            }.ToJsonString());
        }
    }

    // ---------- helpers ----------

    private static IResult Html(string body, int status) =>
        Results.Content(body, "text/html; charset=utf-8", statusCode: status);

    private static bool CheckApiKey(HttpContext ctx, IOptions<AuthOptions> auth)
    {
        var key = auth.Value.SelfHosted.ApiKey;
        return key.Length == 0 || (ctx.Request.Headers.TryGetValue("apikey", out var sent) && sent.ToString() == key);
    }

    private static IResult ApiKeyError() => Results.Json(
        new JsonObject { ["code"] = 401, ["error_code"] = "unauthorized", ["msg"] = "Invalid API key" }, statusCode: 401);

    private static async Task<System.Security.Claims.ClaimsPrincipal> ValidateSelfToken(HttpContext ctx, AuthSigningKeyProvider keys, IOptions<AuthOptions> auth, TimeProvider time)
    {
        var header = ctx.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            throw new GoTrueException(401, "invalid_token", "Missing bearer token");
        var o = auth.Value.SelfHosted;
        var result = await new JsonWebTokenHandler().ValidateTokenAsync(header["Bearer ".Length..], new TokenValidationParameters
        {
            ValidateIssuer = true, ValidIssuer = o.Issuer,
            ValidateAudience = true, ValidAudience = auth.Value.Audience,
            // Lifetime is checked manually below against the injected TimeProvider (same clock the tokens were
            // issued with and the same one JwtBearer is configured with in Program.cs).
            ValidateLifetime = false,
            ValidateIssuerSigningKey = true, IssuerSigningKey = keys.Key,
        });
        if (!result.IsValid) throw new GoTrueException(401, "invalid_token", "Invalid or expired token");
        var expClaim = result.ClaimsIdentity?.FindFirst("exp")?.Value;
        if (expClaim == null || !long.TryParse(expClaim, out var exp) ||
            DateTimeOffset.FromUnixTimeSeconds(exp) + TimeSpan.FromSeconds(30) <= time.GetUtcNow())
            throw new GoTrueException(401, "invalid_token", "Invalid or expired token");
        return result.ClaimsIdentity == null ? throw new GoTrueException(401, "invalid_token", "Invalid token") : new System.Security.Claims.ClaimsPrincipal(result.ClaimsIdentity);
    }

    private static async Task<JsonObject> ReadBody(HttpContext ctx, CancellationToken ct)
    {
        try
        {
            var node = await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ct);
            return node as JsonObject ?? new JsonObject();
        }
        catch (JsonException) { throw new GoTrueException(400, "invalid_request", "Request body is not valid JSON"); }
    }

    private static string? Str(JsonObject body, string name) =>
        body.TryGetPropertyValue(name, out var v) && v is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : null;

    private static bool Bool(JsonObject body, string name, bool fallback) =>
        body.TryGetPropertyValue(name, out var v) && v is JsonValue jv && jv.TryGetValue<bool>(out var b) ? b : fallback;

    private static string RedirectTo(HttpContext ctx, JsonObject body) =>
        ctx.Request.Query.TryGetValue("redirect_to", out var r) ? r.ToString() : Str(body, "redirect_to") ?? "";

    private static JsonObject UserJson(AuthUser u) => new()
    {
        ["id"] = u.Id.ToString(),
        ["aud"] = "authenticated",
        ["role"] = "authenticated",
        ["email"] = u.Email,
        ["email_confirmed_at"] = u.EmailConfirmedUtc is { } c ? Iso(c) : null,
        ["phone"] = "",
        ["last_sign_in_at"] = u.LastSignInUtc is { } l ? Iso(l) : null,
        ["app_metadata"] = new JsonObject { ["provider"] = "email", ["providers"] = new JsonArray("email") },
        ["user_metadata"] = new JsonObject(),
        ["identities"] = new JsonArray(),
        ["created_at"] = Iso(u.CreatedUtc),
        ["updated_at"] = Iso(u.UpdatedUtc),
        ["is_anonymous"] = false,
    };

    private static JsonObject SessionJson(IssuedSession s) => new()
    {
        ["access_token"] = s.AccessToken,
        ["token_type"] = "bearer",
        ["expires_in"] = s.ExpiresIn,
        ["expires_at"] = DateTimeOffset.UtcNow.AddSeconds(s.ExpiresIn).ToUnixTimeSeconds(),
        ["refresh_token"] = s.RefreshToken,
        ["user"] = UserJson(s.User),
    };

    private static string Iso(DateTime utc) => new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToString("o");
}

/// <summary>
/// The self-contained HTML of the web set-password flow (stage 5): one inline-styled, mobile-friendly page
/// per state — the form, success, and a plain error page. No external assets, no third-party branding; the
/// product name is Interview Assistant. All interpolated values are HTML-encoded.
/// </summary>
internal static class ResetPasswordPages
{
    private const string Css = """
        * { box-sizing: border-box; }
        body { margin: 0; font-family: -apple-system, "Segoe UI", Roboto, Helvetica, Arial, sans-serif; background: #f4f5f7; color: #1c1e21; }
        .card { max-width: 420px; margin: 8vh auto; background: #fff; border-radius: 12px; padding: 28px 24px; box-shadow: 0 2px 12px rgba(0,0,0,.08); }
        h1 { font-size: 20px; margin: 0 0 6px; }
        p { font-size: 15px; line-height: 1.5; color: #444; }
        label { display: block; font-size: 14px; font-weight: 600; margin: 16px 0 6px; }
        input { width: 100%; padding: 12px; font-size: 16px; border: 1px solid #c9ccd1; border-radius: 8px; }
        button { width: 100%; margin-top: 22px; padding: 13px; font-size: 16px; font-weight: 600; color: #fff; background: #14532d; border: 0; border-radius: 8px; cursor: pointer; }
        .error { background: #fdecea; color: #8f1d13; border-radius: 8px; padding: 10px 12px; font-size: 14px; }
        .brand { font-size: 13px; letter-spacing: .08em; text-transform: uppercase; color: #6b7280; margin-bottom: 10px; }
        """;

    private static string Page(string title, string inner) => $$"""
        <!DOCTYPE html>
        <html lang="en">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <title>{{System.Net.WebUtility.HtmlEncode(title)}}</title>
        <style>{{Css}}</style>
        </head>
        <body>
        <main class="card">
        <div class="brand">Interview Assistant</div>
        {{inner}}
        </main>
        </body>
        </html>
        """;

    public static string Form(string tokenHash, string? error)
    {
        var errorBlock = error == null ? "" : $"""<p class="error">{System.Net.WebUtility.HtmlEncode(error)}</p>""";
        var inner = $$"""
            <h1>Set your password</h1>
            <p>Choose a new password for your Interview Assistant account.</p>
            {{errorBlock}}
            <form method="post" action="/auth/v1/reset-password">
            <input type="hidden" name="token_hash" value="{{System.Net.WebUtility.HtmlEncode(tokenHash)}}">
            <label for="password">New password</label>
            <input id="password" name="password" type="password" autocomplete="new-password" required>
            <label for="confirm_password">Confirm new password</label>
            <input id="confirm_password" name="confirm_password" type="password" autocomplete="new-password" required>
            <button type="submit">Set password</button>
            </form>
            """;
        return Page("Set your password — Interview Assistant", inner);
    }

    public static string Success() => Page("Password set — Interview Assistant", """
        <h1>Password set</h1>
        <p>Your password has been set. You can now sign in in the Interview Assistant app with your new password.</p>
        """);

    public static string Error(string message) => Page("Link problem — Interview Assistant", $$"""
        <h1>This link can't be used</h1>
        <p class="error">{{System.Net.WebUtility.HtmlEncode(message)}}</p>
        <p>Password reset links work only once and expire after a while. Open the Interview Assistant app and request a new password reset, then use the newest link.</p>
        """);
}
