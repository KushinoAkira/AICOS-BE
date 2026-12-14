using AICOS.IdentityOrganization.Api.Infrastructure;

namespace AICOS.IdentityOrganization.Tests;

/// <summary>Google ID tokens of the web app and of the mobile app are both accepted; an empty id adds nothing.</summary>
public sealed class GoogleAuthOptionsTests
{
    [Fact]
    public void Web_and_mobile_client_ids_are_both_audiences()
    {
        var options = new GoogleAuthOptions { ClientId = "web.apps.googleusercontent.com", MobileClientId = " mobile.apps.googleusercontent.com " };

        Assert.Equal(["web.apps.googleusercontent.com", "mobile.apps.googleusercontent.com"], options.Audiences);
        Assert.True(options.IsConfigured);
    }

    [Fact]
    public void Mobile_client_id_alone_turns_Google_sign_in_on()
    {
        var options = new GoogleAuthOptions { MobileClientId = "mobile.apps.googleusercontent.com" };

        Assert.Equal(["mobile.apps.googleusercontent.com"], options.Audiences);
        Assert.True(options.IsConfigured);
    }

    [Fact]
    public void No_client_id_keeps_Google_sign_in_off()
    {
        var options = new GoogleAuthOptions { ClientId = " ", MobileClientId = string.Empty };

        Assert.Empty(options.Audiences);
        Assert.False(options.IsConfigured);
    }
}
