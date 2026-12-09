namespace TsmDashboard;

/// <summary>Where to post an item you own. Action: "post", "hold" (cheapest listing far below fair value) or "none" (no price data).</summary>
public sealed record SellAdvice(string Action, long? PostAt, long? NetAfterCut, long? Fair, long? Floor, long? Competitor, string Reason);

/// <summary>
/// TSM-style posting: undercut the cheapest listing by 1c, but never below 80% of fair value and never above 2× fair.
/// Fair value is the middle of realm market value, realm recent value and EU average sale price.
/// </summary>
public static class SellAdvisor
{
    public const decimal FloorShare = 0.8m;
    public const decimal MaxShare = 2m;

    public static SellAdvice Advise(long? realmMarket, long? realmRecent, long? regionAvgSale, long? cheapestListing)
    {
        long[] sources = [.. new[] { realmMarket, realmRecent, regionAvgSale }.OfType<long>().Where(v => v > 0).Order()];
        if (sources.Length == 0) return new SellAdvice("none", null, null, null, null, cheapestListing, "No price data");

        var middle = sources.Length / 2;
        var fair = sources.Length % 2 == 1 ? sources[middle] : (sources[middle - 1] + sources[middle]) / 2;
        var floor = (long)Math.Ceiling(fair * FloorShare);
        var max = (long)Math.Floor(fair * MaxShare);
        var competitor = cheapestListing is > 0 ? cheapestListing : null;

        if (competitor is { } low && low < floor)
        {
            return new SellAdvice("hold", null, null, fair, floor, competitor,
                $"Cheapest listing is {Math.Round((1 - (decimal)low / fair) * 100):0}% under fair value. Wait for it to sell, or buy it out if it's a deal.");
        }

        var (post, reason) = competitor switch
        {
            null => (fair, "No competing listing: post at fair value"),
            { } high when high > max => (max, "Cheapest listing is over 2× fair value: capped at 2× fair"),
            { } other => (Math.Max(floor, other - 1), "Undercut the cheapest listing by 1c")
        };
        return new SellAdvice("post", post, post - (long)Math.Floor(post * TradingEngine.AuctionCut), fair, floor, competitor, reason);
    }
}
