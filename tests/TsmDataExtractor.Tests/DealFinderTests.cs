using TsmDashboard;

namespace TsmDataExtractor.Tests;

public sealed class DealFinderTests
{
    private static WhitelistItem Item(long buy, long? realm = 20_000, long? recent = 21_000, long? euSale = 19_000,
        decimal sold = 10, decimal rate = 0.25m, int id = 1) =>
        new(id, "Test", null, DateTime.UtcNow, realm, buy, null, sold, rate) { RealmRecent = recent, RegionAvgSale = euSale };

    [Fact]
    public void Profit_uses_conservative_sell_ah_cut_and_expected_deposit_loss()
    {
        var deal = DealFinder.Evaluate(Item(10_000), vendorSell: 1_000, new DealSettings())!;

        // Sell = min(20000, 21000, 19000); net = 19000 − 950 cut; deposit 200 × (1/0.25 − 1) = 600.
        Assert.Equal((19_000L, 18_050L, 200L, 600L, 7_450L, 0.745m, "high"),
            (deal.Sell, deal.NetSale, deal.Deposit, deal.DepositRisk, deal.Profit, deal.Roi, deal.Confidence));
        Assert.Empty(deal.Warnings);
    }

    [Fact]
    public void Sell_model_changes_estimate()
    {
        Assert.Equal(20_000L, DealFinder.Evaluate(Item(10_000), null, new DealSettings(SellModel.Blend))!.Sell);
        Assert.Equal(20_000L, DealFinder.Evaluate(Item(10_000), null, new DealSettings(SellModel.Realm))!.Sell);
        Assert.Null(DealFinder.Evaluate(Item(10_000, realm: null), null, new DealSettings(SellModel.Realm)));
    }

    [Theory]
    [InlineData(16_000, 10, 0.25)]   // ROI under 20%
    [InlineData(10_000, 0.5, 0.25)]  // too few sold per day
    [InlineData(10_000, 10, 0.05)]   // sale rate too low
    public void Filters_reject_weak_or_illiquid_items(long buy, decimal sold, decimal rate) =>
        Assert.Null(DealFinder.Evaluate(Item(buy, sold: sold, rate: rate), null, new DealSettings()));

    [Fact]
    public void Min_profit_rejects_copper_flips_and_warnings_flag_risks()
    {
        Assert.Null(DealFinder.Evaluate(Item(50, realm: 120, recent: 120, euSale: 120), null, new DealSettings()));

        var deal = DealFinder.Evaluate(Item(10_000, realm: null, recent: null, sold: 2) with { Trend = [30_000, 20_000] }, null,
            new DealSettings())!;
        Assert.Equal("low", deal.Confidence);
        Assert.Equal(4, deal.Warnings.Count);
    }

    [Fact]
    public async Task Find_looks_up_vendor_only_for_candidates_and_sorts_by_profit()
    {
        var lookups = new List<int>();
        var deals = await DealFinder.FindAsync([Item(10_000, id: 1), Item(5_000, id: 2), Item(19_000, id: 3)], id =>
        {
            lookups.Add(id);
            return Task.FromResult<long?>(100);
        }, new DealSettings());

        Assert.Equal([1, 2], lookups.Order());
        Assert.Equal([2, 1], deals.Select(deal => deal.ItemId));
    }
}
