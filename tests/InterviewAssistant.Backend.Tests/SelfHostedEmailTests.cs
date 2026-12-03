using InterviewAssistant.Backend.Auth;
using InterviewAssistant.Backend.Infrastructure;

namespace InterviewAssistant.Backend.Tests;

/// <summary>
/// Stage S4 (e-mail wiring) unit tests for the self-hosted auth module: template/link construction for the
/// three auth e-mails and the sender-selection rule (complete SMTP config → SMTP sender, anything less →
/// logging sender). No network and no database: the composed messages and the selection are pure functions.
/// </summary>
public class SelfHostedEmailTests
{
    private const string VerifyUrl =
        "https://api.example.com/auth/v1/verify?token_hash=tok123&type=recovery&redirect_to=http%3A%2F%2F127.0.0.1%3A5555%2Fcallback";

    [Theory]
    [InlineData("signup", "Confirm your Interview Assistant account")]
    [InlineData("magiclink", "Your Interview Assistant sign-in link")]
    [InlineData("recovery", "Reset your Interview Assistant password")]
    public void Template_PerPurpose_HasBrandedSubjectAndVerbatimVerifyLink(string purpose, string expectedSubject)
    {
        var composed = AuthEmailTemplate.Compose(new AuthEmail("user@example.com", purpose, VerifyUrl));

        Assert.Equal(expectedSubject, composed.Subject);
        Assert.Contains(VerifyUrl, composed.Body);
        Assert.Contains("Interview Assistant", composed.Body);
    }

    [Theory]
    [InlineData("signup")]
    [InlineData("magiclink")]
    [InlineData("recovery")]
    public void Template_NeverCarriesThirdPartyBranding(string purpose)
    {
        var composed = AuthEmailTemplate.Compose(new AuthEmail("user@example.com", purpose, VerifyUrl));

        Assert.DoesNotContain("supabase", composed.Subject, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("supabase", composed.Body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Template_UnknownPurpose_FallsBackToGenericVerificationMail()
    {
        var composed = AuthEmailTemplate.Compose(new AuthEmail("user@example.com", "email_change", VerifyUrl));

        Assert.Contains("Interview Assistant", composed.Subject);
        Assert.Contains(VerifyUrl, composed.Body);
    }

    [Fact]
    public void Selection_NoEmailConfig_KeepsLoggingSender()
    {
        var email = new SelfHostedEmailOptions();

        Assert.False(email.IsConfigured);
        Assert.Equal(typeof(LoggingAuthEmailSender), AuthEmailSenderSelection.SelectSenderType(email));
    }

    [Fact]
    public void Selection_CompleteSmtpConfig_SelectsSmtpSender()
    {
        var email = new SelfHostedEmailOptions
        {
            SmtpHost = "smtp.titan.email",
            SmtpPort = 587,
            Security = "StartTls",
            Username = "no-reply@example.com",
            Password = "app-password",
            FromAddress = "no-reply@example.com",
        };

        Assert.True(email.IsConfigured);
        Assert.False(email.IsPartiallyConfigured);
        Assert.Equal(typeof(SmtpAuthEmailSender), AuthEmailSenderSelection.SelectSenderType(email));
    }

    [Theory]
    [InlineData("smtp.titan.email", "")]   // host without a From address cannot send
    [InlineData("", "no-reply@example.com")] // a From address without a host cannot send
    public void Selection_PartialConfig_KeepsLoggingSenderAndIsFlaggedPartial(string host, string from)
    {
        var email = new SelfHostedEmailOptions { SmtpHost = host, FromAddress = from };

        Assert.False(email.IsConfigured);
        Assert.True(email.IsPartiallyConfigured);
        Assert.Equal(typeof(LoggingAuthEmailSender), AuthEmailSenderSelection.SelectSenderType(email));
    }

    [Fact]
    public void EffectivePort_DefaultsBySecurityMode_AndHonoursExplicitPort()
    {
        Assert.Equal(587, new SelfHostedEmailOptions().EffectivePort);
        Assert.Equal(587, new SelfHostedEmailOptions { Security = "StartTls" }.EffectivePort);
        Assert.Equal(25, new SelfHostedEmailOptions { Security = "None" }.EffectivePort);
        Assert.Equal(2525, new SelfHostedEmailOptions { SmtpPort = 2525 }.EffectivePort);
    }
}
