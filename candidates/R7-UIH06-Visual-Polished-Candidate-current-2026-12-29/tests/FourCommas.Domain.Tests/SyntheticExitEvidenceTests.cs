using FourCommas.Host;
using FourCommas.Host.Components;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FourCommas.Domain.Tests;

public sealed class SyntheticExitEvidenceTests
{
    private static readonly Guid Account = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid DealId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid Intent = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-19T12:00:00Z");
    private static DealView Deal => new(DealId, Guid.NewGuid(), "fixture", Account, "BTCUSDT",
        "SyntheticOpen", 2, 1, Now, Now);
    private static SyntheticExitReadModel Model => new("PartiallyFilled", true, "FRESH", Account,
        "SYNTHETIC", DealId, 1, 2, Intent, "StopLoss", 1, 10m, "VerifiedBaseQuantity",
        "payload-digest", "quote-id", "quote-digest", 99m, 100m, Now, 12, "StopLoss",
        [new("fill-id", Intent, 4m, "VerifiedBaseQuantity", 99m, Now, 1)],
        4m, 6m, Guid.NewGuid(), "HELD", "100/1", "reconciled", "PARTIAL_EXIT_RECONCILIATION_REQUIRED",
        false, false, null);

    private static async Task<string> Render(SyntheticExitReadModel? model)
    {
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Model"] = model, ["Deal"] = Deal
            });
            var output = await renderer.RenderComponentAsync<SyntheticExitEvidence>(parameters);
            return output.ToHtmlString();
        });
    }

    [Fact]
    public async Task Partial_held_shows_persisted_evidence()
    {
        var html = await Render(Model);
        Assert.Contains("StopLoss", html);
        Assert.Contains("fill-id", html);
        Assert.Contains("HELD", html);
        Assert.Contains("PARTIAL_EXIT_RECONCILIATION_REQUIRED", html);
    }

    [Fact]
    public async Task Unknown_and_zero_do_not_grant_release()
    {
        var html = await Render(Model with { State = "Unknown", ResidualQuantity = 0m,
            NoRetryReason = "UNKNOWN_DISPATCH_NO_RETRY" });
        Assert.Contains("UNKNOWN_DISPATCH_NO_RETRY", html);
        Assert.Contains("HELD", html);
    }

    [Fact]
    public async Task Missing_stale_or_cross_scope_evidence_is_withheld()
    {
        foreach (var model in new SyntheticExitReadModel?[] { null,
            Model with { Complete = false }, Model with { Freshness = "UNVERIFIED" },
            Model with { AccountId = Guid.NewGuid() }, Model with { DealId = Guid.NewGuid() },
            Model with { StrategyRevision = 3 }, Model with { Environment = "OTHER" },
            Model with { IntentId = Guid.NewGuid() } })
        {
            var html = await Render(model);
            Assert.DoesNotContain("fill-id", html);
            Assert.DoesNotContain("HELD", html);
            Assert.DoesNotContain("payload-digest", html);
        }
    }
}
