using TsmDashboard;

namespace TsmDataExtractor.Tests;

public sealed class TradingEngineTests
{
    private static readonly DateTime Start = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly TradingSettings Settings = new();
    private static readonly TradingBudget Rich = new(Liquid: 1_000_000, Equity: 10_000_000, Reserve: 0);

    private static MarketSeries Series(int id, params long[] tail)
    {
        var prices = Enumerable.Repeat(10_000L, 30).Concat(tail).ToArray();
        var scans = prices.Select((price, index) => new ScanPoint(Start.AddHours(2 * index), price, 10_000)).ToList();
        return new MarketSeries(id, $"Item {id}", null, scans, 10_000, SoldPerDay: 100, SaleRate: 0.5m);
    }

    [Fact]
    public void Buys_a_stabilised_oversold_dip_sized_by_gold_and_liquidity()
    {
        var signal = TradingEngine.Evaluate(Series(1, 7_500, 7_400, 7_600), Settings, Rich, Rich.Spendable);

        // Fair 10000, entry 20% => limit 8000; net fair 9500 => ROI 18.75%. Gold allows 125 units, liquidity caps at 25% of 100/day.
        Assert.Equal(("buy", 8_000L, 25, 37_500L, 0.1875m), (signal.Status, signal.LimitPrice, signal.Quantity, signal.ExpectedProfit, signal.ExpectedRoi));
        Assert.Equal(10_000L, signal.Indicators.Fair);
        Assert.True(signal.Indicators.Rsi < 35);
        Assert.Equal(-0.25m, signal.Indicators.Change24h);
    }

    [Fact]
    public void Watches_instead_of_buying_a_falling_knife_or_without_gold_above_reserve()
    {
        var falling = TradingEngine.Evaluate(Series(1, 7_500, 7_600, 7_400), Settings, Rich, Rich.Spendable);
        Assert.Equal("watch", falling.Status);
        Assert.Contains(falling.Reasons, r => r.StartsWith("Still falling"));

        var poor = new TradingBudget(Liquid: 800_000, Equity: 10_000_000, Reserve: 1_500_000);
        var broke = TradingEngine.Evaluate(Series(1, 7_500, 7_400, 7_600), Settings, poor, poor.Spendable);
        Assert.Equal(("watch", 0L), (broke.Status, poor.Spendable));
        Assert.Contains(broke.Reasons, r => r.Contains("sell first"));
    }

    [Fact]
    public void Needs_history_and_liquidity_before_signalling()
    {
        var series = Series(1, 7_500, 7_400, 7_600);
        Assert.Equal("warming", TradingEngine.Evaluate(series with { Scans = series.Scans.TakeLast(5).ToList() }, Settings, Rich, Rich.Spendable).Status);
        Assert.Equal("illiquid", TradingEngine.Evaluate(series with { SoldPerDay = 0.5m }, Settings, Rich, Rich.Spendable).Status);
        Assert.Equal("illiquid", TradingEngine.Evaluate(series with { SaleRate = 0.05m }, Settings, Rich, Rich.Spendable).Status);
        Assert.Equal("neutral", TradingEngine.Evaluate(Series(1, 9_500), Settings, Rich, Rich.Spendable).Status);
    }

    [Fact]
    public void Watches_a_dip_whose_whole_position_earns_under_the_minimum_gold()
    {
        // 8 sold/day caps the position at 2 units × 1500c = 3000c, under the 1g minimum position profit.
        var small = TradingEngine.Evaluate(Series(1, 7_500, 7_400, 7_600) with { SoldPerDay = 8 }, Settings, Rich, Rich.Spendable);

        Assert.Equal(("watch", 2, 3_000L), (small.Status, small.Quantity, small.ExpectedProfit));
        Assert.Contains(small.Reasons, r => r.Contains("under the minimum"));
    }

    [Fact]
    public void Spendable_gold_goes_to_the_first_signals_until_used()
    {
        var budget = new TradingBudget(Liquid: 1_700_000, Equity: 10_000_000, Reserve: 1_500_000);
        var signals = TradingEngine.Evaluate([Series(2, 7_500, 7_400, 7_600), Series(1, 7_500, 7_400, 7_600)], Settings, budget);

        Assert.Equal(("buy", 25), (signals.Single(s => s.ItemId == 1).Status, signals.Single(s => s.ItemId == 1).Quantity));
        var unfunded = signals.Single(s => s.ItemId == 2);
        Assert.Equal("watch", unfunded.Status);
        Assert.Contains(unfunded.Reasons, r => r.Contains("already allocated"));
    }

    [Fact]
    public void Replay_logs_when_signals_start_and_change()
    {
        var events = TradingEngine.Replay([Series(1, 7_500, 7_400, 7_600)], Settings, Rich);

        Assert.Equal([("watch", "buy"), ("none", "watch")], events.Select(e => (e.From, e.To)));
        Assert.Equal(Start.AddHours(2 * 32), events[0].At);
    }
}
