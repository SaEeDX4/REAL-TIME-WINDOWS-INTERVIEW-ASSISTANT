using System.Collections.Concurrent;
using InterviewAssistant.Backend.Auth;
using InterviewAssistant.Backend.Data;
using InterviewAssistant.Backend.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace InterviewAssistant.Backend.Tests;

/// <summary>Captures the auth e-mails the module "sends" so tests can follow the verify links like a user would.</summary>
public sealed class CapturingAuthEmailSender : IAuthEmailSender
{
    public ConcurrentQueue<AuthEmail> Sent { get; } = new();
    public Task SendAsync(AuthEmail email, CancellationToken ct) { Sent.Enqueue(email); return Task.CompletedTask; }
    public AuthEmail LastFor(string purpose) => Sent.Last(e => e.Purpose == purpose);
}

/// <summary>
/// Real ASP.NET pipeline + real PostgreSQL (fresh database per fixture, created by the real migrations), with the
/// self-hosted auth module ENABLED and token validation in dual mode: the legacy Supabase path is the HS256 test
/// secret + Supabase issuer (as in ApiFactory), self-issued tokens use the module's own RSA key and issuer.
/// </summary>
public class SelfHostedAuthFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    public const string SupabaseIssuer = "https://test-project.supabase.co/auth/v1";
    public const string SelfIssuer = "https://selfhost.test/auth/v1";
    public const string JwtSecret = "test-jwt-secret-that-is-long-enough-for-hs256-0123456789"; // fake-credential: test fixture
    public const string ApiKey = "sb_publishable_selfhost_test"; // fake-credential: test fixture

    public readonly string Database = "ia_test_" + Guid.NewGuid().ToString("n")[..12];
    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 3, 9, 0, 0, TimeSpan.Zero));
    public CapturingAuthEmailSender Mail { get; } = new();
    public string KeyDir { get; } = Path.Combine(Path.GetTempPath(), "ia-selfhost-keys-" + Guid.NewGuid().ToString("n")[..8]);

    public static string PgHost => Environment.GetEnvironmentVariable("IA_TEST_PG") ?? "Host=localhost;Username=ia_test;Password=ia_test";
    private string ConnectionString => $"{PgHost};Database={Database}";

    protected override void ConfigureWebHost(IWebHostBuilder b)
    {
        b.UseEnvironment("Testing");
        b.UseSetting("ConnectionStrings:Db", ConnectionString);
        b.UseSetting("Auth:Issuer", SupabaseIssuer);
        b.UseSetting("Auth:JwtSecret", JwtSecret);
        b.UseSetting("Auth:PublishableKey", ApiKey);
        b.UseSetting("OpenAI:ApiKey", "sk-server-only-key-ABCDEFGHIJKLMNOP"); // fake-credential: test fixture
        b.UseSetting("Paddle:ApiKey", "pdl_sdbx_apikey_test");
        b.UseSetting("Paddle:WebhookSecret", "pdl_ntfset_test_secret");
        b.UseSetting("PlanCatalog:Plans:1:PaddlePriceIds:0", "pri_test_pro");
        b.UseSetting("Product:PublicBaseUrl", "https://selfhost.test");
        b.UseSetting("Auth:SelfHosted:Enabled", "true");
        b.UseSetting("Auth:SelfHosted:ValidateTokens", "true");
        b.UseSetting("Auth:SelfHosted:Issuer", SelfIssuer);
        b.UseSetting("Auth:SelfHosted:PublicBaseUrl", "https://selfhost.test");
        b.UseSetting("Auth:SelfHosted:ApiKey", ApiKey);
        b.UseSetting("Auth:SelfHosted:KeyDirectory", KeyDir);
        Customize(b);
        b.ConfigureTestServices(s =>
        {
            s.AddSingleton<TimeProvider>(Time);
            s.AddSingleton<IAuthEmailSender>(Mail);
            foreach (var d in s.Where(d => d.ImplementationType == typeof(SessionSweeper)).ToList()) s.Remove(d);
        });
    }

    /// <summary>Variants (e.g. module disabled) adjust settings here; applied BEFORE the shared test services.</summary>
    protected virtual void Customize(IWebHostBuilder b) { }

    public async Task InitializeAsync()
    {
        using var scope = Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync(); // the real migrations
    }

    public new async Task DisposeAsync()
    {
        await base.DisposeAsync();
        using var conn = new Npgsql.NpgsqlConnection($"{PgHost};Database=postgres");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"DROP DATABASE IF EXISTS {Database} WITH (FORCE)";
        cmd.ExecuteNonQuery();
        try { Directory.Delete(KeyDir, recursive: true); } catch (IOException) { }
    }

    public HttpClient NoRedirectClient() => CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    public HttpRequestMessage AuthRequest(HttpMethod method, string path, object? body = null)
    {
        var req = new HttpRequestMessage(method, path);
        req.Headers.Add("apikey", ApiKey);
        if (body != null) req.Content = System.Net.Http.Json.JsonContent.Create(body);
        return req;
    }
}

/// <summary>The module ships OFF: with the flags unset the /auth/v1 surface must not exist at all.</summary>
public sealed class SelfHostedDisabledFactory : SelfHostedAuthFactory
{
    protected override void Customize(IWebHostBuilder b)
    {
        b.UseSetting("Auth:SelfHosted:Enabled", "false");
        b.UseSetting("Auth:SelfHosted:ValidateTokens", "false");
    }
}
