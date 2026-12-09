namespace TsmDashboard;

/// <summary>Defaults for position trading on tracked items. Prices in copper, shares as fractions.</summary>
public sealed record TradingSettings(
    decimal EntryDiscount = 0.20m,
    decimal TargetRoi = 0.15m,
    decimal StopLoss = 0.15m,
    int TimeStopDays = 10,
    decimal RiskPerTrade = 0.02m,
    decimal MaxPositionShare = 0.25m,
    decimal MaxDemandShare = 0.25m,
    long MinPositionProfit = 10_000,
    decimal MinSoldPerDay = 1,
    decimal MinSaleRate = 0.1m,
    int WindowScans = 36,
    int MinScans = 12,
    int RsiPeriod = 14,
    decimal RsiOversold = 35);

/// <summary>Liquid gold, total equity (liquid + holdings after the AH cut) and the liquid gold that must never be spent.</summary>
public sealed record TradingBudget(long Liquid, long Equity, long Reserve)
{
    public long Spendable => Math.Max(0, Liquid - Reserve);
}

public sealed record ScanPoint(DateTime At, long? MinBuyout, long? MarketValue);

public sealed record MarketSeries(int ItemId, string? Name, string? Note, IReadOnlyList<ScanPoint> Scans, long? RegionAvgSale,
    decimal? SoldPerDay, decimal? SaleRate);

/// <summary>
/// Robust Bollinger bands (median ± 2 robust σ of log price), Wilder RSI and short-term change of the realm min buyout.
/// </summary>
public sealed record Indicators(long? Price, long? Fair, long? Lower, long? Upper, decimal? Sigma, decimal? Rsi, decimal? Change24h,
    decimal? Change48h, bool Stabilised, int Scans, decimal StopLoss);

/// <summary>Status: buy, watch (dip but a condition fails), neutral, warming (too little history), illiquid, unlisted.</summary>
public sealed record TradeSignal(int ItemId, string? Name, string? Note, string Status, Indicators Indicators, long? LimitPrice,
    int Quantity, long? ExpectedProfit, decimal? ExpectedRoi, IReadOnlyList<string> Reasons, IReadOnlyList<long> Sparkline);

public sealed record SignalEvent(DateTime At, int ItemId, string? Name, string From, string To, long? Price, long? Fair);

public sealed record TradingPage(TradingSettings Settings, TradingBudget Budget, long Spendable, DateTime? ScannedAt,
    IReadOnlyList<TradeSignal> Signals, IReadOnlyList<SignalEvent> Log);

public static class TradingEngine
{
    /// <summary>Alliance/Horde AH cut on sale, rounded down.</summary>
    public const decimal AuctionCut = 0.05m;
    private const decimal MinSigma = 0.03m;

    public static Indicators Measure(IReadOnlyList<ScanPoint> scans, long? regionAvgSale, TradingSettings settings)
    {
        var listed = scans.Where(s => s.MinBuyout > 0).ToList();
        var window = listed.TakeLast(settings.WindowScans).ToList();
        var now = scans.Count == 0 ? null : scans[^1].MinBuyout is > 0 ? scans[^1].MinBuyout : null;
        long[] prices = [.. window.Select(s => s.MinBuyout!.Value)];
        long[] markets = [.. scans.TakeLast(settings.WindowScans).Select(s => s.MarketValue).OfType<long>().Where(v => v > 0)];

        var anchors = new List<long>();
        if (prices.Length > 0) anchors.Add(Median(prices));
        if (markets.Length > 0) anchors.Add(Median(markets));
        if (regionAvgSale is > 0) anchors.Add(regionAvgSale.Value);
        long? fair = anchors.Count == 0 ? null : Median([.. anchors]);

        decimal? sigma = null;
        long? lower = null, upper = null;
        if (fair is { } f && prices.Length >= 2)
        {
            var center = Median(prices);
            var logs = prices.Select(p => Math.Log((double)p / center)).ToArray();
            var mad = MedianDouble(logs.Select(l => Math.Abs(l - MedianDouble(logs))).ToArray());
            sigma = Math.Max(MinSigma, Math.Round((decimal)(1.4826 * mad), 4));
            lower = (long)Math.Floor(f * Math.Exp(-2 * (double)sigma.Value));
            upper = (long)Math.Ceiling(f * Math.Exp(2 * (double)sigma.Value));
        }

        var stabilised = now is { } current && window.Count >= 2 && current >= window[^2].MinBuyout;
        var stop = Math.Max(settings.StopLoss, 3 * (sigma ?? 0));
        return new Indicators(now, fair, lower, upper, sigma, Rsi(prices, settings.RsiPeriod), Change(listed, TimeSpan.FromHours(24)),
            Change(listed, TimeSpan.FromHours(48)), stabilised, window.Count, Math.Round(stop, 4));
    }

