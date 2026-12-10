namespace TsmDashboard;

/// <summary>Lowest buyout of one item in one Blizzard auction house snapshot; null when the item was not listed.</summary>
public sealed record AhPoint(DateTime At, int ItemId, long? MinUnitPrice);

public static class RealmScans
{
    /// <summary>
    /// Use Blizzard for covered snapshots and TSM to bridge the start of history or a delayed Blizzard update.
    /// A missing item in a covered snapshot is unlisted. Blizzard points retain the latest earlier TSM market value.
    /// </summary>
    public static Dictionary<int, List<ScanPoint>> Merge(IEnumerable<int> items, IReadOnlyDictionary<int, List<ScanPoint>> tsm,
        IReadOnlyList<(DateTime At, DateTime FetchedAt, bool Whitelisted)> snapshots, IEnumerable<AhPoint> blizzard,
        IReadOnlyDictionary<int, DateTime>? trackedSince = null)
    {
        var mins = blizzard.ToDictionary(p => (p.ItemId, p.At), p => p.MinUnitPrice);
        var ordered = snapshots.OrderBy(s => s.At).ToList();
        var result = new Dictionary<int, List<ScanPoint>>();
        foreach (var item in items)
        {
            var added = trackedSince?.GetValueOrDefault(item) ?? DateTime.MinValue;
            var scans = tsm.GetValueOrDefault(item) ?? [];
            var covering = ordered.Where(s => !s.Whitelisted || s.FetchedAt >= added || mins.ContainsKey((item, s.At)))
                .Select(s => s.At).ToList();
            if (covering.Count == 0)
            {
                if (scans.Count > 0) result[item] = scans;
                continue;
            }

            var series = scans.Where(s => s.At < covering[0]).ToList();
            var market = 0;
            long? lastMarket = null;
            foreach (var at in covering)
            {
                for (; market < scans.Count && scans[market].At <= at; market++)
                {
                    lastMarket = scans[market].MarketValue ?? lastMarket;
                }

                series.Add(new ScanPoint(at, mins.GetValueOrDefault((item, at)), lastMarket));
            }

            series.AddRange(scans.Where(s => s.At > covering[^1]));
            result[item] = series;
        }

        return result;
    }
}
