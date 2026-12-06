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
