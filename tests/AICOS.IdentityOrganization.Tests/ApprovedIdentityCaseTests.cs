using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AICOS.IdentityOrganization.Api.Features.Auth;

namespace AICOS.IdentityOrganization.Tests;

/// <summary>Approved identity test cases TC-031 and TC-032. One method per test case ID.</summary>
public sealed class ApprovedIdentityCaseTests : IDisposable
{
    private const string Auth = AuthEndpointsTests.Auth;
    private const string Password = AuthEndpointsTests.Password;
    private const string Email = "approved.case@example.com";

    private readonly IdentityApiFactory _factory = new();
    private readonly HttpClient _anonymous;

    public ApprovedIdentityCaseTests() => _anonymous = _factory.CreateClient();

    public void Dispose() => _factory.Dispose();

    private Task<HttpResponseMessage> LoginAsync(string password) =>
        _anonymous.PostAsJsonAsync($"{Auth}/login", new LoginRequest(Email, password), AuthEndpointsTests.Json);

    private async Task<(AuthResponse Auth, HttpClient Client)> SignInAsync()
    {
        await AuthEndpointsTests.SignUpAsync(_anonymous, _factory, Email);
        var auth = (await (await LoginAsync(Password)).Content.ReadFromJsonAsync<AuthResponse>(AuthEndpointsTests.Json))!;
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return (auth, client);
    }

    private static async Task<JsonElement> BodyAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(status, text);
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    [Fact(DisplayName = "TC-031 sign in, change and reset password reject wrong data")]
    public async Task Tc031()
    {
        var (_, client) = await SignInAsync();

        var login = await BodyAsync(await LoginAsync("Wrong1234"), HttpStatusCode.Unauthorized);
        login.GetProperty("errorCode").GetString().Should().Be("auth.invalid_credentials");
        login.TryGetProperty("accessToken", out _).Should().BeFalse();

        var change = await BodyAsync(
            await client.PostAsJsonAsync($"{Auth}/change-password", new ChangePasswordRequest("Wrong1234", "NewPass123", "NewPass123")),
            HttpStatusCode.BadRequest);
        change.GetProperty("errorCode").GetString().Should().Be("validation_failed");
        change.GetProperty("errors").TryGetProperty("CurrentPassword", out _).Should().BeTrue();

        (await _anonymous.PostAsJsonAsync($"{Auth}/forgot-password", new ForgotPasswordRequest(Email))).StatusCode.Should().Be(HttpStatusCode.Accepted);
        var code = _factory.Emails.LastCodeFor(Email);
        var reset = await BodyAsync(
            await _anonymous.PostAsJsonAsync($"{Auth}/reset-password",
                new ResetPasswordRequest(Email, code == "000000" ? "111111" : "000000", "Brand1234", "Brand1234")),
            HttpStatusCode.UnprocessableEntity);
        reset.GetProperty("errorCode").GetString().Should().Be("auth.reset_code_invalid");

        (await LoginAsync("NewPass123")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await LoginAsync("Brand1234")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await LoginAsync(Password)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact(DisplayName = "TC-032 profile API refuses callers who are not signed in")]
    public async Task Tc032()
    {
        var (auth, _) = await SignInAsync();

        (await _anonymous.GetAsync($"{Auth}/me")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await _anonymous.PutAsJsonAsync($"{Auth}/me", new UpdateProfileRequest("X", null, null))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await _anonymous.PostAsJsonAsync($"{Auth}/change-password", new ChangePasswordRequest(Password, "NewPass123", "NewPass123")))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        (await _anonymous.PostAsJsonAsync($"{Auth}/logout", new RefreshTokenRequest(auth.RefreshToken))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var refresh = await BodyAsync(
            await _anonymous.PostAsJsonAsync($"{Auth}/refresh", new RefreshTokenRequest(auth.RefreshToken)), HttpStatusCode.Unauthorized);
        refresh.GetProperty("errorCode").GetString().Should().Be("auth.invalid_refresh_token");
        refresh.TryGetProperty("accessToken", out _).Should().BeFalse();
    }
}
