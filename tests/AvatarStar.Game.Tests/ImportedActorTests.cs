using System.Text.Json;
using AvatarStar.Server.Game;
using AvatarStar.Server.Game.Config;
using AvatarStar.Server.Game.Resources;

internal static class ImportedActorTests
{
    internal static void Run(string root, SysAvatarPayloadConfig config, Action<bool, string> check)
    {
        using var catalog = JsonDocument.Parse(File.ReadAllText(Path.Combine(root,
            "src/AvatarStar.Server.Game/Config/finalcombat_items.json")));
        var weapons = catalog.RootElement.GetProperty("weapons").EnumerateArray().ToArray();
        check(catalog.RootElement.GetProperty("cards").GetArrayLength() == 0 && weapons.Length == 478,
            "catalog contains all imported weapons with retired costumes removed");
        var visibleCards = new HashSet<int>();
        var visibleWeapons = new HashSet<int>();
        for (var page = 1; ; page++)
        {
            var list = ShopItemProvider.GetAvatarCardListWithPaging(page, 6, "1", null, null);
            foreach (var item in list.items) visibleCards.Add(int.Parse(item["sid"].ToString()!));
            if (page >= list.totalPages) break;
        }
        check(visibleCards.Count > 0, "native costumes remain available");
        for (var sid = 320000; sid <= 320335; sid++)
        {
            check(!visibleCards.Contains(sid) && ShopItemDatabase.GetShopItem(sid) is null &&
                !ShopItemProvider.CanPurchaseItem(sid), $"retired costume {sid} cannot be listed or purchased");
        }
        for (var page = 1; ; page++)
        {
            var list = ShopItemProvider.GetShopItemListWithPaging(2, page, 12);
            foreach (var item in list.items) visibleWeapons.Add(int.Parse(item["sid"].ToString()!));
            if (page >= list.totalPages) break;
        }
        foreach (var entry in weapons)
        {
            var sid = entry.GetProperty("sid").GetInt32();
            var item = ShopItemDatabase.GetShopItem(sid);
            check(item is not null && ShopItemProvider.CanPurchaseItem(sid), $"imported weapon {sid} is purchasable");
            check(visibleWeapons.Contains(sid), $"imported weapon {sid} is reachable through shop pagination");
            check(item!.Prices.Any(p => p.Currency == ShopItemDatabase.CurrencyType.Gold && p.Price == 1),
                $"imported weapon {sid} has a valid gold price");
            check(ShopItemDatabase.TryGetShopItemByResource(item.Resource, out var resolved) && resolved.Sid == sid,
                $"weapon {sid} resolves battle stats by its imported resource");
            check(ShopItemDatabase.GetClientResource(item) == entry.GetProperty("resource").GetString(),
                $"weapon {sid} retains its client model name");
        }
        for (var occupation = 0; occupation < 5; occupation++)
        {
            var player = new PlayerStore().CreateCharacter(80000 + occupation, "Imported actor test", occupation, config);
            foreach (var entry in weapons.Where((_, i) => i % 31 == 0))
            {
                var item = ShopItemDatabase.GetShopItem(entry.GetProperty("sid").GetInt32())!;
                check(player.TryPurchaseToInventory(item, 1, item.Prices[0]), "weapon purchase creates inventory instance");
                var bought = player.Storages[2].Values.Single(i => i.Sid == item.Sid);
                check(player.TrySetHotKeySlot(1, bought.Pid), "imported weapon equips in battle hotbar");
                check(player.GetGameLoadoutItems().Any(i => i.Resource == item.Resource && i.Subtype == item.Subtype),
                    "imported weapon model and subtype reach battle loadout");
            }

            var starter = player.Storages[5][1];
            var avatarId = JsonSerializer.SerializeToElement(player.Character.EquipAvatar).GetProperty("avatarId").GetString();
            var retired = new { avatarId, skin = "{'fca_hidden_skin',1}", helmet = "{'fca_butcher_0_baroque02_cloth_lod0',8}" };
            var card = starter with { Slot = 2, Pid = "3200000", Sid = 320000, Avatar = retired, IsEquip = "Y" };
            player.Storages[5][2] = card;
            player.Storages[6][2] = card with { Type = 6, Pid = "3200001", Sid = 99999999 };
            player.Character = player.Character with { EquipAvatar = retired };
            player.EquippedAvatarPid = card.Pid;
            var restored = Restore(player);
            check(restored.GetEquippedAvatarItem()?.Pid == starter.Pid, "saved character returns to its native card");
            check(!restored.Storages[5].ContainsKey(2) && !restored.Storages[6].ContainsKey(2), "retired and copied cards are removed");
            check(restored.GetGameLoadoutItems().Any(i => i.Resource.StartsWith("fca_")), "imported weapon survives save/load");
            check(!restored.TrySaveAvatarCard(null, retired, null, null, null, 1, out _), "retired costume cannot be recreated");

            player.Storages[5].Remove(1);
            player.Storages[6].Remove(1);
            restored = Restore(player);
            var fallback = JsonSerializer.SerializeToElement(restored.Character.EquipAvatar);
            check(fallback.GetProperty("skin").GetString()!.Contains("onecolor_skin"), "missing native card restores a textured profession preset");
            check(restored.GetEquippedAvatarItem()?.Avatar is not null, "fallback costume is equipped");
        }
    }

    private static PlayerStore.PlayerState Restore(PlayerStore.PlayerState player) =>
        PlayerStore.PlayerState.FromSnapshot(JsonSerializer.Deserialize<PlayerStateSnapshot>(
            JsonSerializer.Serialize(player.ToSnapshot()))!);
}
