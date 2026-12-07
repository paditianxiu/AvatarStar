using AvatarStar.Server.Game.Resources;

namespace AvatarStar.Server.Game;

internal sealed partial class PlayerStore
{
    public sealed partial class PlayerState
    {
        private const int GemStorage = (int)ShopItemDatabase.ItemType.Item;
        internal const int GemSlotOpenPrice = 5000;
        internal const int GemRemovalGoldPrice = 1000;
        internal const int GemRemovalDiamondPrice = 1;
        private const string InvalidGemAction = "msgbox_common_num_1306";
        private const string MissingGemMaterial = "msgbox_common_backpack_02";
        private const int GemSlotCount = 5;
        private const int DefaultGemSlotMask = (1 << 0) | (1 << 2);

        internal InventoryItem? FindGemSocketCard(string? pid) => FindItemByPid(pid, 5, 6);

        private static bool GemSlotEnabled(InventoryItem card, int pos) =>
            pos is >= 0 and < GemSlotCount && ((card.OpenGemSlotMask | DefaultGemSlotMask) & (1 << pos)) != 0;

        internal bool TryOpenGemSlot(string pid, int pos)
        {
            lock (_stateLock)
            {
                if (FindGemSocketCard(pid) is not { } card ||
                    !TryLocateInventoryItem(card.Pid, out var storage, out var cardSlot, out _)) return false;
                if (pos is < 0 or >= GemSlotCount || GemSlotEnabled(card, pos) ||
                    !Storages.TryGetValue(GemStorage, out var bag)) return false;
                var drill = bag.FirstOrDefault(x => SocketGemCatalog.IsDrill(x.Value) && GetItemCountForConsume(x.Value) > 0);
                if (drill.Value is null || !TrySpendCurrency(1, GemSlotOpenPrice)) return false;
                ConsumeGemStack(bag, drill.Key, drill.Value, 1);
                Storages[storage][cardSlot] = card with
                {
                    OpenGemSlotMask = card.OpenGemSlotMask | (1 << pos),
                    Grade = Math.Min(5, card.Grade + 1),
                    IsBind = "Y"
                };
                return true;
            }
        }

        internal string? EnchaseGems(string pid, IReadOnlyDictionary<int, string> placements)
        {
            lock (_stateLock)
            {
                if (FindGemSocketCard(pid) is not { } card || placements.Count == 0 ||
                    !TryLocateInventoryItem(card.Pid, out var storage, out var cardSlot, out _) ||
                    placements.Keys.Any(pos => !GemSlotEnabled(card, pos)))
                    return InvalidGemAction;
                if (!Storages.TryGetValue(GemStorage, out var bag)) return MissingGemMaterial;

                var sources = new Dictionary<string, (int Slot, InventoryItem Item, ShopItemDatabase.ShopItem Definition)>();
                foreach (var group in placements.Values.GroupBy(x => x, StringComparer.Ordinal))
                {
                    var source = bag.FirstOrDefault(x => x.Value.Pid == group.Key);
                    if (source.Value is null || SocketGemCatalog.Find(source.Value) is not { } definition ||
                        GetItemCountForConsume(source.Value) < group.Count()) return MissingGemMaterial;
                    sources.Add(group.Key, (source.Key, source.Value, definition));
                }

                var stones = card.SocketedGems?.ToDictionary() ?? new Dictionary<int, InventoryItem>();
                foreach (var (pos, stonePid) in placements)
                {
                    var (_, source, definition) = sources[stonePid];
                    // The client confirms destructive replacement before sending a placement in a filled socket.
                    stones[pos] = source with
                    {
                        Pid = NextPid++.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        Slot = 0, Quantity = 1, Unit = 1, UnitType = 1, Remain = 0, IsRenew = false,
                        Sid = definition.Sid, Subtype = definition.Subtype, SubType = definition.Subtype,
                        Grade = definition.Grade, Display = definition.Display, Description = definition.Description,
                        Attributes = SocketGemCatalog.GetAttributes(definition), IsBind = "Y"
                    };
                }
                foreach (var (stonePid, source) in sources)
                    ConsumeGemStack(bag, source.Slot, source.Item, placements.Values.Count(x => x == stonePid));

                Storages[storage][cardSlot] = card with { SocketedGems = stones, IsBind = "Y" };
                return null;
            }
        }

        internal string? RemoveSocketGem(string pid, int pos, int currency)
        {
            lock (_stateLock)
            {
                if (FindGemSocketCard(pid) is not { } card || card.SocketedGems is not { } oldStones ||
                    !oldStones.TryGetValue(pos, out var stone) ||
                    !TryLocateInventoryItem(card.Pid, out var storage, out var cardSlot, out _) ||
                    currency is not (1 or 2)) return InvalidGemAction;
                if (!TrySpendCurrency(currency, currency == 1 ? GemRemovalGoldPrice : GemRemovalDiamondPrice))
                    return MissingGemMaterial;

                if (!Storages.TryGetValue(GemStorage, out var bag))
                    Storages[GemStorage] = bag = new Dictionary<int, InventoryItem>();
                var freeSlot = 1;
                while (bag.ContainsKey(freeSlot)) freeSlot++;
                bag.Add(freeSlot, stone with { Slot = freeSlot });
                var stones = oldStones.ToDictionary();
                stones.Remove(pos);
                Storages[storage][cardSlot] = card with { SocketedGems = stones };
                return null;
            }
        }

