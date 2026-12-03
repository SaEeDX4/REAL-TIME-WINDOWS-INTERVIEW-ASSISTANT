namespace InterviewAssistant.Backend.Infrastructure;

public sealed class AuthOptions
{
    /// <summary>Supabase issuer, e.g. https://PROJECT.supabase.co/auth/v1</summary>
    public string Issuer { get; set; } = "";
    public string Audience { get; set; } = "authenticated";
    /// <summary>JWKS (asymmetric signing keys, required in production). HS256 JwtSecret is for local development/tests only.</summary>
    public string JwksUrl { get; set; } = "";
    public string JwtSecret { get; set; } = "";
    public List<Guid> AdminUserIds { get; set; } = new();
    /// <summary>Supabase project URL for the desktop; derived from <see cref="Issuer"/> when empty.</summary>
    public string SupabaseUrl { get; set; } = "";
    /// <summary>Supabase publishable (anon) key — public by design, served to the desktop via /api/v1/config.</summary>
    public string PublishableKey { get; set; } = "";
    /// <summary>OAuth providers enabled in Supabase that the desktop may offer (e.g. "google"). Empty = e-mail only.</summary>
    public List<string> OAuthProviders { get; set; } = new();
    public bool EmailPassword { get; set; } = true;
    /// <summary>
    /// Server-only Supabase secret key (sb_secret_… or the legacy service_role key) used solely to delete a user's sign-in
    /// identity when they delete their account. Never sent to clients or logged. Without it, deletions are queued and
    /// completed automatically once it is configured.
    /// </summary>
    public string ServiceRoleKey { get; set; } = "";

    public string EffectiveSupabaseUrl =>
        SupabaseUrl.Length > 0 ? SupabaseUrl.TrimEnd('/') : Issuer.EndsWith("/auth/v1", StringComparison.Ordinal) ? Issuer[..^"/auth/v1".Length] : "";

    /// <summary>Self-hosted (GoTrue-compatible) auth module. OFF by default: production behaviour is unchanged until enabled.</summary>
    public SelfHostedAuthOptions SelfHosted { get; set; } = new();
}

/// <summary>
/// Auth served by this backend itself (see <c>Auth/SelfHostedAuthService.cs</c>), replacing the Supabase dependency.
/// Bound from <c>Auth:SelfHosted</c>. Every flag defaults to the current production behaviour (module disabled,
/// Supabase tokens only, Supabase identity admin), so deploying this code changes nothing until an operator flips
/// <see cref="Enabled"/> in a coordinated cutover (plan stages S4–S5).
/// </summary>
public sealed class SelfHostedAuthOptions
{
    /// <summary>Master switch: maps the /auth/v1 endpoints, issues tokens, and (with <see cref="ValidateTokens"/>) validates them.</summary>
    public bool Enabled { get; set; }
    /// <summary>Accept self-issued tokens in JWT validation alongside Supabase-issued ones (the dual-run window, S4).</summary>
    public bool ValidateTokens { get; set; }
    /// <summary>Use the local identity admin (delete the local auth row) instead of the Supabase admin API.</summary>
    public bool LocalIdentityAdmin { get; set; }
    /// <summary>Point /api/v1/config's auth URL at this backend (stage S4 flip). Off = config keeps serving Supabase.</summary>
    public bool ServeClientConfig { get; set; }
    /// <summary>Issuer written into self-issued tokens, e.g. https://api.example.com/auth/v1. Required when enabled.</summary>
    public string Issuer { get; set; } = "";
    /// <summary>Public base URL of this backend WITHOUT /auth/v1 (clients append it), e.g. https://api.example.com.</summary>
    public string PublicBaseUrl { get; set; } = "";
    /// <summary>Value clients must send as the <c>apikey</c> header (they already send one). Empty = header not checked.</summary>
    public string ApiKey { get; set; } = "";
    /// <summary>New accounts must confirm their e-mail before password sign-in (mirrors the Supabase project setting).</summary>
    public bool RequireEmailConfirmation { get; set; } = true;
    public int AccessTokenLifetimeSeconds { get; set; } = 3600;
    public int RefreshTokenLifetimeDays { get; set; } = 30;
    public int OneTimeCodeLifetimeMinutes { get; set; } = 60;
    /// <summary>Minimum password length (the Supabase project's default is 6).</summary>
    public int MinimumPasswordLength { get; set; } = 6;
    /// <summary>
    /// Directory holding the persisted RSA signing key (signing-key.pem). Empty = &lt;user profile&gt;/.aspnet/selfhost-auth,
    /// which in the self-hosted Docker stack is the persisted ia-dp-keys volume (mounted at /home/app/.aspnet), so the
    /// key — and therefore every issued token's trust — survives container recreation.
    /// </summary>
    public string KeyDirectory { get; set; } = "";
    /// <summary>Optional PKCS#8 PEM signing key supplied via configuration/secret store; wins over the file in <see cref="KeyDirectory"/>.</summary>
    public string SigningKeyPem { get; set; } = "";
    /// <summary>SMTP route for the auth e-mails (confirmation, magic link, recovery). Empty = logging sender only.</summary>
    public SelfHostedEmailOptions Email { get; set; } = new();
}

