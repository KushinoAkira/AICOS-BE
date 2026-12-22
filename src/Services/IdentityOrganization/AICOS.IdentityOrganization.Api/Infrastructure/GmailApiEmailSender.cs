using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;
using MimeKit;

namespace AICOS.IdentityOrganization.Api.Infrastructure;

/// <summary>
/// Sends the mails through the Gmail API (HTTPS) as the sending mailbox, with an OAuth2 refresh token (scope <c>gmail.send</c>). The access token is
/// cached until shortly before it expires and refreshed once more when the API answers 401. Tokens, secrets and the mail body are never logged.
/// </summary>
public sealed class GmailApiEmailSender(HttpClient http, IOptions<EmailOptions> options, ILogger<GmailApiEmailSender> logger) : IEmailSender
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private string? accessToken;
    private DateTimeOffset accessTokenExpires;

    public Task SendAsync(string to, string subject, string body, CancellationToken cancellationToken) =>
        SendAsync(new EmailMessage(to, subject, body), cancellationToken);

    public async Task SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        try
        {
            var raw = BuildRaw(settings, message);
            var status = await PostAsync(settings, raw, await GetTokenAsync(settings, forceRefresh: false, cancellationToken), cancellationToken);
            if (status == HttpStatusCode.Unauthorized)
            {
                status = await PostAsync(settings, raw, await GetTokenAsync(settings, forceRefresh: true, cancellationToken), cancellationToken);
            }

            if (!(status is >= HttpStatusCode.OK and < HttpStatusCode.MultipleChoices))
            {
                throw new HttpRequestException($"Gmail API answered {(int)status}.", null, status);
            }

            logger.LogInformation("Mail '{Subject}' sent to {To}.", message.Subject, LoggingEmailSender.Mask(message.To));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var code = (ex as HttpRequestException)?.StatusCode is { } s ? (int)s : 0;
            logger.LogError("Mail '{Subject}' to {To} could not be sent ({Reason}, HTTP {Status}).", message.Subject, LoggingEmailSender.Mask(message.To), ex.GetType().Name, code);
            throw;
        }
    }

    internal static string BuildRaw(EmailOptions settings, EmailMessage message)
    {
        var mime = new MimeMessage();
        mime.From.Add(new MailboxAddress(settings.FromName, settings.FromAddress));
        mime.To.Add(MailboxAddress.Parse(message.To));
        mime.Subject = message.Subject;
        mime.Body = new BodyBuilder { TextBody = message.TextBody, HtmlBody = message.HtmlBody }.ToMessageBody();
        using var stream = new MemoryStream();
        mime.WriteTo(stream);
        return Convert.ToBase64String(stream.ToArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private async Task<HttpStatusCode> PostAsync(EmailOptions settings, string raw, string token, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, settings.Gmail.SendEndpoint) { Content = JsonContent.Create(new { raw }) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await http.SendAsync(request, cancellationToken);
        return response.StatusCode;
    }

    private async Task<string> GetTokenAsync(EmailOptions settings, bool forceRefresh, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (!forceRefresh && accessToken is not null && DateTimeOffset.UtcNow < accessTokenExpires)
            {
                return accessToken;
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, settings.Gmail.TokenEndpoint)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["client_id"] = settings.Gmail.ClientId,
                    ["client_secret"] = settings.Gmail.ClientSecret,
                    ["refresh_token"] = settings.Gmail.RefreshToken,
                    ["grant_type"] = "refresh_token",
                }),
            };
            using var response = await http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"Google token endpoint answered {(int)response.StatusCode}.", null, response.StatusCode);
            }

            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            accessToken = json.RootElement.GetProperty("access_token").GetString() ?? throw new HttpRequestException("Google returned no access token.");
            var seconds = json.RootElement.TryGetProperty("expires_in", out var e) && e.TryGetInt32(out var n) ? n : 3600;
            accessTokenExpires = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, seconds - 60));
            return accessToken;
        }
        finally
        {
            gate.Release();
        }
    }
}
