using AICOS.Payments.Api.Infrastructure;

namespace AICOS.Services.IntegrationTests;

public sealed class PayOsPlanPageUrlTests
{
    [Fact]
    public void The_registration_page_follows_the_website_of_the_result_page_when_it_is_not_set()
    {
        var options = new PayOsOptions { ResultPageUrl = "https://aicos-3028a.web.app/thanh-toan/ket-qua" };

        options.PlanPageUrl.Should().Be("https://aicos-3028a.web.app/register-brand");
    }

    [Fact]
    public void A_configured_registration_page_wins()
    {
        var options = new PayOsOptions { ResultPageUrl = "https://a.example/thanh-toan/ket-qua", PlanResultPageUrl = "https://b.example/register-brand" };

        options.PlanPageUrl.Should().Be("https://b.example/register-brand");
    }
}
