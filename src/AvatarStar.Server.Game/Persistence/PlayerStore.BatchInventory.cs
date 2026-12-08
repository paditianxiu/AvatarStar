using AvatarStar.Server.Game.Resources;

namespace AvatarStar.Server.Game;

internal partial class PlayerStore
{
    public sealed partial class PlayerState
    {
        private const string NotInBag = "msgbox_lobby_disassemble_error_notinbag";
        private const string CannotDecompose = "msgbox_datalist_cannot_be_disassembled";
        private const string CannotRemoveEquipped = "msgbox_common_conditionkey_024";
        private const string RewardFailed = "msgbox_common_conditionkey_183";

        internal sealed record InventoryBatchResult(int Done, int Skipped, string? SkipKey,
            IReadOnlyList<DecompositionMaterial> Materials);

        internal InventoryBatchResult ApplyInventoryBatch(int storageType, IReadOnlyList<string> pids, bool decompose)
        {
            lock (_stateLock)
            {
                EnsureStarterInventory();
                var distinct = pids.Distinct(StringComparer.Ordinal).ToArray();
                var selected = new List<(int Slot, InventoryItem Item, bool ConsumeOne, InventoryItem? Mirror)>();
                var totals = new Dictionary<int, int>();
                string? skipKey = null;
                foreach (var pid in distinct)
                {
                    if (!Storages.TryGetValue(storageType, out var slots) ||
                        slots.FirstOrDefault(entry => entry.Value.Pid == pid) is not { Value: { } item, Key: var slot })
                    {
                        skipKey ??= NotInBag;
                        continue;
                    }

                    var mirror = storageType is 5 or 6 ? FindPairedWorkshopCard(storageType, slot, item) : null;
                    var protection = InventoryRemovalError(storageType, slot, item, mirror);
                    if (protection is not null)
                    {
                        skipKey ??= protection;
                        continue;
                    }

                    if (decompose && !TryPlanDecomposition(storageType, item, totals))
                    {
                        skipKey ??= CannotDecompose;
                        continue;
                    }

                    // A picked gem or gift represents one unit, while the trash removes the whole slot.
                    selected.Add((slot, item, decompose && storageType == 3, mirror));
                }

                var grants = new List<DecompositionMaterial>();
                if (decompose && selected.Count > 0)
                {
                    var snapshot = CaptureRewardGrantSnapshot();
                    foreach (var (sid, count) in totals)
                    {
                        if (!TryGrantSalvageReward(sid, count, grants))
                        {
                            RestoreRewardGrantSnapshot(snapshot);
                            return new(0, distinct.Length, RewardFailed, []);
                        }
                    }

                    // A saved workshop card can have two views of the same card. Return each socket once.
                    foreach (var (_, item, _, mirror) in selected)
                    {
                        if (storageType is 5 or 6 && (item.SocketedGems ?? mirror?.SocketedGems) is { } sockets)
                        {
                            foreach (var stone in sockets.Values)
                            {
                                if (TryReturnSalvagedSocket(stone, grants)) continue;
                                RestoreRewardGrantSnapshot(snapshot);
                                return new(0, distinct.Length, RewardFailed, []);
                            }
                        }
                    }
                }

                foreach (var (slot, item, consumeOne, mirror) in selected)
                {
                    var slots = Storages[storageType];
                    var count = consumeOne ? GetItemCountForConsume(slots[slot]) : 1;
                    if (count > 1)
                    {
                        slots[slot] = WithConsumedCount(slots[slot], count - 1);
                        continue;
                    }

                    slots.Remove(slot);
                    if (mirror is not null)
                        Storages[storageType == 5 ? 6 : 5].Remove(slot);
                }

                return new(selected.Count, distinct.Length - selected.Count, skipKey, grants);
            }
        }

        private string? InventoryRemovalError(int storageType, int slot, InventoryItem item, InventoryItem? mirror)
        {
            if (storageType is 5 or 6 && slot == 1)
                return "msgbox_common_conditionkey_025";
            if (IsStarterWeapon(item))
                return "msgbox_common_conditionkey_182";
            if (IsInventoryItemInUse(item) || (mirror is not null && IsInventoryItemInUse(mirror)))
                return CannotRemoveEquipped;
            return null;
        }

