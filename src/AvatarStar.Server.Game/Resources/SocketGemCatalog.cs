namespace AvatarStar.Server.Game.Resources;

internal static class SocketGemCatalog
{
    internal const int Gem = 302;
    internal const int Jewelry = 303;
    internal const int Drill = 301;
    internal const string DrillResource = "intensify_notch";
    internal const int SynthesisMaterialCount = 5;
    internal const int SynthesisGoldPrice = 10000;
    internal const int MaxSynthesisCount = 20;
    private static readonly string[] GemColors = ["red", "yellow", "green", "blue"];

    internal static ShopItemDatabase.ShopItem? Find(InventoryItem item)
    {
        if (item.Type != (int)ShopItemDatabase.ItemType.Item ||
            !item.Resource.StartsWith("gem", StringComparison.OrdinalIgnoreCase)) return null;

        var exact = ShopItemDatabase.GetShopItem(item.Sid);
        if (IsStone(exact) && string.Equals(exact!.Resource, item.Resource, StringComparison.OrdinalIgnoreCase))
            return exact;

        // Legacy rewards may have an unrelated SID or subtype zero. Their resource is authoritative.
        var resource = item.Resource.EndsWith("05", StringComparison.OrdinalIgnoreCase) &&
            GemColors.Any(color => item.Resource.Equals($"gem_{color}05", StringComparison.OrdinalIgnoreCase))
            ? item.Resource + "_01" : item.Resource;
        return ShopItemDatabase.TryGetShopItemByResource(resource, out var match) && IsStone(match) ? match : null;
    }

    private static bool IsStone(ShopItemDatabase.ShopItem? item) =>
        item is { Type: ShopItemDatabase.ItemType.Item, Subtype: Gem or Jewelry };

    internal static bool CanSynthesize(ShopItemDatabase.ShopItem? input) =>
        input is { Type: ShopItemDatabase.ItemType.Item, Subtype: Gem, Grade: >= 1 and <= 4 };

    internal static ShopItemDatabase.ShopItem? RollSynthesisResult(ShopItemDatabase.ShopItem input)
    {
        if (!CanSynthesize(input)) return null;
        var color = input.Grade == 1 ? GemColors[Random.Shared.Next(GemColors.Length)] :
            GemColors.FirstOrDefault(c => input.Resource.Equals($"gem_{c}0{input.Grade}", StringComparison.OrdinalIgnoreCase));
        if (color is null) return null;

        var resource = $"gem_{color}0{input.Grade + 1}";
        if (input.Grade == 4) resource += $"_0{Random.Shared.Next(1, 4)}";
        return ShopItemDatabase.TryGetShopItemByResource(resource, out var result) &&
            result is { Type: ShopItemDatabase.ItemType.Item, Subtype: Gem } ? result : null;
    }

    internal static bool IsDrill(InventoryItem item) =>
        item.Type == (int)ShopItemDatabase.ItemType.Item &&
        string.Equals(item.Resource, DrillResource, StringComparison.OrdinalIgnoreCase);

    internal static Dictionary<string, double> GetAttributes(ShopItemDatabase.ShopItem? item)
    {
        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        if (item?.Tip is not IReadOnlyDictionary<string, object?> tip ||
            tip.GetValueOrDefault("plusMap") is not System.Collections.IEnumerable entries) return result;

        foreach (var entry in entries)
        {
            if (entry is not IReadOnlyDictionary<string, object?> bonus ||
                bonus.GetValueOrDefault("property") is not string property ||
                property is not ("armor" or "stamina" or "cureQuantity" or "recovery")) continue;

            var raw = Convert.ToString(bonus.GetValueOrDefault("value"), System.Globalization.CultureInfo.InvariantCulture);
            if (double.TryParse(raw, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) && value > 0)
                result[property] = value;
        }

        return result;
    }
}
