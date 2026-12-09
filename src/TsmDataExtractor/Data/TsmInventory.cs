using System.Globalization;
using System.Text.RegularExpressions;

namespace TsmDataExtractor.Data;

public sealed record InventoryLocation(string Character, string Location, IReadOnlyDictionary<string, int> Items);

/// <summary>Gold carried by a character (TSM's last saved GetMoney() value, in copper).</summary>
public sealed record CharacterMoney(string Character, long Copper);

public static class TsmInventory
{
    private static readonly Regex Header = new(
        """(?m)^[ \t]*\["s@(?<character>[^"\r\n]+) - (?<faction>Alliance|Horde) - (?<realm>[^"\r\n]+)@internalData@(?<kind>bag|bank|mail|auction)Quantity"\]\s*=""");
    private static readonly Regex Money = new(
        """(?m)^[ \t]*\["s@(?<character>[^"\r\n]+) - (?<faction>Alliance|Horde) - (?<realm>[^"\r\n]+)@internalData@money"\]\s*=(?<value>[^\r\n]*)""");
    private static readonly Regex Copper = new("""^\s*(?<copper>[0-9]{1,18})\s*,\s*$""");
    private static readonly Regex Table = new("""\G\s*\{(?<items>[^{}]*)\}\s*,""");
    private static readonly Regex Entry = new("""\G\s*\["(?<item>[^"\\\r\n]+)"\]\s*=\s*(?<quantity>[0-9]+)\s*,""");

    public static IReadOnlyList<InventoryLocation> Parse(string text, string realmSlug)
    {
        EnsureComplete(text);

        var locations = new List<InventoryLocation>();
        var seen = new HashSet<(string Character, string Location)>();
        foreach (Match header in Header.Matches(text))
        {
            if (!IsRealm(header, realmSlug))
            {
                continue;
            }

            var character = header.Groups["character"].Value;
            var location = header.Groups["kind"].Value switch
            {
                "bag" => "bags",
                "auction" => "auctions",
                var kind => kind
            };
            var table = Table.Match(text, header.Index + header.Length);
            if (!table.Success || !seen.Add((character, location)))
            {
                throw new InvalidDataException("Invalid or duplicate TSM inventory location.");
            }

            var entries = table.Groups["items"].Value;
            var items = new Dictionary<string, int>(StringComparer.Ordinal);
            var end = 0;
            foreach (Match entry in Entry.Matches(entries))
            {
                if (!int.TryParse(entry.Groups["quantity"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var quantity)
                    || !items.TryAdd(entry.Groups["item"].Value, quantity))
                {
                    throw new InvalidDataException("Invalid or duplicate TSM inventory quantity.");
                }

                end = entry.Index + entry.Length;
            }

            if (!entries.AsSpan(end).Trim().IsEmpty)
            {
                throw new InvalidDataException("Unrecognized TSM inventory entry.");
            }

            locations.Add(new InventoryLocation(character, location, items));
        }

        return locations;
    }

    /// <summary>Reads each character's saved gold. Characters without a saved value are omitted (unknown, not zero).</summary>
    public static IReadOnlyList<CharacterMoney> ParseMoney(string text, string realmSlug)
    {
        EnsureComplete(text);
        var balances = new List<CharacterMoney>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in Money.Matches(text))
        {
            if (!IsRealm(match, realmSlug))
            {
                continue;
            }

            var value = Copper.Match(match.Groups["value"].Value);
            var character = match.Groups["character"].Value;
            if (!value.Success || !seen.Add(character)
                || !long.TryParse(value.Groups["copper"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var copper))
            {
                throw new InvalidDataException("Invalid or duplicate TSM character gold.");
            }

            balances.Add(new CharacterMoney(character, copper));
        }

        return balances;
    }

    private static void EnsureComplete(string text)
    {
        var beginning = text.AsSpan().TrimStart();
        if (!beginning.StartsWith("TradeSkillMasterDB", StringComparison.Ordinal) || !beginning.TrimEnd().EndsWith("}", StringComparison.Ordinal))
        {
            throw new InvalidDataException("Incomplete or unrecognized TradeSkillMaster SavedVariables file.");
        }
    }

    private static bool IsRealm(Match match, string realmSlug) =>
        $"{match.Groups["realm"].Value}-{match.Groups["faction"].Value}".Replace(' ', '-')
            .Equals(realmSlug, StringComparison.OrdinalIgnoreCase);
}