        private bool IsInventoryItemInUse(InventoryItem item) =>
            item.IsEquip == "Y" || item.Pid == EquippedAvatarPid || EquippedItemsByType.ContainsValue(item.Pid) ||
            _hotKeySlots.Values.Any(slot => slot?.ItemId == item.Pid) || _gestureSlots.ContainsValue(item.Pid);

        private InventoryItem? FindPairedWorkshopCard(int storageType, int slot, InventoryItem card)
        {
            // The two storage views assign different PIDs/SIDs to the saved model. A slot
            // alone is insufficient because a separately purchased card can occupy it.
            if (card.Avatar is null || !Storages.TryGetValue(storageType == 5 ? 6 : 5, out var other) ||
                !other.TryGetValue(slot, out var candidate) || candidate.Avatar is null ||
                card.Display != candidate.Display || card.Position != candidate.Position)
                return null;

            return LuaSerializer.Serialize(card.Avatar) == LuaSerializer.Serialize(candidate.Avatar) ? candidate : null;
        }

        private static bool TryPlanDecomposition(int storage, InventoryItem item, Dictionary<int, int> rewards)
        {
            var subtype = item.Subtype > 0 ? item.Subtype : item.SubType;
            if (storage == 2 && item.Type == 2 && (subtype is >= 1 and <= 16 or 102 or 103) && item.Grade >= 2 &&
                !IsTournamentWeapon(item))
            {
                // Reference equipment salvage returns one of the two materials, at equal odds.
                Add(Random.Shared.Next(2) == 0 ? 109 : 111, Math.Clamp(item.Grade, 2, 5));
                return true;
            }

            if (storage is 5 or 6 && item.Type is 5 or 6)
                return true;

            if (storage != 3 || item.Type != 3 || GetItemCountForConsume(item) <= 0)
                return false;
            if (SocketGemCatalog.Find(item) is { Grade: >= 2 } gem)
            {
                // 457 is the reference item. The local shop maps the same resource to 624011.
                Add(624011, 10 << (Math.Min(gem.Grade, 5) - 2));
                return true;
            }

            if (subtype != 109)
                return false;
            switch (item.Sid)
            {
                case 442:
                    Add(109, 100);
                    Add(111, 100);
                    Add(20628, 20);
                    return true;
                case 443:
                    Add(343, 30);
                    Add(20629, 2);
                    return true;
                default:
                    return false;
            }

            void Add(int sid, int count) => rewards[sid] = rewards.GetValueOrDefault(sid) + count;
        }

        private static bool IsTournamentWeapon(InventoryItem item) =>
            ShopItemDatabase.MatchWeapon(item.Sid, item.Resource, item.Subtype > 0 ? item.Subtype : item.SubType)?.Description
                .Contains("比赛专用武器", StringComparison.Ordinal) == true;

        private bool TryGrantSalvageReward(int sid, int count, List<DecompositionMaterial> grants)
        {
            if (ShopItemDatabase.GetShopItem(sid) is not { Type: ShopItemDatabase.ItemType.Item } definition)
                return false;
            var category = sid switch { 109 => 108, 111 => 110, 20628 => 3, _ => 0 };
            if (!TryGrantInventoryItem(3, definition.Subtype, definition.Grade, sid, definition.Resource,
                    count, 1, count, category, display: definition.Display, description: definition.Description))
                return false;
            grants.Add(new(definition.Resource, sid, 3, definition.Subtype, definition.Grade, count));
            return true;
        }

        private bool TryReturnSalvagedSocket(InventoryItem stone, List<DecompositionMaterial> grants)
        {
            if (!Storages.TryGetValue(3, out var props))
                Storages[3] = props = new();
            if (!TryAddPropToBag(props, stone with { Pid = string.Empty }, out _)) return false;
            grants.Add(new(stone.Resource, stone.Sid, stone.Type, stone.Subtype, stone.Grade, 1));
            return true;
        }
    }
}
