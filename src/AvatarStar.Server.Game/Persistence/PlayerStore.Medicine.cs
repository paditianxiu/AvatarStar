using AvatarStar.Server.Game.Resources;

namespace AvatarStar.Server.Game;

internal sealed partial class PlayerStore
{
    public sealed partial class PlayerState
    {
        private InventoryItem? FindBattleMedicine(HotKeySlot slot)
        {
            if (slot.Type != (int)ShopItemDatabase.ItemType.Item) return null;
            var item = FindItemByPid(slot.ItemId, (int)ShopItemDatabase.ItemType.Item);
            return item is { Type: (int)ShopItemDatabase.ItemType.Item } &&
                BattleMedicine.Find(item.Resource) is not null && GetItemCountForConsume(item) > 0 ? item : null;
        }

        internal bool TryConsumeBattleMedicine(GameLoadoutItem entry, out int remaining)
        {
            lock (_stateLock)
            {
                remaining = 0;
                if (!_hotKeySlots.TryGetValue(entry.Slot, out var slot) || FindBattleMedicine(slot) is not { } item ||
                    TryParsePidAsLong(item.Pid) != entry.ItemId ||
                    !string.Equals(item.Resource, entry.Resource, StringComparison.OrdinalIgnoreCase) ||
                    !TryLocateInventoryItem(item.Pid, out var storage, out var inventorySlot, out _) || storage != 3)
                    return false;

                remaining = GetItemCountForConsume(item) - 1;
                if (remaining == 0)
                {
                    Storages[storage].Remove(inventorySlot);
                    RemoveHotKeyReferencesToItem(item.Pid, exceptSlot: 0);
                }
                else
                {
                    Storages[storage][inventorySlot] = item.UnitType == 3
                        ? item with { Quantity = remaining, Unit = remaining }
                        : WithConsumedCount(item, remaining);
                }
                return true;
            }
        }
    }
}
