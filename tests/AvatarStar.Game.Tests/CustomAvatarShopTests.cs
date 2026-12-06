using System.Text.Json;
using AvatarStar.Server.Game.Config;
using AvatarStar.Server.Game;
using AvatarStar.Server.Game.Resources;

internal static class CustomAvatarShopTests
{
    public static void Run(SysAvatarPayloadConfig config, Action<bool, string> check)
    {
        const string customSelector = "9001";
        var expected = new Dictionary<int, (string Display, string Mesh)>
        {
            [330000] = ("id_custom_naxida_card", "custom_naxida_body_lod0"),
            [330001] = ("id_custom_gugugaga_card", "custom_gugugaga_body_lod0"),
            [330002] = ("id_custom_seren_card", "custom_seren_body_lod0"),
            [330003] = ("id_custom_mianduoli_card", "custom_mianduoli_body_lod0"),
            [330004] = ("id_custom_chisa_card", "custom_chisa_body_lod0"),
            [330005] = ("id_custom_aemeath_card", "custom_aemeath_body_lod0"),
            [330006] = ("id_custom_hana_card", "custom_hana_body_lod0"),
        };
        var (cards, pages, page) = ShopItemProvider.GetAvatarCardListWithPaging(1, 6, customSelector, 4, "1,2,4");
        var (remainingCards, remainingPages, remainingPage) = ShopItemProvider.GetAvatarCardListWithPaging(2, 6, customSelector, 4, "1,2,4");
        var actual = cards.Concat(remainingCards).ToDictionary(card => int.Parse((string)card["sid"]));
        check(pages == 2 && page == 1 && cards.Count == 6 && remainingPages == 2 && remainingPage == 2 &&
            remainingCards.Count == 1 && (string)remainingCards[0]["sid"] == "330006" &&
            actual.Keys.ToHashSet().SetEquals(expected.Keys), "custom tab lists all custom avatars across both pages");
        check(ShopItemProvider.GetAvatarCardListWithPaging(1, 6, customSelector, null, "2,4").items.Count == 0,
            "custom tab still applies the currency filter");
        foreach (var selector in new[] { "1", "", "1,2" })
        {
            for (var i = 1; ; i++)
            {
                var normal = ShopItemProvider.GetAvatarCardListWithPaging(i, 6, selector, null, null);
                check(normal.items.All(item => !expected.ContainsKey(int.Parse((string)item["sid"]))),
                    "custom cards are excluded from each normal tab page");
                if (i >= normal.totalPages) break;
            }
        }
        foreach (var (sid, appearance) in expected)
        {
            var card = actual[sid];
            check((int)card["type"] == 5 && (int)card["subtype"] == 1, $"custom card {sid} uses the normal card protocol");
            check((string)card["display"] == appearance.Display, $"custom card {sid} uses its own localization key");
            check(ShopItemProvider.CanPurchaseItem(sid), $"custom card {sid} can be purchased by SID");
            var item = ShopItemDatabase.GetShopItem(sid)!;
            var player = new PlayerStore().CreateCharacter(99999, "Custom avatar test", 4, config);
            check(player.TryPurchaseToInventory(item, 1, item.Prices[0]), $"custom card {sid} uses the normal purchase path");
            var stored = player.Storages[5].Values.Single(item => item.Sid == sid);
            check(player.EquipAvatarCard(stored.Pid), $"custom card {sid} can be equipped");
            var restored = PlayerStore.PlayerState.FromSnapshot(JsonSerializer.Deserialize<PlayerStateSnapshot>(
                JsonSerializer.Serialize(player.ToSnapshot()))!);
            check(restored.Character.Occupation == 4 && restored.GetEquippedAvatarItem()?.Sid == sid &&
                JsonSerializer.Serialize(restored.Character.EquipAvatar).Contains(appearance.Mesh),
                $"custom appearance {sid} survives a save without changing occupation");
        }
    }
}