    /// <summary>Signal for the latest scan in <paramref name="series"/>. <paramref name="spendable"/> is gold left for this buy.</summary>
    public static TradeSignal Evaluate(MarketSeries series, TradingSettings settings, TradingBudget budget, long spendable)
    {
        var ind = Measure(series.Scans, series.RegionAvgSale, settings);
        var sparkline = series.Scans.Where(s => s.MinBuyout > 0 && s.At >= series.Scans[^1].At.AddHours(-48))
            .Select(s => s.MinBuyout!.Value).ToList();
        TradeSignal Result(string status, params string[] reasons) =>
            new(series.ItemId, series.Name, series.Note, status, ind, null, 0, null, null, reasons, sparkline);

        if (series.SoldPerDay is not { } sold || series.SaleRate is not { } rate || sold < settings.MinSoldPerDay || rate < settings.MinSaleRate)
        {
            return Result("illiquid", "Under 1 EU sale per day or 10% sale rate");
        }

        if (ind.Price is not { } price || ind.Fair is not { } fair) return Result("unlisted", "No realm listing in the latest scan");
        if (ind.Scans < settings.MinScans)
        {
            return Result("warming", $"Needs {settings.MinScans} realm scans (has {ind.Scans}) before it can signal");
        }

        var entry = Math.Max(settings.EntryDiscount, 1 - (decimal)Math.Exp(-2 * (double)(ind.Sigma ?? MinSigma)));
        var limit = (long)Math.Floor(fair * (1 - entry));
        if (limit < 1) return Result("neutral", "Too cheap to trade");
        if (price > limit) return Result("neutral", $"Price is {1 - (decimal)price / fair:0%} under fair value; buys start at {entry:0%}");

        var netFair = fair - (long)Math.Floor(fair * AuctionCut);
        var roi = Math.Round((decimal)netFair / limit - 1, 4);
        var reasons = new List<string>();
        if (roi < settings.TargetRoi) reasons.Add($"Expected ROI {roi:0%} under the {settings.TargetRoi:0%} target");
        if (!ind.Stabilised) reasons.Add("Still falling: latest scan made a new low");
        if (ind.Rsi is { } rsi && rsi > settings.RsiOversold) reasons.Add($"RSI {rsi:0} is not oversold (≤ {settings.RsiOversold:0})");

        var riskGold = budget.Equity * settings.RiskPerTrade / ind.StopLoss;
        var positionGold = Math.Min(Math.Min(riskGold, budget.Equity * settings.MaxPositionShare), spendable);
        var quantity = (int)Math.Min(Math.Floor(positionGold / limit), Math.Floor(sold * settings.MaxDemandShare));
        var profit = quantity * (netFair - limit);
        if (spendable < limit) reasons.Add(budget.Spendable < limit ? "Not enough gold above your reserve: sell first" : "Gold already allocated to better signals");
        else if (quantity < 1) reasons.Add("Position limits allow no units");
        else if (profit < settings.MinPositionProfit) reasons.Add($"Position profit {profit / 10_000m:0.##}g is under the minimum");

        return new TradeSignal(series.ItemId, series.Name, series.Note, reasons.Count == 0 ? "buy" : "watch", ind, limit,
            Math.Max(quantity, 0), profit > 0 ? profit : null, roi, reasons, sparkline);
    }

