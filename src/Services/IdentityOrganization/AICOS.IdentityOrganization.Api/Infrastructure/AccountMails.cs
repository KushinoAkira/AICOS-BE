namespace AICOS.IdentityOrganization.Api.Infrastructure;

/// <summary>Mails that follow a saved change (account created, brand decided): a mail problem never undoes it, and the log only names the subject.</summary>
public static class AccountMails
{
    public static async Task SendAsync(IEmailSender email, ILoggerFactory loggers, EmailMessage message, CancellationToken ct)
    {
        try
        {
            await email.SendAsync(message, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            loggers.CreateLogger("AICOS.Identity.AccountMails").LogError("The mail '{Subject}' could not be sent ({Reason}).", message.Subject, ex.GetType().Name);
        }
    }
}
