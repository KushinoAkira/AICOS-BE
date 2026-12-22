using System.Net.Http.Json;
using Microsoft.Extensions.Options;

namespace AICOS.IdentityOrganization.Api.Infrastructure;

/// <summary>
/// Sends the mails through the Brevo HTTPS API. Some hosts (Railway on its smaller plans) block outbound SMTP ports, while HTTPS works.
/// The API key and the mail body (which may hold a code) are never logged; a failure is logged with the status code and the masked address only.
/// </summary>
public sealed class BrevoEmailSender(HttpClient http, IOptions<EmailOptions> options, ILogger<BrevoEmailSender> logger) : IEmailSender
{
    public Task SendAsync(string to, string subject, string body, CancellationToken cancellationToken) =>
        SendAsync(new EmailMessage(to, subject, body), cancellationToken);

    public async Task SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        using var request = new HttpRequestMessage(HttpMethod.Post, settings.Brevo.Endpoint)
        {
            Content = JsonContent.Create(new
            {
                sender = new { name = settings.FromName, email = settings.FromAddress },
                to = new[] { new { email = message.To } },
                subject = message.Subject,
                textContent = message.TextBody,
                htmlContent = message.HtmlBody,
            }),
        };
        request.Headers.Add("api-key", settings.Brevo.ApiKey);
        request.Headers.Add("accept", "application/json");

        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"Brevo answered {(int)response.StatusCode}.", null, response.StatusCode);
            }

            logger.LogInformation("Mail '{Subject}' sent to {To}.", message.Subject, LoggingEmailSender.Mask(message.To));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var status = (ex as HttpRequestException)?.StatusCode is { } code ? (int)code : 0;
            logger.LogError("Mail '{Subject}' to {To} could not be sent ({Reason}, HTTP {Status}).", message.Subject, LoggingEmailSender.Mask(message.To), ex.GetType().Name, status);
            throw;
        }
    }
}
