using System.Security.Cryptography;
using System.Text.Json;
using InterviewAssistant.Backend.Infrastructure;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace InterviewAssistant.Backend.Auth;

/// <summary>
/// The backend's OWN JWT signing key (RS256), used by the self-hosted auth module and served at
/// /auth/v1/.well-known/jwks.json. Key source, in order: (1) Auth:SelfHosted:SigningKeyPem from configuration
/// (secret store / env var), (2) a PKCS#8 PEM file persisted in Auth:SelfHosted:KeyDirectory — created on first use
/// with owner-only permissions — so tokens stay verifiable across restarts. The default directory is
/// &lt;user profile&gt;/.aspnet/selfhost-auth, which the self-hosted Docker stack persists via its ia-dp-keys volume.
/// Only the PUBLIC parameters ever leave the process (the JWKS document).
/// </summary>
public sealed class AuthSigningKeyProvider : IDisposable
{
    private readonly SelfHostedAuthOptions _opt;
    private readonly ILogger<AuthSigningKeyProvider> _log;
    private readonly object _gate = new();
    private RSA? _rsa;
    private RsaSecurityKey? _key;
    private SigningCredentials? _credentials;
    private string? _jwksJson;

    public AuthSigningKeyProvider(IOptions<AuthOptions> auth, ILogger<AuthSigningKeyProvider> log)
    {
        _opt = auth.Value.SelfHosted;
        _log = log;
    }

    public RsaSecurityKey Key { get { EnsureLoaded(); return _key!; } }
    public SigningCredentials Credentials { get { EnsureLoaded(); return _credentials!; } }
    public string KeyId => Key.KeyId;

    public string JwksJson()
    {
        EnsureLoaded();
        return _jwksJson!;
    }

    private void EnsureLoaded()
    {
        if (_key != null) return;
        lock (_gate)
        {
            if (_key != null) return;
            _rsa = RSA.Create(2048);
            if (!string.IsNullOrWhiteSpace(_opt.SigningKeyPem))
            {
                _rsa.ImportFromPem(_opt.SigningKeyPem);
                _log.LogInformation("Self-hosted auth: signing key loaded from configuration");
            }
            else
            {
                var dir = !string.IsNullOrWhiteSpace(_opt.KeyDirectory)
                    ? _opt.KeyDirectory
                    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".aspnet", "selfhost-auth");
                var file = Path.Combine(dir, "signing-key.pem");
                if (File.Exists(file))
                {
                    _rsa.ImportFromPem(File.ReadAllText(file));
                    _log.LogInformation("Self-hosted auth: signing key loaded from {File}", file);
                }
                else
                {
                    Directory.CreateDirectory(dir);
                    File.WriteAllText(file, _rsa.ExportPkcs8PrivateKeyPem());
                    if (!OperatingSystem.IsWindows())
                    {
                        try { File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _log.LogWarning("Could not restrict permissions on the signing key file {File}: {Error}", file, ex.GetType().Name); }
                    }
                    _log.LogWarning("Self-hosted auth: generated a NEW signing key at {File}. Back this file up: losing it invalidates every self-issued token.", file);
                }
            }
            _key = new RsaSecurityKey(_rsa.ExportParameters(true));
            _key.KeyId = Base64UrlEncoder.Encode(JsonWebKeyConverter.ConvertFromRSASecurityKey(new RsaSecurityKey(_rsa.ExportParameters(false))).ComputeJwkThumbprint());
            _credentials = new SigningCredentials(_key, SecurityAlgorithms.RsaSha256);
            var jwk = JsonWebKeyConverter.ConvertFromRSASecurityKey(new RsaSecurityKey(_rsa.ExportParameters(false)) { KeyId = _key.KeyId });
            _jwksJson = JsonSerializer.Serialize(new { keys = new[] { new { kty = jwk.Kty, kid = jwk.Kid, use = "sig", alg = "RS256", n = jwk.N, e = jwk.E } } });
        }
    }

    public void Dispose() => _rsa?.Dispose();
}