/// <summary>
/// SMTP configuration for the self-hosted auth e-mails, bound from <c>Auth:SelfHosted:Email</c>. Every value
/// defaults to empty/off: until <see cref="SmtpHost"/> and <see cref="FromAddress"/> are set, the module keeps
/// the logging sender and no mail leaves the server. The password is a server-side secret (environment variable
/// <c>Auth__SelfHosted__Email__Password</c>) and is never sent to clients or logged.
/// </summary>
public sealed class SelfHostedEmailOptions
{
    /// <summary>SMTP server host, e.g. smtp.titan.email. Empty disables real sending.</summary>
    public string SmtpHost { get; set; } = "";
    /// <summary>SMTP port. 0 = the default for <see cref="Security"/> (587 for StartTls, 25 for None).</summary>
    public int SmtpPort { get; set; }
    /// <summary>
    /// Transport security: "StartTls" (default when empty; submission port 587) or "None" (plain, trusted
    /// networks only). "SslOnConnect" (implicit TLS, port 465) is NOT supported by the built-in SMTP client
    /// and is rejected by startup validation — use StartTls instead.
    /// </summary>
    public string Security { get; set; } = "";
    /// <summary>SMTP AUTH user name (usually the mailbox address). Empty = connect without credentials.</summary>
    public string Username { get; set; } = "";
    /// <summary>SMTP AUTH password / app password. Secret: configuration or environment only, never logged.</summary>
    public string Password { get; set; } = "";
    /// <summary>Address the auth e-mails are sent from, e.g. no-reply@example.com. Required for real sending.</summary>
    public string FromAddress { get; set; } = "";
    /// <summary>Display name paired with <see cref="FromAddress"/>.</summary>
    public string FromName { get; set; } = "Interview Assistant";

    /// <summary>True when a real SMTP route is configured; false keeps the logging sender (no crash, no mail).</summary>
    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(SmtpHost) && !string.IsNullOrWhiteSpace(FromAddress);

    /// <summary>True when any field is set — used by validation to reject a half-configured route.</summary>
    public bool IsPartiallyConfigured =>
        !IsConfigured && (!string.IsNullOrWhiteSpace(SmtpHost) || SmtpPort != 0
            || !string.IsNullOrWhiteSpace(Username) || !string.IsNullOrWhiteSpace(FromAddress));

    /// <summary>The port actually used: the configured one, or the default for the security mode.</summary>
    public int EffectivePort => SmtpPort > 0 ? SmtpPort : UsesStartTls ? 587 : 25;

    /// <summary>True unless Security is explicitly "None" (empty means StartTls).</summary>
    public bool UsesStartTls => !string.Equals(Security, "None", StringComparison.OrdinalIgnoreCase);
}

