using AICOS.Ordering.Api.Features.Analytics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AICOS.Services.IntegrationTests;

public sealed class AprioriStartupGuardTests
{
    [Fact]
    public async Task Disabled_background_mining_completes_without_opening_any_scope_or_database()
    {
        using var worker = new AprioriMineJob(new RejectingScopes(),
            Options.Create(new AprioriOptions { BackgroundEnabled = false }),
            NullLogger<AprioriMineJob>.Instance);
        await worker.StartAsync(default);
        worker.ExecuteTask.Should().NotBeNull();
        await worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(2));
        await worker.StopAsync(default);
    }

    private sealed class RejectingScopes : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => throw new InvalidOperationException("No database/AI scope is allowed while mining is disabled.");
    }
}
