using AvatarStar.Server.Game.Resources;

namespace AvatarStar.Server.Game;

internal partial class PlayerStore
{
    public sealed partial class PlayerState
    {
        internal const int GestureSlotCount = 6;
        private readonly Dictionary<int, string> _gestureSlots = new();

        internal bool TryEquipGesture(int slot, string? pid)
        {
            if (slot is < 1 or > GestureSlotCount || string.IsNullOrWhiteSpace(pid)) return false;

            lock (_stateLock)
            {
                if (FindUsableGesture(pid) is null) return false;
                for (var previous = 1; previous <= GestureSlotCount; previous++)
                {
                    if (_gestureSlots.GetValueOrDefault(previous) == pid) _gestureSlots.Remove(previous);
                }

                _gestureSlots[slot] = pid;
                return true;
            }
        }

        internal bool TryUnequipGesture(int slot)
        {
            if (slot is < 1 or > GestureSlotCount) return false;

            lock (_stateLock)
            {
                _gestureSlots.Remove(slot);
                return true;
            }
        }

        internal string[] GetGestureResources()
        {
            lock (_stateLock)
            {
                var resources = new string[GestureSlotCount];
                for (var slot = 1; slot <= GestureSlotCount; slot++)
                {
                    resources[slot - 1] = _gestureSlots.TryGetValue(slot, out var pid)
                        ? FindUsableGesture(pid)?.Resource ?? string.Empty
                        : string.Empty;
                }

                return resources;
            }
        }

        private InventoryItem? FindUsableGesture(string pid)
        {
            const int gestureType = (int)ShopItemDatabase.ItemType.Gesture;
            if (!Storages.TryGetValue(gestureType, out var inventory)) return null;

            return inventory.Values.FirstOrDefault(item => item.Pid == pid && item.Type == gestureType &&
                item.Quantity > 0 && !string.IsNullOrWhiteSpace(item.Resource) &&
                (item.UnitType is < 2 or > 5 || item.Unit > 0));
        }

        private void RestoreGestures(PlayerStateSnapshot snapshot)
        {
            if (snapshot.GestureSlots is not { } slots) return;

            foreach (var (slot, pid) in slots.OrderBy(pair => pair.Key))
                TryEquipGesture(slot, pid);
        }
    }
}
