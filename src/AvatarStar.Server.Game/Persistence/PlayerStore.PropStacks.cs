using System.Globalization;
using AvatarStar.Server.Game.Resources;

namespace AvatarStar.Server.Game;

internal sealed partial class PlayerStore
{
    public sealed partial class PlayerState
    {
        private const int PropStorage = (int)ShopItemDatabase.ItemType.Item;

        // 1 is the legacy count representation. 3 is the count used by shop packs.
        private static bool IsCountedProp(InventoryItem item) =>
            item.Type == PropStorage && item.UnitType is 1 or 3 && item.Remain == 0 && !item.IsRenew &&
            item.Avatar is null && item.Position is null && item.SocketedGems is null;

        private static bool IsBoundProp(InventoryItem item) =>
            string.Equals(item.IsBind, "Y", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(item.IsBind, "true", StringComparison.OrdinalIgnoreCase);

        private static int PropSubtype(InventoryItem item) => item.SubType > 0 ? item.SubType : item.Subtype;

        private static bool CanStackProps(InventoryItem left, InventoryItem right) =>
            IsCountedProp(left) && IsCountedProp(right) &&
            left.Sid == right.Sid && left.Grade == right.Grade &&
            !string.IsNullOrWhiteSpace(left.Resource) &&
            string.Equals(left.Resource, right.Resource, StringComparison.OrdinalIgnoreCase) &&
            PropSubtype(left) == PropSubtype(right) &&
            (left.Category == right.Category || left.Category == 0 || right.Category == 0) &&
            IsBoundProp(left) == IsBoundProp(right) &&
            // Reward grants can omit a catalog snapshot. Preserve a snapshot when available.
            (left.Attributes is null || right.Attributes is null ||
             (left.Attributes.Count == right.Attributes.Count && left.Attributes.All(attribute =>
                 right.Attributes.TryGetValue(attribute.Key, out var value) && value.Equals(attribute.Value))));

        private static bool TryMergePropStacks(InventoryItem stack, InventoryItem incoming, out InventoryItem merged)
        {
            var count = GetItemCountForConsume(stack);
            var added = GetItemCountForConsume(incoming);
            if (count > long.MaxValue - added)
            {
                merged = stack;
                return false;
            }

            merged = stack with
            {
                Quantity = count + added,
                Unit = count + added,
                UnitType = stack.UnitType == 3 || incoming.UnitType == 3 ? 3 : 1,
                Category = stack.Category != 0 ? stack.Category : incoming.Category,
                IsEquip = incoming.IsEquip == "Y" ? "Y" : stack.IsEquip,
                Display = string.IsNullOrWhiteSpace(stack.Display) ? incoming.Display : stack.Display,
                Description = string.IsNullOrWhiteSpace(stack.Description) ? incoming.Description : stack.Description,
                Attributes = stack.Attributes ?? incoming.Attributes
            };
            return true;
        }

        private bool TryAddPropToBag(Dictionary<int, InventoryItem> bag, InventoryItem incoming, out InventoryItem result)
        {
            var existing = bag.OrderBy(entry => entry.Key)
                .FirstOrDefault(entry => CanStackProps(entry.Value, incoming));
            if (existing.Value is { } stack)
            {
                if (!TryMergePropStacks(stack, incoming, out result)) return false;
                bag[existing.Key] = result;
                return true;
            }

            var slot = FindFreeInventorySlot(bag);
            if (slot == 0)
            {
                result = incoming;
                return false;
            }

            result = IsCountedProp(incoming) ? WithConsumedCount(incoming, GetItemCountForConsume(incoming)) : incoming;
            result = result with
            {
                Pid = string.IsNullOrEmpty(incoming.Pid) ? NextPid++.ToString(CultureInfo.InvariantCulture) : incoming.Pid,
                Slot = slot
            };
            bag.Add(slot, result);
            return true;
        }

        private void MergeSavedPropStacks()
        {
            if (!Storages.TryGetValue(PropStorage, out var bag)) return;

            var pids = new Dictionary<string, string>(StringComparer.Ordinal);
            var groups = bag.Where(entry => IsCountedProp(entry.Value))
                .OrderBy(entry => entry.Key)
                .GroupBy(entry => (entry.Value.Sid, entry.Value.Resource.ToUpperInvariant()))
                .ToArray();
            foreach (var group in groups)
            {
                var keptSlots = new List<int>();
                foreach (var (slot, item) in group)
                {
                    var kept = keptSlots.Find(key => CanStackProps(bag[key], item));
                    if (kept == 0 || !TryMergePropStacks(bag[kept], item, out var merged))
                    {
                        bag[slot] = WithConsumedCount(item, GetItemCountForConsume(item));
                        keptSlots.Add(slot);
                        continue;
                    }

                    bag[kept] = merged;
                    bag.Remove(slot);
                    if (item.Pid != merged.Pid) pids[item.Pid] = merged.Pid;
                }
            }

            foreach (var (slot, hotKey) in _hotKeySlots.ToArray())
            {
                if (pids.TryGetValue(hotKey.ItemId, out var pid))
                    _hotKeySlots[slot] = hotKey with { ItemId = pid };
            }
            foreach (var (type, itemId) in EquippedItemsByType.ToArray())
            {
                if (pids.TryGetValue(itemId, out var pid)) EquippedItemsByType[type] = pid;
            }
        }

        private static int FindFreeInventorySlot(Dictionary<int, InventoryItem> slots) =>
            Enumerable.Range(1, int.MaxValue).FirstOrDefault(slot => !slots.ContainsKey(slot));

        // Totals used by queries can include several incompatible stacks.
        private static long AddInventoryCounts(long total, long count) =>
            total > long.MaxValue - count ? long.MaxValue : total + count;
    }
}
