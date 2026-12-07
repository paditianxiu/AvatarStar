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

    internal static int ApplyArmorToDamage(int damage, float armor, float penetration)
    {
        if (damage <= 0) return 0;
        var effectiveArmor = Math.Max(0f, armor - penetration);
        var armorFactor = 1f - .75f * (1f - 1f / (1f + effectiveArmor / 470f));
        return Math.Max(1, (int)MathF.Round(damage * armorFactor));
    }

    internal static int StaminaHealthBonus(double stamina, int occupation)
    {
        var scale = occupation switch { 1 => 1.22, 2 => 0.83, _ => 1.0 };
        return (int)Math.Clamp(Math.Floor(3.619847 * stamina * scale), 0d, 100_000d);
    }

    internal static int PassiveRecoveryAmount(double recovery) =>
        (int)Math.Clamp(Math.Floor(1.107684 * recovery), 0d, 100_000d);

    internal static int ScaleOutgoingHealing(int amount, double cureQuantity) =>
        (int)Math.Clamp(Math.Round(amount * (1 + Math.Clamp(cureQuantity, 0d, 100_000d) * 0.002002)), 0d, int.MaxValue);

    public sealed partial class PlayerState
    {
        private static bool TryReadNumber(object? raw, out double value) =>
            double.TryParse(Convert.ToString(raw, CultureInfo.InvariantCulture), NumberStyles.Float,
                CultureInfo.InvariantCulture, out value) && double.IsFinite(value);

        internal (float Armor, float ArmorPenetration) GetCombatAttributes()
        {
            var totals = GetEquippedAttributeTotals();
            return ((float)Math.Clamp(totals.GetValueOrDefault("armor"), 0d, int.MaxValue),
                (float)Math.Clamp(totals.GetValueOrDefault("arp"), 0d, int.MaxValue));
        }

        internal int GetBattleMaxHealth()
        {
            var stamina = GetEquippedAttributeTotals().GetValueOrDefault("stamina");
            return Math.Max(1000, Character.MaxHealth) + StaminaHealthBonus(stamina, Character.Occupation);
        }

        internal Dictionary<string, double> GetEquippedAttributeTotals()
        {
            lock (_stateLock)
            {
                var totals = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                foreach (var pid in GetEquippedEquipmentPids())
                {
                    if (FindItemByPid(pid, (int)ShopItemDatabase.ItemType.Equipment) is not { } item) continue;
                    var subtype = item.Subtype > 0 ? item.Subtype : item.SubType;
                    var tip = ShopItemDatabase.MatchWeapon(item.Sid, item.Resource, subtype)?.Tip;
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
                if (FindItemByPid(EquippedAvatarPid, 5, 6) is { } card)
                {
                    AddInstanceAttributes(card);
                    foreach (var (key, value) in GetCardGemAttributes(card)) AddBonus(key, value);
                }
                return totals;

                void AddInstanceAttributes(InventoryItem item)
                {
                    if (item.Attributes is not { } attributes) return;
                    foreach (var (key, value) in attributes) AddBonus(key, value);
                }

                void AddBonus(string? key, double value)
                {
                    if (!double.IsFinite(value)) return;
                    var property = key?.Trim().ToLowerInvariant() switch
                    {
                        "armor" or "护甲" => "armor",
                        "arp" or "破甲" or "穿甲" or "护甲穿透" => "arp",
                        "stamina" => "stamina",
                        "cure" or "curequantity" => "cureQuantity",
                        "recovery" or "recoverycapacity" => "recoveryCapacity",
                        _ => null
                    };
                    if (property is not null && value != 0d)
                    {
                        totals[property] = totals.GetValueOrDefault(property) + value;
                    }
                }
            }
        }
    }
}