        internal string? SynthesizeGem(int inputSid, int count, out InventoryItem? output)
        {
            output = null;
            var input = ShopItemDatabase.GetShopItem(inputSid);
            if (!SocketGemCatalog.CanSynthesize(input) || count is < 1 or > SocketGemCatalog.MaxSynthesisCount)
                return "msgbox_common_num_1342";

            lock (_stateLock)
            {
                EnsureStarterInventory();
                if (!Storages.TryGetValue(GemStorage, out var bag)) return "msgbox_common_blueprint_clew_03";
                var materials = bag.Where(x => SocketGemCatalog.Find(x.Value)?.Sid == inputSid)
                    .OrderBy(x => x.Key).ToArray();
                var materialCount = count * SocketGemCatalog.SynthesisMaterialCount;
                if (materials.Sum(x => (long)GetItemCountForConsume(x.Value)) < materialCount)
                    return "msgbox_common_blueprint_clew_03";
                var goldPrice = count * SocketGemCatalog.SynthesisGoldPrice;
                if (Gp < goldPrice) return MissingGemMaterial;
                if (SocketGemCatalog.RollSynthesisResult(input!) is not { } definition) return InvalidGemAction;

                // Stage the whole operation before writing either the inventory or the balance.
                var remaining = materialCount;
                var bound = false;
                var consumed = new List<(int Slot, InventoryItem Item, int Count)>();
                foreach (var (slot, item) in materials)
                {
                    var take = Math.Min(remaining, GetItemCountForConsume(item));
                    if (take <= 0) continue;
                    consumed.Add((slot, item, take));
                    bound |= item.IsBind is "Y" or "true";
                    remaining -= take;
                    if (remaining == 0) break;
                }

                var resultStack = bag.OrderBy(x => x.Key).FirstOrDefault(x => x.Value.Sid == definition.Sid &&
                    SocketGemCatalog.Find(x.Value)?.Sid == definition.Sid &&
                    (x.Value.IsBind is "Y" or "true") == bound && GetItemCountForConsume(x.Value) <= int.MaxValue - count);
                foreach (var (slot, item, take) in consumed) ConsumeGemStack(bag, slot, item, take);
                Gp -= goldPrice;

                if (resultStack.Value is { } existing)
                {
                    var newCount = GetItemCountForConsume(existing) + count;
                    output = existing with { Quantity = newCount, Unit = newCount, UnitType = 1 };
                    bag[resultStack.Key] = output;
                }
                else
                {
                    var slot = 1;
                    while (bag.ContainsKey(slot)) slot++;
                    AddItem(GemStorage, slot, definition.Resource, SocketGemCatalog.Gem, definition.Grade, definition.Sid,
                        (int)ShopItemDatabase.ItemType.Item, count, subType: SocketGemCatalog.Gem,
                        display: definition.Display, description: definition.Description,
                        attributes: SocketGemCatalog.GetAttributes(definition));
                    output = bag[slot] with { IsBind = bound ? "Y" : "N" };
                    bag[slot] = output;
                }
                return null;
            }
        }

        private static void ConsumeGemStack(Dictionary<int, InventoryItem> bag, int slot, InventoryItem item, int count)
        {
            var remaining = GetItemCountForConsume(item) - count;
            if (remaining == 0) bag.Remove(slot);
            else bag[slot] = WithConsumedCount(item, remaining);
        }

        internal Dictionary<string, double> GetCardGemAttributes(InventoryItem? card)
        {
            var totals = new Dictionary<string, double>(StringComparer.Ordinal);
            if (card?.SocketedGems is not { } stones) return totals;
            foreach (var (pos, stone) in stones)
            {
                if (!GemSlotEnabled(card, pos) || SocketGemCatalog.Find(stone) is not { } definition ||
                    Character.Level < definition.Level) continue;
                foreach (var (key, value) in SocketGemCatalog.GetAttributes(definition))
                    totals[key] = totals.GetValueOrDefault(key) + value;
            }
            return totals;
        }

        internal int GetCardGemBattleForce(InventoryItem? card) => card?.SocketedGems is { } stones
            ? stones.Where(x => GemSlotEnabled(card, x.Key)).Sum(x =>
                SocketGemCatalog.Find(x.Value) is { } gem && Character.Level >= gem.Level
                    ? (int)ResolveItemForce(gem.Tip, "battleForce") : 0)
            : 0;

        internal static object[] BuildCardGemSlots(InventoryItem card) => Enumerable.Range(0, GemSlotCount).Select(pos =>
        {
            var enabled = GemSlotEnabled(card, pos);
            var stone = enabled ? card.SocketedGems?.GetValueOrDefault(pos) : null;
            var definition = stone is not null ? SocketGemCatalog.Find(stone) : null;
            var attrs = SocketGemCatalog.GetAttributes(definition);
            var itemId = (definition?.Sid ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return (object)new
            {
                num = pos, isEnable = enabled ? "Y" : "N", itemId, sid = itemId,
                ownedItemId = stone?.Pid ?? "0", resource = definition?.Resource ?? "", grade = definition?.Grade ?? 0,
                pluses = new { armor = attrs.GetValueOrDefault("armor"), stamina = attrs.GetValueOrDefault("stamina"),
                    recovery = attrs.GetValueOrDefault("recovery"), cureQuantity = attrs.GetValueOrDefault("cureQuantity") },
                displayName = definition?.Display ?? "", globalLV = definition?.Level ?? 0, level = definition?.Level ?? 0,
                battleForce = (int)ResolveItemForce(definition?.Tip, "battleForce"),
                effect = definition?.Tip is IReadOnlyDictionary<string, object?> tip ? tip.GetValueOrDefault("effect") ?? "" : ""
            };
        }).ToArray();
    }
}
