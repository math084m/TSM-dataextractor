namespace TsmDashboard;

public enum SellModel { Conservative, Realm, Blend }

public sealed record DealSettings(SellModel Model = SellModel.Conservative, decimal MinRoi = 0.2m, long MinProfit = 100,
    decimal MinSoldPerDay = 1, decimal MinSaleRate = 0.1m);

public sealed record Deal(int ItemId, string? Name, string? Note, long Buy, long Sell, long? RealmMarket, long? RealmRecent,
    long? RegionAvgSale, long NetSale, long? Deposit, long DepositRisk, long Profit, decimal Roi, decimal SoldPerDay, decimal SaleRate,
    decimal? TrendChange, IReadOnlyList<long> Trend, string Confidence, IReadOnlyList<string> Warnings);

public sealed record DealPage(DealSettings Settings, DateTime? ScannedAt, int Scanned, IReadOnlyList<Deal> Deals);

/// <summary>
/// Flip finder: buy the realm's cheapest listing and resell near the item's fair value.
/// Profit = sale after 5% AH cut − buy − expected 8h deposit loss over the reposts needed to sell (1/saleRate − 1 failures).
/// </summary>
public static class DealFinder
{
    public const decimal AuctionCut = 0.05m;
    public const decimal DepositRate8h = 0.2m;
    private const decimal FallingTrend = -0.10m;

    /// <summary>Evaluates one item. <paramref name="vendorSell"/> null means the deposit is unknown and left out.</summary>
    public static Deal? Evaluate(WhitelistItem item, long? vendorSell, DealSettings settings)
    {
        if (item.RealmMinBuyout is not > 0 || item.SoldPerDay is not { } soldPerDay || item.SaleRate is not { } saleRate
            || soldPerDay < settings.MinSoldPerDay || saleRate < settings.MinSaleRate || saleRate <= 0)
        {
            return null;
        }

        long[] sources = [.. new[] { item.RealmMarketValue, item.RealmRecent, item.RegionAvgSale }.OfType<long>().Where(v => v > 0)];
        long? sell = settings.Model switch
        {
            SellModel.Realm => item.RealmMarketValue,
            SellModel.Blend => sources.Length == 0 ? null : Median(sources),
            _ => sources.Length == 0 ? null : sources.Min()
        };
        if (sell is not > 0) return null;

        var buy = item.RealmMinBuyout.Value;
        var net = sell.Value - (long)Math.Floor(sell.Value * AuctionCut);
        long? deposit = vendorSell is > 0 ? Math.Max(1, (long)Math.Floor(vendorSell.Value * DepositRate8h)) : null;
        var depositRisk = deposit is { } d ? (long)Math.Round(d * (1 / Math.Min(saleRate, 1) - 1)) : 0;
        var profit = net - buy - depositRisk;
        var roi = Math.Round((decimal)profit / buy, 4);
        if (profit < settings.MinProfit || roi < settings.MinRoi) return null;

        var spread = sources.Length < 2 ? 1 : (decimal)(sources.Max() - sources.Min()) / sources.Max();
        var confidence = sources.Length == 3 && spread <= 0.25m ? "high" : sources.Length >= 2 && spread <= 0.5m ? "medium" : "low";
        var warnings = new List<string>();
        if (item.TrendChange <= FallingTrend) warnings.Add($"Realm price falling ({item.TrendChange:P0} in 7d)");
        if (item.RealmMarketValue is null) warnings.Add("No realm market value; sell estimate from EU data");
        if (deposit is null) warnings.Add("Vendor price unknown; deposit risk not included");
        if (soldPerDay < 3) warnings.Add("Thin market; may take days to sell");

        return new Deal(item.ItemId, item.Name, item.Note, buy, sell.Value, item.RealmMarketValue, item.RealmRecent, item.RegionAvgSale,
            net, deposit, depositRisk, profit, roi, soldPerDay, saleRate, item.TrendChange, item.Trend, confidence, warnings);
    }

    /// <summary>Finds deals across items, looking up vendor prices only for items that pass before deposit costs.</summary>
    public static async Task<IReadOnlyList<Deal>> FindAsync(IEnumerable<WhitelistItem> items, Func<int, Task<long?>> vendorSell,
        DealSettings settings)
    {
        var candidates = items.Where(item => Evaluate(item, null, settings) is not null).ToList();
        var vendor = await Task.WhenAll(candidates.Select(item => vendorSell(item.ItemId)));
        return [.. candidates.Select((item, index) => Evaluate(item, vendor[index], settings)).OfType<Deal>()
            .OrderByDescending(deal => deal.Profit).ThenBy(deal => deal.ItemId)];
    }

    private static long Median(long[] values)
    {
        var sorted = values.Order().ToArray();
        var middle = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
    }
}
