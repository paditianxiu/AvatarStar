using System.Collections;
using System.Globalization;
using System.Text.RegularExpressions;
using AvatarStar.Server.Game.Resources;

namespace AvatarStar.Server.Game;

internal sealed partial class PlayerStore
{
    internal (float Armor, float ArmorPenetration) GetCombatAttributes(long characterId)
    {
        if (characterId is <= 0 or > int.MaxValue) return default;
        PlayerState? player;
        lock (_lock) _players.TryGetValue((int)characterId, out player);
        return player?.GetCombatAttributes() ?? default;
    }

    public sealed partial class PlayerState
    {
        private static bool TryReadNumber(object? raw, out double value) =>
            double.TryParse(Convert.ToString(raw, CultureInfo.InvariantCulture), NumberStyles.Float,
                CultureInfo.InvariantCulture, out value) && double.IsFinite(value);

        internal (float Armor, float ArmorPenetration) GetCombatAttributes()
        {
            lock (_stateLock)
            {
                var armor = 0d;
                var penetration = 0d;
                foreach (var pid in GetEquippedEquipmentPids())
                {
                    if (FindItemByPid(pid, (int)ShopItemDatabase.ItemType.Equipment) is not { } item) continue;
                    var tip = ShopItemDatabase.GetShopItem(item.Sid)?.Tip;
                    if (tip is IReadOnlyDictionary<string, object?> properties)
                    {
                        var hasNumericBonus = false;
                        if (properties.GetValueOrDefault("plusMap") is IEnumerable entries)
                        {
                            foreach (var entry in entries)
                            {
                                if (entry is not IReadOnlyDictionary<string, object?> bonus ||
                                    !TryReadNumber(bonus.GetValueOrDefault("value"), out var value) || value == 0d) continue;
                                hasNumericBonus = true;
                                AddBonus(bonus.GetValueOrDefault("property")?.ToString(), value);
                            }
                        }
                        if (!hasNumericBonus)
                        {
                            AddBonus("armor", ResolveItemForce(tip, "armor"));
                            AddBonus("arp", ResolveItemForce(tip, "arp"));
                            if (properties.GetValueOrDefault("effect") is string effect)
                            {
                                foreach (Match match in Regex.Matches(effect,
                                             @"([+-]?\d+(?:\.\d+)?)\s*(护甲穿透|护甲|破甲|穿甲|armor|arp)", RegexOptions.IgnoreCase))
                                {
                                    if (TryReadNumber(match.Groups[1].Value, out var value))
                                        AddBonus(match.Groups[2].Value, value);
                                }
                            }
                        }
                    }
                    AddInstanceAttributes(item);
                }
                if (FindItemByPid(EquippedAvatarPid, (int)ShopItemDatabase.ItemType.AvatarCard) is { } card)
                    AddInstanceAttributes(card);
                return ((float)Math.Clamp(armor, 0d, int.MaxValue), (float)Math.Clamp(penetration, 0d, int.MaxValue));

                void AddInstanceAttributes(InventoryItem item)
                {
                    if (item.Attributes is not { } attributes) return;
                    foreach (var (key, value) in attributes) AddBonus(key, value);
                }

                void AddBonus(string? key, double value)
                {
                    if (!double.IsFinite(value)) return;
                    switch (key?.Trim().ToLowerInvariant())
                    {
                        case "armor" or "护甲": armor += value; break;
                        case "arp" or "破甲" or "穿甲" or "护甲穿透": penetration += value; break;
                    }
                }
            }
        }
    }
}
