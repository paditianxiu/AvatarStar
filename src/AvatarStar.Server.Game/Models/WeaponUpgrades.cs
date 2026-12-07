using System.Collections;
using System.Globalization;
using System.Text.Json;
using AvatarStar.Server.Game.Resources;

namespace AvatarStar.Server.Game;

internal static class WeaponUpgrades
{
    internal const int MaxRefitLevel = 20;
    internal const string Output = "addition_xOutPut";
    internal const string CriticalRate = "addition_xCriticalRate";
    internal const string Spread = "addition_xShootSpread";
    internal const string FireSpeed = "addition_xFireSpeed";
    internal const string Cooldown = "addition_xCoolDown";
    internal const string Range = "addition_xDistance";
    internal const string BlastRadius = "addition_xDamageRadius";
    internal const string Ammo = "addition_xAmmoOneClip";

    internal readonly record struct Property(string Name, string Field, double Maximum);
    internal readonly record struct Addition(string Name, double Value);

    internal static float NormalizeDistance(float value) => value > 100f ? value / 40f : value;

    internal static int RefitDamage(double output, int level) =>
        (int)Math.Round(output * Math.Clamp(level, 0, MaxRefitLevel) / 100, MidpointRounding.AwayFromZero);

    internal static int Damage(double output, int level, Addition? addition) =>
        (int)Math.Round(output, MidpointRounding.AwayFromZero) + RefitDamage(output, level) +
        (int)Value(addition, Output);

    internal static double Value(Addition? addition, string name) => addition is { } active && active.Name == name ? active.Value : 0d;

    internal static IReadOnlyDictionary<string, object?>? GetTip(InventoryItem item) =>
        ShopItemDatabase.MatchWeapon(item.Sid, item.Resource, item.Subtype)?.Tip as IReadOnlyDictionary<string, object?>;

    internal static Property[] GetProperties(int subtype, IReadOnlyDictionary<string, object?>? tip)
    {
        if (tip is null || !WeaponQuality.IsWeapon(2, subtype)) return [];
        var fields = new List<(string Name, string Field)> { (Output, "output"), (CriticalRate, "criticalRate") };
        if (subtype is not (11 or 12)) fields.Add((FireSpeed, "fireSpeed"));
        if (subtype is 1 or 2 or 3 or 4 or 5) fields.Add((Spread, "shootSpread"));
        if (subtype is not (6 or 13))
        {
            fields.Add((Ammo, "ammoOneClip"));
            fields.Add((Cooldown, "coolDown"));
        }
        if (subtype is 10 or 11 or 12 or 14) fields.Add((BlastRadius, "distance"));
        else if (subtype is not 16) fields.Add((Range, "distance"));

        return fields.Select(field =>
            TryBase(tip.GetValueOrDefault(field.Field), out var value) && value > 0
                ? new Property(field.Name, field.Field, Maximum(field.Name, value)) : default)
            .Where(property => property.Maximum > 0).ToArray();
    }

    internal static Addition? ResolveAddition(IReadOnlyDictionary<string, double>? additions, Property[] properties)
    {
        if (additions is not { Count: > 0 }) return null;
        Addition? selected = null;
        foreach (var (name, value) in additions)
        {
            if (!double.IsFinite(value) || value <= 0) continue;
            var canonical = name switch
            {
                "addition_xAttackSpeed" => FireSpeed,
                Range when properties.Any(p => p.Name == BlastRadius) => BlastRadius,
                _ => name
            };
            var property = properties.FirstOrDefault(p => p.Name.Equals(canonical, StringComparison.OrdinalIgnoreCase));
            if (property.Maximum <= 0) continue;
            var effective = Math.Min(value, property.Maximum);
            if (property.Name == Ammo) effective = Math.Ceiling(effective);
            if (property.Name == Output) effective = Math.Floor(effective);
            if (effective > 0 && (selected is null || effective > selected.Value.Value))
                selected = new Addition(property.Name, effective);
        }
        return selected;
    }

    private static double Maximum(string name, double value) => name switch
    {
        Ammo => Math.Clamp(Math.Ceiling(value / 10), 1, 2),
        Output => Math.Floor(value / 10),
        _ => value / 10
    };

    internal static bool TryBase(object? raw, out double value)
    {
        var first = raw switch
        {
            JsonElement { ValueKind: JsonValueKind.Array } array => array.EnumerateArray().Cast<object?>().FirstOrDefault(),
            IEnumerable array when raw is not string => array.Cast<object?>().FirstOrDefault(),
            _ => raw
        };
        return double.TryParse(Convert.ToString(first, CultureInfo.InvariantCulture), NumberStyles.Float,
            CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
    }

    internal static void ApplyTooltip(Dictionary<string, object?> tip, InventoryItem? item, int subtype)
    {
        if (!WeaponQuality.IsWeapon(2, subtype)) return;
        var properties = GetProperties(subtype, tip);
        var active = ResolveAddition(item?.AdditionMap, properties);
        foreach (var property in properties)
        {
            if (!TryBase(tip.GetValueOrDefault(property.Field), out var value)) continue;
            var refit = property.Name == Output ? RefitDamage(value, item?.RefitLevel ?? 0) : 0;
            var extra = Value(active, property.Name);
            // Lua's weapon detail uses positions 1/2/3 for base/green/orange, with a sparse middle position.
            tip[property.Field] = new object?[] { value, refit > 0 ? refit : null, extra > 0 ? extra : null };
        }
        if (active is not { } addition) return;
        TryBase(tip.GetValueOrDefault("distance"), out var distance);
        (string Label, string Value)? extraLine = addition.Name switch
        {
            Cooldown when subtype is not (11 or 12) => ("装填冷却", FormattableString.Invariant($"-{addition.Value:0.##} 秒")),
            Ammo when subtype is 10 or 11 or 12 => ("弹匣容量", FormattableString.Invariant($"+{addition.Value:0} 发")),
            FireSpeed when subtype == 10 => ("投掷间隔", FormattableString.Invariant($"-{addition.Value:0.###} 秒")),
            Range when subtype is not (6 or 13 or 15) => ("射程", FormattableString.Invariant($"+{addition.Value / (distance > 100 ? 40 : 1):0.##} 米")),
            _ => null
        };
        if (extraLine is { } line)
        {
            tip["upgradeLabel"] = line.Label;
            tip["upgradeEffect"] = line.Value;
        }
    }
}