public sealed class OpenAiOptions
{
    public string ApiKey { get; set; } = "";              // server-side only (secret store / env var)
    public string BaseUrl { get; set; } = "https://api.openai.com";
    public int ClientSecretTtlSeconds { get; set; } = 600;
}

public sealed class PaddleOptions
{
    public string ApiBaseUrl { get; set; } = "https://sandbox-api.paddle.com"; // live: https://api.paddle.com
    public string ApiKey { get; set; } = "";
    public string WebhookSecret { get; set; } = "";
    /// <summary>Client-side token (public, "test_…" / "live_…") used by the /pay checkout page.</summary>
    public string ClientToken { get; set; } = "";
    public int SignatureToleranceSeconds { get; set; } = 300;
    public int PastDueGraceDays { get; set; } = 7;

    public bool IsSandbox => ApiBaseUrl.Contains("sandbox", StringComparison.OrdinalIgnoreCase);
    public string Environment => IsSandbox ? "sandbox" : "live";
}

/// <summary>Public product surfaces. Unset values stay unset (the app hides the link) — nothing is invented.</summary>
public sealed class ProductOptions
{
    /// <summary>Public base URL of this API (used for the e-mail-confirmed page and checkout links), e.g. https://api.example.com</summary>
    public string PublicBaseUrl { get; set; } = "";
    public string PrivacyPolicyUrl { get; set; } = "";
    public string TermsUrl { get; set; } = "";
    public string BillingTermsUrl { get; set; } = "";
    public string SupportUrl { get; set; } = "";
    public string SupportEmail { get; set; } = "";
}

public sealed class SafetyOptions
{
    public int HeartbeatIntervalSeconds { get; set; } = 30;
    public int HeartbeatTimeoutSeconds { get; set; } = 90;
    public int MaxSessionMinutes { get; set; } = 120;
    /// <summary>
    /// Ceiling on new live leases per account per hour (each one mints a transcription credential). Every Resume starts
    /// a lease, so this is far above any real interview; it only stops runaway or scripted clients.
    /// </summary>
    public int MaxSessionStartsPerHour { get; set; } = 240;
    /// <summary>Leases started and then abandoned without heartbeats (expired by the sweeper) per account per hour.</summary>
    public int MaxAbandonedSessionsPerHour { get; set; } = 8;
    public int PerAccountDailyLiveMinutes { get; set; } = 240;
    public int GlobalDailyLiveMinutes { get; set; } = 100_000;
    public int AnswersPerMinute { get; set; } = 30;
    public int AnswersPerDayPerAccount { get; set; } = 2000;
    public int GlobalAnswersPerDay { get; set; } = 1_000_000;
    /// <summary>Typed (manual) answers per account per UTC day — a subset of AnswersPerDayPerAccount, never billed as live minutes.</summary>
    public int ManualAnswersPerDayPerAccount { get; set; } = 300;
    /// <summary>Upper bound for the transcription bias prompt built from the user's target document.</summary>
    public int MaxTranscriptionPromptChars { get; set; } = 1500;
    public int MaxAnswerTokens { get; set; } = 600;
    public int MaxDocumentBytes { get; set; } = 2 * 1024 * 1024;
    /// <summary>Upper bound on stored targets/reports per account (profiles are limited by the plan).</summary>
    public int MaxDocumentsPerKind { get; set; } = 500;
    public int MaxRequestBodyBytes { get; set; } = 4 * 1024 * 1024;
    public int OfflineGraceHours { get; set; } = 72;
    public string MinimumClientVersion { get; set; } = "2.0.0";
}

