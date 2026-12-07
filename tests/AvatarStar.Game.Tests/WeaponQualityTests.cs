using System.Text.Json;
using AvatarStar.Server.Game;
using AvatarStar.Server.Game.Config;
using AvatarStar.Server.Game.Resources;

internal static class WeaponQualityTests
{
    internal static void Run(SysAvatarPayloadConfig config, Action<bool, string> check)
    {
        var equipment = ShopItemDatabase.GetAllShopItems();
        var weapons = equipment.Values.Where(x => WeaponQuality.IsWeapon((int)x.Type, x.Subtype)).ToArray();
        check(weapons.Length >= 968 && weapons.All(x => x.Grade is >= 1 and <= 5 && ReadTipNumber(x, "battleForce") > 0),
            "all weapons have catalog rarity and battle force");
        var grades = new Dictionary<int, int>();
        for (var page = 1; ; page++)
        {
            var payload = ShopItemProvider.GetShopItemListWithPaging(2, page, 100);
            foreach (var item in payload.items) grades[Convert.ToInt32(item["sid"])] = Convert.ToInt32(item["grade"]);
            if (page >= payload.totalPages) break;
        }
        check(weapons.All(x => grades.GetValueOrDefault(x.Sid) == x.Grade), "all weapon shop pages carry catalog rarity");
        check(grades.Count == weapons.Length, "default all-weapons list excludes independent back equipment and rings");
        const string clientWeaponTab = "1,2,3,4,5,6,10,11,12,13,14,15,16";
        for (var profession = 0; profession < 4; profession++)
        {
            var mask = 1 << profession;
            var expected = weapons.Where(x => x.Occupation > 0 && (x.Occupation & mask) != 0).Select(x => x.Sid).ToHashSet();
            var actual = new HashSet<int>();
            for (var page = 1; ; page++)
            {
                var result = ShopItemProvider.GetShopItemListWithPaging(new ShopItemProvider.ShopListQuery(2, clientWeaponTab, null, profession, "1,2,4", page, 8));
                actual.UnionWith(result.items.Select(x => Convert.ToInt32(x["sid"])));
                if (page >= result.totalPages) break;
            }
            expected.RemoveWhere(sid => equipment[sid].Prices?.Any(p => (int)p.Currency is 1 or 2 or 4) != true);
            check(actual.Count > 0 && actual.SetEquals(expected), $"shop filter profession {profession} matches the item mask across pages");
        }
        var backs = ShopItemProvider.GetShopItemListWithPaging(new ShopItemProvider.ShopListQuery(2, "102", null, null, "1,2,4", 1, 100));
        check(backs.items.Count == 33 && backs.items.All(x => Convert.ToInt32(x["subtype"]) == 102) &&
            backs.items.All(x => !grades.ContainsKey(Convert.ToInt32(x["sid"]))), "all 33 back devices belong to their dedicated tab");
        check(PlayerStore.StaminaHealthBonus(65, 0) == 235 && PlayerStore.StaminaHealthBonus(65, 1) == 287 &&
              PlayerStore.PassiveRecoveryAmount(14) == 15 && PlayerStore.ScaleOutgoingHealing(100, 65) == 113 &&
              PlayerStore.ApplyArmorToDamage(100, 65, 0) == 91, "gem attributes use the client formulas in battle");


        foreach (var (sid, grade, battle, venture) in new[]
        {
            (20001, 1, 270, 135), (20003, 2, 300, 150), (20005, 3, 315, 158),
            (20009, 4, 354, 177), (20019, 5, 366, 183), (20301, 1, 270, 135), (20302, 1, 118, 0)
        })
        {
            var item = equipment[sid];
            check(item.Grade == grade && ReadTipNumber(item, "grade") == grade &&
                  ReadTipNumber(item, "battleForce") == battle && ReadTipNumber(item, "ventureForce") == venture,
                $"weapon {sid} matches the reference definition");
        }

        var old = JsonSerializer.Deserialize<InventoryItem>("""
            {"Grade":5,"Pid":"777123","Slot":20,"Type":2,"Subtype":1,"SubType":1,
             "Resource":"smg_01","Sid":20001,"Quantity":1,"UnitType":1,"Unit":1,
             "Remain":1,"RefitLevel":7,"RefitTotalExp":12345,"PlusLevel":7}
            """)!;
        check(old.Grade == 1 && (old with { Grade = 3 }).Grade == 1, "legacy weapon resolves catalog rarity");
        var restored = JsonSerializer.Deserialize<InventoryItem>(JsonSerializer.Serialize(old))!;
        check(restored.Grade == 1 && restored.Pid == old.Pid && restored.RefitTotalExp == 12345 && restored.PlusLevel == 7,
            "catalog rarity preserves item identity and enhancement progress");
        check((old with { Subtype = 101, SubType = 101 }).Grade == 5, "badges retain saved rarity");
        check((old with { Subtype = 102, SubType = 102 }).Grade == 5, "back equipment retains saved rarity");
        check((old with { Type = 5 }).Grade == 5, "costume cards retain saved rarity");
        check((old with { Subtype = 0 }).Grade == 1, "legacy subType alias resolves weapon rarity");

        var player = new PlayerStore().CreateCharacter(98234, "Weapon rarity test", 0, config);
        player.Storages[2][20] = old;
        check(player.TrySetHotKeySlot(1, old.Pid), "legacy weapon equips");
        var saved = player.ToSnapshot();
        var loaded = PlayerStore.PlayerState.FromSnapshot(JsonSerializer.Deserialize<PlayerStateSnapshot>(JsonSerializer.Serialize(saved))!);
        check(loaded.Storages[2][20].Grade == 1 && loaded.Storages[2][20].Pid == old.Pid, "weapon rarity after player save/load");
        check(loaded.GetGameLoadoutItems().Any(x => x.ItemId == 777123 && x.Grade == 1), "battle loadout carries catalog rarity");
        var hotkeys = JsonSerializer.SerializeToElement(loaded.GetHotKeySlots());
        check(hotkeys.EnumerateArray().Any(x => x.TryGetProperty("resource", out var r) && r.GetString() == "smg_01" &&
                                               x.TryGetProperty("grade", out var g) && g.GetInt32() == 1),
            "lobby hotbar carries catalog rarity");

        var rings = equipment.Values.Where(x => x.Type == ShopItemDatabase.ItemType.Equipment && x.Subtype == 103).ToArray();
        check(rings.Length == 86 && rings.All(x => ReadTipNumber(x, "battleForce") > 0 &&
              ((Dictionary<string, object?>)x.Tip!)["plusMap"] is List<object?> { Count: > 0 }),
            "all 86 rings have reference battle force and attributes");
        var baseForce = player.GetBattleForceTotals();
        var baseAttributes = player.GetEquippedAttributeTotals();
        var ring = old with { Pid = "777124", Slot = 21, Subtype = 103, SubType = 103, Sid = 1200, Resource = "ring54_indie" };
        player.Storages[2][ring.Slot] = ring;
        var upgraded = ring with { Pid = "777125", Slot = 22, Sid = 1607 };
        player.Storages[2][upgraded.Slot] = upgraded;
        check(player.EquipInventoryItem(ring.Pid, 2), "base ring equips");
        var withRing = player.GetBattleForceTotals();
        check(withRing.EquipmentBattle == baseForce.EquipmentBattle + 28 &&
              withRing.EquipmentVenture == baseForce.EquipmentVenture + 14 && withRing.WeaponBattle == baseForce.WeaponBattle,
            "ring force counts as equipment force independently of weapons");
        check(player.EquipInventoryItem(upgraded.Pid, 2), "upgraded ring equips");
        var upgradedForce = player.GetBattleForceTotals();
        var attributes = player.GetEquippedAttributeTotals();
        var (armor, arp) = player.GetCombatAttributes();
        check(upgradedForce.EquipmentBattle == baseForce.EquipmentBattle + 40 &&
              upgradedForce.EquipmentVenture == baseForce.EquipmentVenture + 20 &&
              armor == baseAttributes.GetValueOrDefault("armor") + 35 && arp == baseAttributes.GetValueOrDefault("arp") + 16 &&
              attributes["recoveryCapacity"] == baseAttributes.GetValueOrDefault("recoveryCapacity") + 17,
            "ring II uses its own power and attributes despite sharing the original model");
        check(player.UnequipInventoryItem(2) && player.GetBattleForceTotals() == baseForce,
            "unequipping the ring restores previous force totals");
    }

    private static int ReadTipNumber(ShopItemDatabase.ShopItem item, string field) =>
        item.Tip is Dictionary<string, object?> detail && detail.TryGetValue(field, out var value)
            ? Convert.ToInt32(value)
            : 0;
}
