using System.Text.RegularExpressions;
using AvatarStar.Server.Game;
using AvatarStar.Server.Game.Config;
using AvatarStar.Server.Game.Resources;

internal static class ShopTabsTests
{
    internal static async Task Run(SysAvatarPayloadConfig config, Action<bool, string> check)
    {
        var store = new PlayerStore();
        var player = store.CreateCharacter(76, "Shop catalogue", 4, config);
        using var lobby = await InventoryActionsTests.LobbySocket.Connect(store, new PracticeRoomManager(), player.Character.Id, 76);

        var first = await List("3", "9002", 1);
        var second = await List("3", "9002", 2);
        check(first.Contains("st = \"9002\"") && first.Contains("pages = 2") && first.Contains("page = 1") &&
              second.Contains("page = 2") && Sids(first).Count() == 8 && Sids(second).Count() == 3,
            "medicine tab returns two pages with the same selector and 11 total items");
        check(Sids(first).Concat(Sids(second)).Order().SequenceEqual(new[] { 9, 90, 94, 95, 20721, 20722, 20723, 624026, 624027, 624028, 624029 }),
            "medicine tab lists every battle medicine and no other props");
        check(ShopItemDatabase.GetShopItem(20724) is { Type: ShopItemDatabase.ItemType.Item, Subtype: 100 },
            "pet first-aid kit retains its general item listing");

        first = await List("2", "103", 1);
        var last = await List("2", "103", 11);
        check(first.Contains("st = \"103\"") && first.Contains("pages = 11") &&
              Sids(first).Count() == 8 && last.Contains("page = 11") && Sids(last).Count() == 6,
            "equipment ring tab returns all 86 listings across 11 pages");
        check(!(await List("2", "102", 1)).Contains("ring06_indie"), "rings do not appear in the back-device tab");
        var gifts = Sids(await List("3", "111", 1)).ToArray();
        check(gifts.Length > 0 && gifts.All(sid => ShopItemDatabase.GetShopItem(sid)?.Subtype == 111),
            "gift listings still use their original selector");

        const int ringSid = 214;
        var tip = await lobby.Rpc("tip_sys_item", ("sid", ringSid.ToString()));
        check(tip.Contains("subType = 103") && tip.Contains("ring06_indie") && tip.Contains("plusMap ="), "ring details use the ring tooltip fields");
        player.Gp = 5000;
        var reply = await Buy(ringSid);
        check(reply.StartsWith("ok = 1") && player.Gp == 2300 &&
              player.Storages[2].Values.Any(item => item is { Sid: ringSid, Subtype: 103, Resource: "ring06_indie" }),
            "ring purchase debits the listed price and keeps ring equipment type");

        player.Tb = 100;
        reply = await Buy(9);
        var bandages = player.Storages[3].Values.Single(item => item.Sid == 9);
        check(reply.StartsWith("ok = 1") && player.Tb == 94 && bandages is { Quantity: 10, Unit: 10 } &&
              player.TrySetHotKeySlot(7, bandages.Pid), "bandage purchase grants all ten advertised units");
        var equipped = player.GetGameLoadoutItems().Single(item => item is { ItemType: 3, Resource: "bengdai" });
        check(equipped.Quantity == 10 && player.TryConsumeBattleMedicine(equipped, out var remaining) && remaining == 9 &&
              player.FindInventoryItemByPid(bandages.Pid) is { Quantity: 9, Unit: 9 },
            "the purchased medicine pack equips with its full count and spends one unit");

        var removed = ShopItemDatabase.GetAllShopItems().Values
            .Where(item => item.Category is "Item_blueprint" or "Item_piece").ToArray();
        check(removed.Count(item => item.Category == "Item_blueprint") == 19 &&
              removed.Count(item => item.Category == "Item_piece") == 87 &&
              removed.All(item => ShopItemProvider.GetShopItem(item.Sid) is null && !ShopItemProvider.CanPurchaseItem(item.Sid) &&
                  item.Prices.All(price => !ShopItemProvider.TryGetPriceById(item.Sid, price.PriceId).found)),
            "all blueprints and equipment fragments keep item definitions but lose their shop offers and prices");
        check(!Sids(await List("3", "112,304", 1)).Any() &&
              ShopItemProvider.GetShopItemsByCategory("Item_blueprint").Count == 0 &&
              ShopItemProvider.GetShopItemsByCategory("Item_piece").Count == 0,
            "the explicit shop selectors and category lists return no blueprints or equipment fragments");
        var removedSids = removed.Select(item => item.Sid).ToHashSet();
        var recommended = await lobby.Rpc("shop_item_list", ("t", "0"), ("pageSize", "100"));
        check(Sids(recommended).Any() && !Sids(recommended).Any(removedSids.Contains),
            "the mixed shop list contains offers without any delisted products");
        var oldBalance = (player.Gp, player.Mb, player.Tb);
        foreach (var item in removed.GroupBy(item => item.Category).Select(group => group.First()))
        {
            var entry = $"3,{item.Subtype},{item.Sid},{item.Prices[0].PriceId}";
            var direct = await lobby.RpcInMemory("shop_buy", ("buy", entry));
            var gift = await lobby.RpcInMemory("shop_give", ("receiverId", player.Character.Id.ToString()), ("give", entry));
            check(direct.StartsWith("ok = 0") && gift.StartsWith("ok = 0") &&
                  player.CountStorageItems(3, item.Sid, 0, 0) == 0 && (player.Gp, player.Mb, player.Tb) == oldBalance,
                $"direct purchase and gift cannot grant delisted {item.Category}");
        }

        var food = ShopItemDatabase.GetShopItem(20592)!;
        var bulk = food.Prices.Single(price => price.Unit == 10);
        player.Gp = 10000;
        var pack = await lobby.RpcInMemory("shop_buy", ("buy", $"3,300,{food.Sid},{bulk.PriceId}"));
        check(pack.StartsWith("ok = 1") && player.Gp == 1000 &&
              player.CountStorageItems(3, food.Sid, 300, 0) == 10,
            "the reference 9000-gold pet-food price grants the advertised ten units");
        var foodStack = player.Storages[3].Values.Single(item => item.Sid == food.Sid);
        var singleFood = food.Prices.Single(price => price.Unit == 1);
        var secondPack = await lobby.RpcInMemory("shop_buy", ("buy", $"3,300,{food.Sid},{singleFood.PriceId}"));
        check(secondPack.StartsWith("ok = 1") && player.Storages[3].Values.Single(item => item.Sid == food.Sid) is
              { Quantity: 11, Unit: 11, UnitType: 3 } mergedFood && mergedFood.Pid == foodStack.Pid,
            "repeat purchases with different pack sizes add to a single persistent prop PID");

        // Fill every visible storage cell before adding a large grant to an occupied stack.
        for (var slot = 1; slot <= 120; slot++)
        {
            if (!player.Storages[3].ContainsKey(slot))
                player.AddItem(3, slot, "stack_test_filler", 100, 1, 95000 + slot, 3);
        }
        var slotsBeforeGrant = player.Storages[3].Count;
        var bulkGrant = player.TryGrantInventoryItem(3, food.Subtype, food.Grade, food.Sid, food.Resource,
            int.MaxValue, 1, int.MaxValue);
        var largeCount = (long)int.MaxValue + 11;
        check(bulkGrant && player.Storages[3].Count == slotsBeforeGrant &&
              player.CountStorageItems(3, food.Sid, 0, 0) == largeCount &&
              player.Storages[3][foodStack.Slot].Pid == foodStack.Pid,
            "a filled prop grid still absorbs a reward past the old 32-bit count limit");
        var bag = await lobby.Rpc("storage_storage_list", ("t", "3"), ("p", "1"), ("s", "24"));
        check(Regex.Matches(bag, $@"\bsid\s*=\s*{food.Sid}(?:\D|$)").Count == 1 &&
              Regex.IsMatch(bag, $@"\bquantity\s*=\s*{largeCount}(?:\D|$)"),
            "the character-items payload has one food row with the full stack count");
        check(player.TryConsumeStorageResource(3, food.Resource, 1) &&
              player.Storages[3][foodStack.Slot] is { Quantity: var quantity, Unit: var unit } &&
              quantity == largeCount - 1 && unit == quantity,
            "spending one from a shop pack updates both count fields without changing the stack");

        var buffCard = await lobby.Rpc("tip_sys_item", ("sid", "624020"));
        check(buffCard.Contains("gb20") && buffCard.Contains("金币收益:提高20%。持续时间:1小时。"),
            "the newly listed 20-percent gold card shows its reference effect text");

        var byDisplay = await lobby.Rpc("shop_item_list", ("t", "2"), ("q", " 翔龙之辉 "), ("occupation", "0"));
        var byOtherProfession = await lobby.Rpc("shop_item_list", ("t", "2"), ("q", "翔龙之辉"), ("occupation", "1"));
        check(Sids(byDisplay).Contains(20019) && byDisplay.Contains("q = \"翔龙之辉\"") && !Sids(byOtherProfession).Contains(20019),
            "catalogue search matches localized weapon names and preserves the profession filter");
        var exact = await lobby.Rpc("shop_item_list", ("q", "２０５９２"), ("p", "2"));
        check(Sids(exact).SequenceEqual(new[] { 20592 }) && exact.Contains("page = 1") && exact.Contains("total = 1"),
            "full-width SKU search is exact and paginates over matches rather than the current page");
        var noDelisted = await lobby.Rpc("shop_item_list", ("q", removed.First().Sid.ToString()));
        check(!Sids(noDelisted).Any() && noDelisted.Contains("total = 0"), "search does not restore delisted items");

        var weaponTypes = new HashSet<int> { 1, 2, 3, 4, 5, 6, 10, 11, 12, 13, 14, 15, 16 };
        var weapons = ShopItemDatabase.GetAllShopItems().Values.Where(item =>
            item.Type == ShopItemDatabase.ItemType.Equipment && weaponTypes.Contains(item.Subtype) &&
            ShopItemProvider.CanPurchaseItem(item.Sid)).ToArray();
        check(weapons.Length > 0 && weapons.All(item => !string.IsNullOrWhiteSpace(item.Description) &&
              !Regex.IsMatch(item.Description, @"^(?:id|tips|ui)_[a-z0-9_]+$", RegexOptions.IgnoreCase)),
            "every shop weapon has readable description text");
        var referenceWeapon = await lobby.Rpc("tip_sys_item", ("sid", "20000"));
        check(referenceWeapon.Contains("resource = \"stick_sh01\"") &&
              referenceWeapon.Contains("僵尸猎人遗失了他心爱的球棒"),
            "the maritime baseball bat shows its reference description in the shop tooltip");
        var importedRifle = await lobby.Rpc("tip_sys_item", ("sid", "220001"));
        var importedSword = await lobby.Rpc("tip_sys_item", ("sid", "220005"));
        check(importedRifle.Contains("description = \"「AK47」") &&
              importedSword.Contains("description = \"「阔剑」") && importedRifle.Contains("弹匣容量 35 发"),
            "imported weapon tooltips describe the selected item and its configured stats");
        var weaponOffer = await lobby.Rpc("shop_item_list", ("t", "2"), ("q", "220001"));
        check(Sids(weaponOffer).SequenceEqual(new[] { 220001 }) && weaponOffer.Contains("「AK47」"),
            "the shop listing exposes the same item-specific description");

        Task<string> List(string type, string tab, int page) => lobby.Rpc("shop_item_list",
            ("t", type), ("st", tab), ("currency", "1,2,4"), ("p", page.ToString()), ("pageSize", "8"));
        Task<string> Buy(int sid)
        {
            var item = ShopItemDatabase.GetShopItem(sid)!;
            return lobby.RpcInMemory("shop_buy", ("buy", $"{(int)item.Type},{item.Subtype},{item.Sid},{item.Prices[0].PriceId}"));
        }
        static IEnumerable<int> Sids(string reply) => Regex.Matches(reply, @"\bsid\s*=\s*(\d+)")
            .Select(match => int.Parse(match.Groups[1].Value));
    }
}