/// <summary>Plan catalog — DATA, not code. Prices live in Paddle; only price ids are referenced here.</summary>
public sealed class PlanDefinition
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Purchasable { get; set; }
    public List<string> PaddlePriceIds { get; set; } = new();
    /// <summary>Retired codes still stored in old rows (e.g. "pro-dev") that resolve to this plan.</summary>
    public List<string> LegacyCodes { get; set; } = new();
    public int MaxProfiles { get; set; } = 1;
    public int PrepJobsPerMonth { get; set; } = 3;
    public int LiveMinutesPerPeriod { get; set; }
    public int MaxConcurrentSessions { get; set; } = 1;
    public int MaxDevices { get; set; } = 1;
    public int ReportRetentionDays { get; set; } = 30;
    public bool CoachMode { get; set; }
    public int TrialMinutes { get; set; }
}

public sealed class PlanCatalog
{
    public string DefaultPlanCode { get; set; } = "trial";
    public List<PlanDefinition> Plans { get; set; } = new();
    public PlanDefinition? Find(string? code) =>
        code == null ? null : Plans.FirstOrDefault(p => p.Code == code) ?? Plans.FirstOrDefault(p => p.LegacyCodes.Contains(code));
    public PlanDefinition Get(string? code) => Find(code) ?? Plans.First(p => p.Code == DefaultPlanCode);
    public PlanDefinition? ByPaddlePrice(string? priceId) => priceId == null ? null : Plans.FirstOrDefault(p => p.PaddlePriceIds.Contains(priceId));
}

