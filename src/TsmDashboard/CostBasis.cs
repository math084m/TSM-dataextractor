namespace TsmDashboard;

public sealed record CostLot(long Id, string ItemString, int Quantity, long UnitPrice, DateOnly? AcquiredOn, string? Note, DateTime CreatedAt);
public sealed record TrackedBuy(string ItemString, int Quantity, long UnitPrice, DateTime OccurredAt);

/// <summary>How the units currently held are paid for. Units not covered by TSM buys or manual lots are estimated.</summary>
public sealed record ItemCost(string ItemString, int Held, int TrackedUnits, decimal TrackedCost, int ManualUnits, decimal ManualCost, int EstimatedUnits);

public static class CostBasis
{
    /// <summary>
    /// Assigns held units to purchases newest first (oldest units are assumed sold first). TSM-recorded buys come first;
    /// manual lots cover the remainder. Anything left has no known cost.
    /// </summary>
    public static IReadOnlyList<ItemCost> Calculate(
        IReadOnlyDictionary<string, int> held, IEnumerable<TrackedBuy> buys, IEnumerable<CostLot> lots)
    {
        var buysByItem = buys.GroupBy(b => b.ItemString)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(b => b.OccurredAt).ToList(), StringComparer.Ordinal);
        var lotsByItem = lots.GroupBy(l => l.ItemString)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(l => l.AcquiredOn.HasValue).ThenByDescending(l => l.AcquiredOn)
                .ThenByDescending(l => l.Id).ToList(), StringComparer.Ordinal);
        var result = new List<ItemCost>();
        foreach (var (item, quantity) in held.OrderBy(h => h.Key, StringComparer.Ordinal))
        {
            var remaining = quantity;
            int trackedUnits = 0, manualUnits = 0;
            decimal trackedCost = 0, manualCost = 0;
            foreach (var buy in buysByItem.GetValueOrDefault(item) ?? [])
            {
                if (remaining == 0) break;
                var take = Math.Min(remaining, buy.Quantity);
                trackedUnits += take;
                trackedCost += (decimal)take * buy.UnitPrice;
                remaining -= take;
            }

            foreach (var lot in lotsByItem.GetValueOrDefault(item) ?? [])
            {
                if (remaining == 0) break;
                var take = Math.Min(remaining, lot.Quantity);
                manualUnits += take;
                manualCost += (decimal)take * lot.UnitPrice;
                remaining -= take;
            }

            result.Add(new ItemCost(item, quantity, trackedUnits, trackedCost, manualUnits, manualCost, remaining));
        }

        return result;
    }
}
