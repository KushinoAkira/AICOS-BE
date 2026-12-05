namespace AICOS.Services.IntegrationTests;

/// <summary>With SessionBilling:RequireServedBeforeCollect a table pays only once every round it ordered is on the table.</summary>
public sealed class SessionBillServedRuleTests : IAsyncLifetime
{
    private readonly SessionBillHarness _h = new() { RequireServedBeforeCollect = true };
    public Task InitializeAsync() => _h.InitializeAsync();
    public Task DisposeAsync() { _h.Dispose(); return Task.CompletedTask; }

    [Fact]
    public async Task The_cashier_collects_only_after_every_round_was_brought_to_the_table()
    {
        var first = await _h.RoundAsync();
        var second = await _h.RoundAsync();
        await _h.CollectAsync(await _h.BillAsync(), "cash").ShouldBe(409);   // the test bridge reports every refused freeze as billing.stale
        (await _h.BillAsync()).Status.Should().NotBe("PAID");

        await _h.ServeAsync(first);
        await _h.CollectAsync(await _h.BillAsync(), "cash").ShouldBe(409);   // one round is still waiting

        await _h.ServeAsync(second);
        (await _h.CashAsync(await _h.BillAsync())).Status.Should().Be("PAID");
    }
}
