namespace InterviewAssistant.Backend.Auth;

/// <summary>One transactional auth e-mail: a signup confirmation, magic link, or password-recovery link.</summary>
public sealed record AuthEmail(string ToEmail, string Purpose, string VerifyUrl);

/// <summary>
/// Sends the e-mails of the self-hosted auth flows. Two implementations: <see cref="SmtpAuthEmailSender"/>
/// (real SMTP, when <c>Auth:SelfHosted:Email</c> is configured) and the logging implementation below, which
/// keeps every flow completable in development and in tests (tests substitute a capturing implementation
/// through DI). <see cref="AuthEmailSenderSelection"/> decides which one is registered.
/// </summary>
public interface IAuthEmailSender
{
    Task SendAsync(AuthEmail email, CancellationToken ct);
}

/// <summary>Sender used when no SMTP route is configured: logs the recipient, purpose and verify link (never a password).</summary>
public sealed class LoggingAuthEmailSender(ILogger<LoggingAuthEmailSender> log) : IAuthEmailSender
{
    public Task SendAsync(AuthEmail email, CancellationToken ct)
    {
        log.LogInformation("Auth e-mail ({Purpose}) for {To}: {VerifyUrl}", email.Purpose, email.ToEmail, email.VerifyUrl);
        return Task.CompletedTask;
    }
}
