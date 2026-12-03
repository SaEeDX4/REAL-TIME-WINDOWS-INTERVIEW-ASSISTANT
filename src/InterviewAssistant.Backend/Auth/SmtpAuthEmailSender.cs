using System.Net;
using System.Net.Mail;
using InterviewAssistant.Backend.Infrastructure;
using Microsoft.Extensions.Options;

namespace InterviewAssistant.Backend.Auth;

/// <summary>
/// Builds the transactional auth e-mails (plain text, English, product branding only). The verify link is the
/// one the auth service already generated ({issuer}/verify?token_hash=…&amp;type=…&amp;redirect_to=…) and is
/// embedded verbatim — this class never constructs or alters tokens or links.
/// </summary>
public static class AuthEmailTemplate
{
    public sealed record ComposedEmail(string Subject, string Body);

    public static ComposedEmail Compose(AuthEmail email) => email.Purpose switch
    {
        "signup" => new ComposedEmail(
            "Confirm your Interview Assistant account",
            $"""
            Welcome to Interview Assistant.

            Please confirm this e-mail address to finish creating your account:

            {email.VerifyUrl}

            The link can be used once. If you did not create an Interview Assistant account, you can ignore this e-mail.

            The Interview Assistant team
            """),
        "magiclink" => new ComposedEmail(
            "Your Interview Assistant sign-in link",
            $"""
            Hello,

            Use this link to sign in to Interview Assistant:

            {email.VerifyUrl}

            The link can be used once. If you did not request a sign-in link, you can ignore this e-mail — your account stays secure.

            The Interview Assistant team
            """),
        "recovery" => new ComposedEmail(
            "Reset your Interview Assistant password",
            $"""
            Hello,

            We received a request to reset the password for your Interview Assistant account. Use this link to choose a new password:

            {email.VerifyUrl}

            The link can be used once. If you did not request a password reset, you can ignore this e-mail — your password will not change.

            The Interview Assistant team
            """),
        _ => new ComposedEmail(
            "Interview Assistant account verification",
            $"""
            Hello,

            Use this link to continue with your Interview Assistant account:

            {email.VerifyUrl}

            The link can be used once. If you did not request this, you can ignore this e-mail.

            The Interview Assistant team
            """),
    };
}

/// <summary>
/// Which <see cref="IAuthEmailSender"/> implementation the backend registers: the real SMTP sender when a
/// complete route is configured, the logging sender otherwise. Shared by Program.cs and the tests so the
/// selection rule has exactly one definition.
/// </summary>
public static class AuthEmailSenderSelection
{
    public static Type SelectSenderType(SelfHostedEmailOptions email) =>
        email.IsConfigured ? typeof(SmtpAuthEmailSender) : typeof(LoggingAuthEmailSender);
}

/// <summary>
/// Real SMTP sender for the self-hosted auth e-mails, using the framework's built-in SMTP client (no extra
/// packages). Configuration comes from <c>Auth:SelfHosted:Email</c>; the password is read from configuration
/// (environment on the server) and is never logged. Transport security is STARTTLS (submission port 587 by
/// default) — the built-in client cannot do implicit TLS (port 465), which startup validation rejects.
/// </summary>
public sealed class SmtpAuthEmailSender(IOptions<AuthOptions> auth, ILogger<SmtpAuthEmailSender> log) : IAuthEmailSender
{
    private readonly SelfHostedEmailOptions _email = auth.Value.SelfHosted.Email;

    public async Task SendAsync(AuthEmail email, CancellationToken ct)
    {
        var composed = AuthEmailTemplate.Compose(email);
        using var message = new MailMessage
        {
            From = new MailAddress(_email.FromAddress, _email.FromName),
            Subject = composed.Subject,
            Body = composed.Body,
            IsBodyHtml = false,
        };
        message.To.Add(email.ToEmail);

        using var client = new SmtpClient(_email.SmtpHost, _email.EffectivePort)
        {
            EnableSsl = _email.UsesStartTls,
            Timeout = 30_000,
        };
        if (!string.IsNullOrWhiteSpace(_email.Username))
            client.Credentials = new NetworkCredential(_email.Username, _email.Password);

        await client.SendMailAsync(message, ct);
        log.LogInformation("Auth e-mail ({Purpose}) sent to {To} via {SmtpHost}:{SmtpPort}",
            email.Purpose, email.ToEmail, _email.SmtpHost, _email.EffectivePort);
    }
}
