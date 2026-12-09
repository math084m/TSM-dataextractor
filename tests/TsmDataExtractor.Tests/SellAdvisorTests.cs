using TsmDashboard;

namespace TsmDataExtractor.Tests;

public sealed class SellAdvisorTests
{
    [Fact]
    public void Undercuts_cheapest_listing_by_one_copper_and_reports_net_after_cut()
    {
        // Fair = middle of 10000, 12000, 9000.
        var advice = SellAdvisor.Advise(10_000, 12_000, 9_000, 9_500);

        Assert.Equal(("post", 9_499L, 9_025L, 10_000L, 8_000L), (advice.Action, advice.PostAt, advice.NetAfterCut, advice.Fair, advice.Floor));
    }

    [Theory]
    [InlineData(null, 10_000L)]   // no competition: post at fair
    [InlineData(25_000L, 20_000L)] // cheapest is over 2× fair: cap at 2× fair
    [InlineData(8_000L, 8_000L)]  // undercut would go under the floor: post at floor
    public void Post_price_stays_between_floor_and_cap(long? cheapest, long expected) =>
        Assert.Equal(expected, SellAdvisor.Advise(10_000, null, null, cheapest).PostAt);

    [Fact]
    public void Holds_when_cheapest_listing_is_far_below_fair_value_and_reports_missing_prices()
    {
        var hold = SellAdvisor.Advise(10_000, 10_000, 10_000, 7_000);
        Assert.Equal(("hold", (long?)null), (hold.Action, hold.PostAt));
        Assert.Contains("30%", hold.Reason);

        Assert.Equal("none", SellAdvisor.Advise(null, 0, null, 5_000).Action);
    }
}