/// <summary>Startup validation: misconfiguration fails fast with a clear message instead of failing customer requests later.</summary>
public static class ConfigValidation
{
    public static IReadOnlyList<string> Validate(IConfiguration cfg, bool production, AuthOptions auth, OpenAiOptions ai, PaddleOptions paddle, PlanCatalog plans, ProductOptions product)
    {
        var e = new List<string>();
        if (string.IsNullOrWhiteSpace(cfg.GetConnectionString("Db"))) e.Add("ConnectionStrings__Db is required.");
        if (!Uri.TryCreate(auth.Issuer, UriKind.Absolute, out _)) e.Add("Auth__Issuer must be the Supabase issuer URL (https://<project>.supabase.co/auth/v1).");
        if (string.IsNullOrWhiteSpace(auth.Audience)) e.Add("Auth__Audience is required.");
        if (string.IsNullOrWhiteSpace(auth.JwksUrl) && string.IsNullOrWhiteSpace(auth.JwtSecret)) e.Add("Auth__JwksUrl (or Auth__JwtSecret outside production) is required.");
        if (production && string.IsNullOrWhiteSpace(auth.JwksUrl)) e.Add("Auth__JwksUrl is required in production (asymmetric JWT verification).");
        if (production && !string.IsNullOrWhiteSpace(auth.JwtSecret)) e.Add("Auth__JwtSecret must not be set in production; use Auth__JwksUrl.");
        if (auth.SelfHosted.Enabled && !Uri.TryCreate(auth.SelfHosted.Issuer, UriKind.Absolute, out _)) e.Add("Auth__SelfHosted__Issuer must be an absolute URL (https://<host>/auth/v1) when self-hosted auth is enabled.");
        if (auth.SelfHosted.Enabled && auth.SelfHosted is { AccessTokenLifetimeSeconds: <= 0 }) e.Add("Auth__SelfHosted__AccessTokenLifetimeSeconds must be positive.");
        if (auth.SelfHosted.Enabled && auth.SelfHosted.Email.IsPartiallyConfigured) e.Add("Auth__SelfHosted__Email is half-configured: set both Auth__SelfHosted__Email__SmtpHost and Auth__SelfHosted__Email__FromAddress to send real auth e-mail, or clear all Auth__SelfHosted__Email__* values to keep the logging sender.");
        if (auth.SelfHosted.Enabled && auth.SelfHosted.Email is { } email)
        {
            if (email.SmtpPort is < 0 or > 65535) e.Add("Auth__SelfHosted__Email__SmtpPort must be between 1 and 65535 (0 = default for the security mode).");
            if (email.Security.Length > 0 && email.Security is not ("StartTls" or "None" or "SslOnConnect")) e.Add("Auth__SelfHosted__Email__Security must be 'StartTls' or 'None' (empty = StartTls).");
            if (string.Equals(email.Security, "SslOnConnect", StringComparison.OrdinalIgnoreCase)) e.Add("Auth__SelfHosted__Email__Security 'SslOnConnect' (implicit TLS, port 465) is not supported by the built-in SMTP client; use 'StartTls' (port 587) instead.");
            if (email.FromAddress.Length > 0 && !System.Net.Mail.MailAddress.TryCreate(email.FromAddress, out _)) e.Add("Auth__SelfHosted__Email__FromAddress must be a valid e-mail address.");
        }
        if (production && string.IsNullOrWhiteSpace(ai.ApiKey)) e.Add("OpenAI__ApiKey is required.");
        if (production && string.IsNullOrWhiteSpace(paddle.ApiKey)) e.Add("Paddle__ApiKey is required.");
        if (production && string.IsNullOrWhiteSpace(paddle.WebhookSecret)) e.Add("Paddle__WebhookSecret is required.");
        if (paddle.ApiKey.StartsWith("pdl_live_", StringComparison.Ordinal) && paddle.IsSandbox) e.Add("Paddle__ApiKey is a LIVE key but Paddle__ApiBaseUrl points to the sandbox.");
        if (paddle.ApiKey.StartsWith("pdl_sdbx_", StringComparison.Ordinal) && !paddle.IsSandbox) e.Add("Paddle__ApiKey is a SANDBOX key but Paddle__ApiBaseUrl points to live.");
        if (paddle.ClientToken.StartsWith("live_", StringComparison.Ordinal) && paddle.IsSandbox) e.Add("Paddle__ClientToken is a live token but billing runs in the sandbox.");
        if (paddle.ClientToken.StartsWith("test_", StringComparison.Ordinal) && !paddle.IsSandbox) e.Add("Paddle__ClientToken is a test token but billing runs live.");

        if (plans.Plans.Count == 0) e.Add("PlanCatalog has no plans.");
        if (plans.Plans.Select(p => p.Code).Distinct().Count() != plans.Plans.Count) e.Add("PlanCatalog plan codes must be unique.");
        if (plans.Plans.All(p => p.Code != plans.DefaultPlanCode)) e.Add($"PlanCatalog__DefaultPlanCode '{plans.DefaultPlanCode}' is not a defined plan.");
        foreach (var p in plans.Plans)
        {
            if (string.IsNullOrWhiteSpace(p.Name)) e.Add($"Plan '{p.Code}' needs a customer-facing name.");
            if (p.Name.Contains("seed", StringComparison.OrdinalIgnoreCase) || p.Name.Contains("dev", StringComparison.OrdinalIgnoreCase)) e.Add($"Plan '{p.Code}' has a development name ('{p.Name}').");
            if (p.Purchasable && production && (p.PaddlePriceIds.Count == 0 || p.PaddlePriceIds.Any(id => !id.StartsWith("pri_", StringComparison.Ordinal) || id.Contains("SET_IN"))))
                e.Add($"Plan '{p.Code}' is purchasable but has no real Paddle price id (PlanCatalog__Plans__N__PaddlePriceIds__0).");
            if (p.LiveMinutesPerPeriod < 0 || p.TrialMinutes < 0 || p.MaxDevices < 1 || p.MaxConcurrentSessions < 1) e.Add($"Plan '{p.Code}' has invalid limits.");
        }
        foreach (var (name, url) in new[] { ("Product__PublicBaseUrl", product.PublicBaseUrl), ("Product__PrivacyPolicyUrl", product.PrivacyPolicyUrl), ("Product__TermsUrl", product.TermsUrl), ("Product__BillingTermsUrl", product.BillingTermsUrl), ("Product__SupportUrl", product.SupportUrl) })
            if (url.Length > 0 && !(Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps)) e.Add($"{name} must be an https URL.");
        return e;
    }
}
