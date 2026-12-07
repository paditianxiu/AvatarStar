using AvatarStar.Server.Game.Resources;

namespace AvatarStar.Server.Game;

internal partial class PlayerStore
{
    public sealed partial class PlayerState
    {
        internal sealed record DecompositionMaterial(string Resource, int Sid, int Type, int Subtype, int Grade, int Quantity)
        {
            public int PrizeId => Sid;
        }
        internal sealed record DecompositionResult(int Done, int Skipped, string? SkipKey, IReadOnlyList<DecompositionMaterial> Materials);

        internal bool IsStarterWeapon(InventoryItem item)
        {
            if (item.Type != 2 || (item.Subtype > 0 ? item.Subtype : item.SubType) is < 1 or > 16)
                return false;
            if (item.IsStarterWeapon)
                return true;

            // Older saves assign the original weapons their instance IDs before the starter avatar card.
            var pid = TryParsePidAsLong(item.Pid);
            return string.IsNullOrEmpty(item.Display) &&
                   Storages.TryGetValue(5, out var cards) && cards.TryGetValue(1, out var starterCard) &&
                   pid > 0 && pid < TryParsePidAsLong(starterCard.Pid);
        }

        internal DecompositionResult DecomposeWeapons(IReadOnlyList<string> pids)
        {
            lock (_stateLock)
            {
                var weapons = new List<(int Slot, InventoryItem Item)>();
                var distinctPids = pids.Distinct(StringComparer.Ordinal).ToArray();
                string? skipKey = null;
                foreach (var pid in distinctPids)
                {
                    if (!TryLocateInventoryItem(pid, out var storage, out var slotIndex, out var item) || item is null)
                        skipKey ??= "msgbox_lobby_disassemble_error_notinbag";
                    else if (storage != 2 || item.Type != 2 || (item.Subtype > 0 ? item.Subtype : item.SubType) is < 1 or > 16)
                        skipKey ??= "msgbox_common_conditionkey_181";
                    else if (IsStarterWeapon(item))
                        skipKey ??= "msgbox_common_conditionkey_182";
                    else if (item.IsEquip == "Y" || EquippedItemsByType.ContainsValue(item.Pid) ||
                             _hotKeySlots.Values.Any(slot => slot?.ItemId == item.Pid))
                        skipKey ??= "msgbox_common_conditionkey_024";
                    else
                        weapons.Add((slotIndex, item));
                }

                if (weapons.Count == 0)
                    return new(0, distinctPids.Length, skipKey, []);

                var grants = new List<DecompositionMaterial>();
                var snapshot = CaptureRewardGrantSnapshot();
                var steel = weapons.Sum(item => Math.Clamp(item.Item.Grade, 1, 5));
                var composite = weapons.Sum(item => Math.Max(0, Math.Clamp(item.Item.Grade, 1, 5) - 2));
                if (!GrantDecompositionMaterial("wim_steel", 109, steel, 108, "id_datalist_Alloy_Steel", grants) ||
                    !GrantDecompositionMaterial("wim_composite", 111, composite, 110, "id_datalist_Composites", grants))
                {
                    RestoreRewardGrantSnapshot(snapshot);
                    return new(0, distinctPids.Length, "msgbox_common_conditionkey_183", []);
                }

                // None of the selected weapons are in an equipment or quick bar slot.
                foreach (var (slot, _) in weapons)
                    Storages[2].Remove(slot);
                return new(weapons.Count, distinctPids.Length - weapons.Count, skipKey, grants);
            }
        }

        private bool GrantDecompositionMaterial(string resource, int sid, int count, int category,
            string display, List<DecompositionMaterial> grants)
        {
            if (count == 0)
                return true;

            if (!GrantRefitMaterialStack(resource, sid, count, category, display, out var material))
                return false;

            grants.Add(material);
            return true;
        }

        internal static bool IsUsableLoudspeaker(InventoryItem item) =>
            item.Type == 3 && (item.Subtype == 100 || item.SubType == 100) &&
            LoudspeakerResources.Contains(item.Resource);

        private static readonly HashSet<string> LoudspeakerResources = new(StringComparer.OrdinalIgnoreCase)
        {
            "loudspeaker", "loudspeaker_blue", "loudspeaker_gold", "loudspeaker_green", "loudspeaker_purple", "loudspeaker_red"
        };

        internal bool TryUseShopDiscountCard(string? pid, long now)
        {
            lock (_stateLock)
            {
                if (!TryLocateInventoryItem(pid, out var storage, out var slot, out var item) ||
                    storage != 3 || item is not { Type: 3, Sid: 624023 } ||
                    !string.Equals(item.Resource, "card_month_discount", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                var count = GetItemCountForConsume(item);
                if (count <= 0) return false;

                if (count == 1)
                    Storages[storage].Remove(slot);
                else
                    Storages[storage][slot] = WithConsumedCount(item, count - 1);

                Character = Character with
                {
                    ShopDiscountUntil = Math.Max(now, Character.ShopDiscountUntil) + 30L * 24 * 60 * 60
                };
                return true;
            }
        }

        internal int CountStorageItems(int storage, int sid, int subtype, int category)
        {
            lock (_stateLock)
            {
                EnsureStarterInventory();
                if (!Storages.TryGetValue(storage, out var slots)) return 0;

                var count = 0;
                foreach (var item in slots.Values)
                {
                    var drill = SocketGemCatalog.IsDrill(item);
                    var gem = SocketGemCatalog.Find(item);
                    var itemSubtype = drill ? SocketGemCatalog.Drill : gem?.Subtype ?? (item.SubType > 0 ? item.SubType : item.Subtype);
                    var matches = sid > 0
                        ? (gem?.Sid ?? item.Sid) == sid
                        : (subtype <= 0 || itemSubtype == subtype) && (category <= 0 || (drill ? 1 : item.Category) == category);
                    if (matches) count += GetItemCountForConsume(item);
                }

                return count;
            }
        }

        internal bool TryConsumeLoudspeaker(string? pid)
        {
            lock (_stateLock)
            {
                if (!TryLocateInventoryItem(pid, out var storage, out var slot, out var item) || item is null ||
                    storage != 3 || !IsUsableLoudspeaker(item))
                    return false;

                var count = GetItemCountForConsume(item);
                if (count == 0)
                    return false;

                if (count == 1)
                    Storages[storage].Remove(slot);
                else
                    Storages[storage][slot] = WithConsumedCount(item, count - 1);
                return true;
            }
        }
    }
}