    /// <summary>Signals for all items; buys get gold best expected ROI first until the spendable gold is used.</summary>
    public static IReadOnlyList<TradeSignal> Evaluate(IEnumerable<MarketSeries> items, TradingSettings settings, TradingBudget budget)
    {
        var unlimited = items.Select(item => (item, signal: Evaluate(item, settings, budget, long.MaxValue))).ToList();
        var remaining = budget.Spendable;
        var result = new List<TradeSignal>();
        foreach (var (item, signal) in unlimited.OrderByDescending(x => x.signal.ExpectedRoi ?? -1).ThenBy(x => x.item.ItemId))
        {
            if (signal.Status is not ("buy" or "watch") || signal.LimitPrice is null)
            {
                result.Add(signal);
                continue;
            }

            var funded = Evaluate(item, settings, budget, remaining);
            if (funded.Status == "buy") remaining -= funded.Quantity * funded.LimitPrice!.Value;
            result.Add(funded);
        }

        return result;
    }

    /// <summary>Replays the signal at every scan in the last <paramref name="hours"/> and records status changes to or from buy/watch.</summary>
    public static IReadOnlyList<SignalEvent> Replay(IEnumerable<MarketSeries> items, TradingSettings settings, TradingBudget budget, int hours = 48)
    {
        var events = new List<SignalEvent>();
        foreach (var item in items)
        {
            if (item.Scans.Count == 0) continue;
            var since = item.Scans[^1].At.AddHours(-hours);
            string? previous = null;
            for (var index = 0; index < item.Scans.Count; index++)
            {
                if (item.Scans[index].At < since) continue;
                var signal = Evaluate(item with { Scans = item.Scans.Take(index + 1).ToList() }, settings, budget, long.MaxValue);
                var status = signal.Status is "buy" or "watch" ? signal.Status : "none";
                if (previous is not null && status != previous)
                {
                    events.Add(new SignalEvent(item.Scans[index].At, item.ItemId, item.Name, previous, status,
                        signal.Indicators.Price, signal.Indicators.Fair));
                }

                previous = status;
            }
        }

        return [.. events.OrderByDescending(e => e.At).ThenBy(e => e.ItemId)];
    }

    /// <summary>Wilder RSI over the last <paramref name="period"/> price changes; null with fewer than period + 1 prices.</summary>
    public static decimal? Rsi(IReadOnlyList<long> prices, int period)
    {
        if (prices.Count < period + 1) return null;
        double gain = 0, loss = 0;
        for (var i = 1; i <= period; i++)
        {
            var change = Math.Log((double)prices[i] / prices[i - 1]);
            if (change > 0) gain += change; else loss -= change;
        }

        gain /= period;
        loss /= period;
        for (var i = period + 1; i < prices.Count; i++)
        {
            var change = Math.Log((double)prices[i] / prices[i - 1]);
            gain = (gain * (period - 1) + Math.Max(change, 0)) / period;
            loss = (loss * (period - 1) + Math.Max(-change, 0)) / period;
        }

        return loss == 0 ? 100 : Math.Round((decimal)(100 - 100 / (1 + gain / loss)), 1);
    }

    /// <summary>Change of the median of the last 3 listed scans vs the median of scans within ±3h of <paramref name="ago"/> earlier.</summary>
    public static decimal? Change(IReadOnlyList<ScanPoint> listed, TimeSpan ago)
    {
        if (listed.Count < 2) return null;
        var target = listed[^1].At - ago;
        long[] past = [.. listed.Where(s => (s.At - target).Duration() <= TimeSpan.FromHours(3)).Select(s => s.MinBuyout!.Value)];
        if (past.Length == 0) return null;
        var recent = Median([.. listed.TakeLast(3).Select(s => s.MinBuyout!.Value)]);
        return Math.Round((decimal)recent / Median(past) - 1, 4);
    }

    private static long Median(long[] values)
    {
        var sorted = values.Order().ToArray();
        var middle = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
    }

    private static double MedianDouble(double[] values)
    {
        var sorted = values.Order().ToArray();
        var middle = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
    }
}
