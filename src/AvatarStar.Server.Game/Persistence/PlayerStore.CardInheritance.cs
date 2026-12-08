using AvatarStar.Server.Game.Resources;

namespace AvatarStar.Server.Game;

internal sealed partial class PlayerStore
{
    public sealed partial class PlayerState
    {
        internal const string InvalidCardInheritance = "msgbox_common_conditionkey_010";
        internal const int CardInheritPrice = 5000;
        internal const string CardConverterResource = "intensify_translation";
        internal static readonly string[] CardInheritanceProperties = ["stamina", "armor", "cureQuantity", "recovery"];
        internal static readonly (string Resource, int Category, int Count)[] CardInheritanceMaterials =
            [("wim_steel", 108, 5), ("wim_composite", 110, 5), ("wim_abrasive", 111, 2)];
        internal static readonly int[] CardCloneMaterialCounts = [3, 8, 3];

        internal long CountCardMaterial(string resource)
        {
            lock (_stateLock)
            {
                if (!Storages.TryGetValue(GemStorage, out var bag)) return 0;
                return bag.Values.Where(item => IsCardMaterial(item, resource))
                    .Aggregate(0L, (count, item) => AddInventoryCounts(count, GetItemCountForConsume(item)));
            }
        }

        private static bool IsCardMaterial(InventoryItem item, string resource) =>
            item.Type == GemStorage && string.Equals(item.Resource, resource, StringComparison.OrdinalIgnoreCase);

        internal static Dictionary<string, double> GetCardInheritanceProperties(InventoryItem? card)
        {
            var properties = new Dictionary<string, double>();
            foreach (var key in CardInheritanceProperties)
            {
                var value = card?.Attributes?.GetValueOrDefault(key) ?? 0;
                if (double.IsFinite(value) && value > 0) properties[key] = value;
            }
            return properties;
        }

        internal static (int Id, string Resource)? ResolveCardHeroSkill(InventoryItem? card)
        {
            if (card is null) return null;
            return (card.HeroSkillResource, card.Sid) switch
            {
                ("feud", _) or (_, 100173) => (76, "feud"),
                ("revengeAnger", _) or (_, 100153) => (0, "revengeAnger"),
                ("bloodPoison", _) or (_, 100154) => (0, "bloodPoison"),
                _ => null
            };
        }

        internal bool CanUseInheritanceSource(InventoryItem source) =>
            source.Slot != 1 && source.IsEquip != "Y" && source.Pid != EquippedAvatarPid;

        internal string? InheritAvatarCard(string targetPid, string sourcePid, int cloneType, bool useConvert,
            out InventoryItem? result)
        {
            lock (_stateLock)
            {
                result = null;
                if (cloneType is < 0 or > 7 || targetPid == sourcePid ||
                    FindGemSocketCard(targetPid) is not { } target || FindGemSocketCard(sourcePid) is not { } source ||
                    !CanUseInheritanceSource(source) ||
                    !TryLocateInventoryItem(target.Pid, out var targetStorage, out var targetSlot, out _) ||
                    !TryLocateInventoryItem(source.Pid, out var sourceStorage, out var sourceSlot, out _) ||
                    !Storages.TryGetValue(GemStorage, out var bag))
                    return InvalidCardInheritance;

                var sourceProperties = GetCardInheritanceProperties(source);
                var sourceSkill = ResolveCardHeroSkill(source);
                var sourceHasSockets = source.OpenGemSlotMask != 0 || source.SocketedGems is { Count: > 0 };
                var targetHasSockets = target.OpenGemSlotMask != 0 || target.SocketedGems is { Count: > 0 };
                if (cloneType == 0 && sourceProperties.Count == 0 && !sourceHasSockets && sourceSkill is null)
                    return InvalidCardInheritance;

                var attributes = target.Attributes?.ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase)
                    ?? new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                var movesProperties = cloneType == 0 || (cloneType & 1) != 0;
                if (movesProperties)
                {
                    foreach (var key in CardInheritanceProperties)
                    {
                        if (cloneType == 0)
                        {
                            if (sourceProperties.TryGetValue(key, out var value) && value > attributes.GetValueOrDefault(key))
                                attributes[key] = value;
                        }
                        else if (sourceProperties.TryGetValue(key, out var value)) attributes[key] = value;
                        else attributes.Remove(key);
                    }
                }

                var movesSockets = cloneType == 0 ? sourceHasSockets && !targetHasSockets : (cloneType & 2) != 0;
                var goesHero = (cloneType == 0 || (cloneType & 4) != 0) && sourceSkill is not null &&
                    ResolveCardHeroSkill(target) is null;
                var subtype = goesHero ? Math.Max(2, Math.Max(target.Subtype, source.Subtype)) : target.Subtype;
                var updated = target with
                {
                    IsBind = "Y",
                    Attributes = attributes,
                    OpenGemSlotMask = movesSockets ? source.OpenGemSlotMask : target.OpenGemSlotMask,
                    SocketedGems = movesSockets ? source.SocketedGems : target.SocketedGems,
                    HeroSkillResource = goesHero ? sourceSkill!.Value.Resource : target.HeroSkillResource,
                    Grade = goesHero ? Math.Max(target.Grade, source.Grade) : movesSockets ?
                        Math.Max(target.Grade, 1 + System.Numerics.BitOperations.PopCount((uint)(source.OpenGemSlotMask & ~DefaultGemSlotMask))) : target.Grade,
                    Subtype = subtype,
                    SubType = goesHero ? subtype : target.SubType
                };

                var requirements = CardInheritanceMaterials.Select(x => (x.Resource, x.Count)).ToList();
                var selectedCount = System.Numerics.BitOperations.PopCount((uint)cloneType);
                var converters = Enumerable.Range(0, 3).Where(i => (cloneType & (1 << i)) != 0)
                    .Sum(i => CardCloneMaterialCounts[i]);
                if (converters > 0 || useConvert) requirements.Add((CardConverterResource, Math.Max(1, converters)));
                var price = CardInheritPrice * Math.Max(1, selectedCount);
                if (Gp < price) return "msgbox_common_conditionkey_128";

                var deductions = new List<(int Slot, int Count)>();
                foreach (var (resource, count) in requirements)
                {
                    var remaining = count;
                    foreach (var (slot, item) in bag.OrderBy(x => x.Key))
                    {
                        if (!IsCardMaterial(item, resource)) continue;
                        var take = (int)Math.Min(remaining, GetItemCountForConsume(item));
                        if (take == 0) continue;
                        deductions.Add((slot, take));
                        remaining -= take;
                        if (remaining == 0) break;
                    }
                    if (remaining > 0) return "msgbox_common_blueprint_clew_03";
                }

                Gp -= price;
                foreach (var (slot, count) in deductions) ConsumeGemStack(bag, slot, bag[slot], count);
                Storages[targetStorage][targetSlot] = updated;
                Storages[sourceStorage].Remove(sourceSlot);
                result = updated;
                return null;
            }
        }
    }
}
