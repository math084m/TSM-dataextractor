using TsmDashboard;

namespace TsmDataExtractor.Tests;

public class CostBasisTests
{
    private static readonly DateTime Now = new(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Held_units_use_newest_tsm_buys_then_manual_lots_then_remain_estimated()
    {
        var cost = Assert.Single(CostBasis.Calculate(
            new Dictionary<string, int> { ["i:3464"] = 100 },
            [
                new TrackedBuy("i:3464", 50, 10, Now.AddDays(-10)),
                new TrackedBuy("i:3464", 30, 20, Now),
            ],
            [
                new CostLot(1, "i:3464", 10, 5, null, null, Now),
                new CostLot(2, "i:3464", 15, 7, new DateOnly(2026, 11, 1), null, Now),
            ]));

        // 80 TSM units (30 @20 + 50 @10), then dated lot first (15 @7), then 5 of the undated lot.
        Assert.Equal(new ItemCost("i:3464", 100, 80, 1100m, 20, 130m, 0) { HeldSince = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc) }, cost);
    }

    [Fact]
    public void Sold_down_stock_keeps_only_the_newest_purchases_and_flags_uncovered_units()
    {
        var costs = CostBasis.Calculate(
            new Dictionary<string, int> { ["i:1"] = 5, ["i:2"] = 4, ["i:3"] = 3 },
            [new TrackedBuy("i:1", 20, 100, Now.AddDays(-1)), new TrackedBuy("i:1", 2, 300, Now)],
            [new CostLot(1, "i:2", 1, 50, null, null, Now), new CostLot(2, "i:other", 99, 1, null, null, Now)]);

        Assert.Equal(
        [
            new ItemCost("i:1", 5, 5, 900m, 0, 0m, 0) { HeldSince = Now.AddDays(-1) },
            new ItemCost("i:2", 4, 0, 0m, 1, 50m, 3) { HeldSince = Now },
            new ItemCost("i:3", 3, 0, 0m, 0, 0m, 3),
        ], costs);
    }
}
