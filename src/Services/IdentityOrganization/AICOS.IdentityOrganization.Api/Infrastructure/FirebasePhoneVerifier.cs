using System.IdentityModel.Tokens.Jwt;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace AICOS.IdentityOrganization.Api.Infrastructure;

/// <summary>Sign in with a phone number and an SMS code (Firebase Authentication), section <c>Firebase</c> (environment variable
/// <c>Firebase__ProjectId</c>). Empty: phone sign-in is switched off.</summary>
public sealed class FirebaseAuthOptions
{
    public const string SectionName = "Firebase";

    /// <summary>The Firebase project id (Firebase console, Project settings). A token issued by another project is refused.</summary>
    public string ProjectId { get; set; } = string.Empty;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(ProjectId);
}

/// <param name="Subject">Stable Firebase user id (the <c>sub</c> claim).</param>
/// <param name="PhoneNumber">The number Firebase sent the SMS code to, in E.164 form (+84...).</param>
public sealed record PhoneIdentity(string Subject, string PhoneNumber);

public interface IPhoneTokenVerifier
{
    /// <returns>The phone number inside a valid Firebase ID token, or null when the token is forged, expired, issued by another project
    /// or was not obtained with a phone number.</returns>
    Task<PhoneIdentity?> VerifyAsync(string idToken, CancellationToken cancellationToken);
}

/// <summary>Checks a Firebase ID token against Google's published securetoken keys (cached), plus issuer, audience, expiry and that it
/// came from the phone sign-in.</summary>
public sealed class FirebasePhoneVerifier(
    HttpClient http, IMemoryCache cache, IOptions<FirebaseAuthOptions> options, ILogger<FirebasePhoneVerifier> logger) : IPhoneTokenVerifier
{
    private const string KeysUrl = "https://www.googleapis.com/service_accounts/v1/jwk/securetoken@system.gserviceaccount.com";

    public async Task<PhoneIdentity?> VerifyAsync(string idToken, CancellationToken cancellationToken)
    {
        var project = options.Value.ProjectId.Trim();
        var keys = await GetKeysAsync(cancellationToken);
        var parameters = new TokenValidationParameters
        {
            ValidIssuer = $"https://securetoken.google.com/{project}",
            ValidAudience = project,
            IssuerSigningKeys = keys,
            ClockSkew = TimeSpan.FromMinutes(1),
        };

        try
        {
            var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
            var principal = handler.ValidateToken(idToken, parameters, out _);
            var subject = principal.FindFirst("sub")?.Value;
            var phone = principal.FindFirst("phone_number")?.Value;
            if (string.IsNullOrEmpty(subject) || string.IsNullOrEmpty(phone))
            {
                return null;
            }

            return new PhoneIdentity(subject, phone);
        }
        catch (Exception ex) when (ex is SecurityTokenException or ArgumentException)
        {
            logger.LogWarning("A Firebase phone token was refused ({Reason}).", ex.GetType().Name);
            return null;
        }
    }

    private async Task<IReadOnlyList<SecurityKey>> GetKeysAsync(CancellationToken cancellationToken)
    {
        if (cache.TryGetValue(KeysUrl, out IReadOnlyList<SecurityKey>? cached) && cached is not null)
        {
            return cached;
        }

        var json = await http.GetStringAsync(KeysUrl, cancellationToken);
        IReadOnlyList<SecurityKey> keys = [.. new JsonWebKeySet(json).GetSigningKeys()];
        cache.Set(KeysUrl, keys, TimeSpan.FromHours(6));
        return keys;
    }
}
