namespace InterviewAssistant.Backend.Auth;

/// <summary>One transactional auth e-mail: a signup confirmation, magic link, or password-recovery link.</summary>
public sealed record AuthEmail(string ToEmail, string Purpose, string VerifyUrl);

/// <summary>
/// Sends the e-mails of the self-hosted auth flows. Real SMTP wiring is a later migration stage; until then the
/// logging implementation below is used, which keeps every flow completable in development and in tests (tests
/// substitute a capturing implementation through DI).
/// </summary>
public interface IAuthEmailSender
{
    Task SendAsync(AuthEmail email, CancellationToken ct);
}

/// <summary>Default sender until SMTP is wired: logs the recipient, purpose and verify link (never a password).</summary>
public sealed class LoggingAuthEmailSender(ILogger<LoggingAuthEmailSender> log) : IAuthEmailSender
{
    public Task SendAsync(AuthEmail email, CancellationToken ct)
    {
        log.LogInformation("Auth e-mail ({Purpose}) for {To}: {VerifyUrl}", email.Purpose, email.ToEmail, email.VerifyUrl);
        return Task.CompletedTask;
    }
}
