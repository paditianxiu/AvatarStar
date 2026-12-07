using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using AvatarStar.Server;
using AvatarStar.Server.Game;
using AvatarStar.Server.Game.Config;
using AvatarStar.Server.Game.Resources;

internal static class WarDragonWeaponTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    internal static async Task Run(SysAvatarPayloadConfig config, Action<bool, string> check)
    {
        var store = new PlayerStore();
        var manager = new PracticeRoomManager();
        var player = store.CreateCharacter(81, "War Dragon test", 0, config);
        var target = store.CreateCharacter(82, "War Dragon target", 0, config);
        target.Character = target.Character with { MaxHealth = 4000 };
        using var lobby = await InventoryActionsTests.LobbySocket.Connect(store, manager, player.Character.Id, 81);

        int[] baseSids = [20019, 20276, 20329, 20466, 20500, 20093, 20134, 20170, 20237, 20528, 20365, 20433, 20399];
        for (var index = 0; index < baseSids.Length; index++)
        {
            var secondSid = index < 10 ? 811 + index : 1153 + index - 10;
            int[] sids = [baseSids[index], secondSid, 1308 + index, 8101 + index, 8201 + index];
            var basis = ShopItemDatabase.GetShopItem(sids[0])!;
            var search = await lobby.Rpc("shop_item_list", ("t", "2"), ("st", basis.Subtype.ToString()), ("q", basis.Display));
            var matches = Regex.Matches(search, @"\bsid\s*=\s*(\d+)").Select(match => int.Parse(match.Groups[1].Value));
            check(matches.Order().SequenceEqual(sids.Order()), $"all five {basis.Resource} generations are searchable in their weapon category");
            string[] suffixes = ["", " II", " III", "Ⅳ", "Ⅴ"];
            for (var generation = 0; generation < sids.Length; generation++)
            {
                var item = ShopItemDatabase.MatchWeapon(sids[generation], basis.Resource, basis.Subtype);
                check(item is { BindType: 2, Grade: 5, Level: 10 } && item.Sid == sids[generation] &&
                      item.Display == basis.Display + suffixes[generation] && item.Description.StartsWith("战龙套装") &&
                      ShopItemProvider.CanPurchaseItem(item.Sid), $"{basis.Resource} generation {generation + 1} has an independent shop definition");
            }
            check(ShopItemDatabase.MatchWeapon(0, basis.Resource, basis.Subtype)?.Sid == basis.Sid,
                $"the resource-only {basis.Resource} lookup stays on the first generation");
        }
        var normalized = await lobby.Rpc("shop_item_list", ("t", "2"), ("q", "翔龙之辉V"));
        check(normalized.Contains("翔龙之辉Ⅴ") && normalized.Contains("total = 1"), "ASCII V finds the reference Roman numeral");

        var withoutSpace = await lobby.Rpc("shop_item_list", ("t", "2"), ("q", "翔龙之辉II"));
        check(withoutSpace.Contains("翔龙之辉 II") && withoutSpace.Contains("total = 2"), "a search without a space matches II and III");

        player.Gp = 18000;
        var original = await Buy(20019);
        var fifth = await Buy(8201);
        var secondGrenade = await Buy(820);
        var thirdGrenade = await Buy(1317);
        check(player.Gp == 0 && original.Pid != fifth.Pid && secondGrenade.Pid != thirdGrenade.Pid,
            "war dragon purchases charge the offer and preserve separate instance IDs for shared assets");
        var storage = await lobby.Rpc("storage_storage_list", ("t", "2"), ("p", "1"));
        check(storage.Contains(original.Display) && storage.Contains(fifth.Display) && storage.Contains(thirdGrenade.Display),
            "equipment storage shows the purchased generations");
        var shopTip = await lobby.Rpc("tip_sys_item", ("sid", "8201"));
        var ownedTip = await lobby.Rpc("tip_player_item", ("pid", fifth.Pid));
        foreach (var tip in new[] { shopTip, ownedTip })
            check(tip.Contains("翔龙之辉Ⅴ") && Regex.IsMatch(tip, @"(?m)^output = \{\s*407\s*[,}]") && tip.Contains("battleForce = 519") &&
                  tip.Contains("bindType = 2") && tip.Contains("+2护甲"), $"shop and owned fifth-generation tooltips show the reference values: {tip}");
        var armor = player.GetCombatAttributes().Armor;
        await Equip(1, original);
        var before = player.GetBattleForceTotals();
        check(player.GetCombatAttributes().Armor == armor, "first generation adds no unlisted armor");
        await Equip(1, fifth);
        var after = player.GetBattleForceTotals();
        check(player.GetCombatAttributes().Armor == armor + 2 && after.WeaponBattle - before.WeaponBattle == 153 &&
              after.WeaponVenture - before.WeaponVenture == 99,
            "the fifth generation applies its own armor, battle force and venture force when equipped");
        await Equip(2, original);
        await Equip(3, thirdGrenade);
        var hotbar = await lobby.Rpc("slot_get");
        check(hotbar.Contains("翔龙之辉Ⅴ") && hotbar.Contains("灭世龙珠 III"), "the hotbar returns both purchased display names");

        var snapshot = JsonSerializer.Deserialize<PlayerStateSnapshot>(JsonSerializer.Serialize(player.ToSnapshot()))!;
        var restored = PlayerStore.PlayerState.FromSnapshot(snapshot).GetGameLoadoutItems();
        var restoredGrenade = restored.Single(item => item.Slot == 3);
        check(restored.Single(item => item.Slot == 1).Sid == fifth.Sid && restored.Single(item => item.Slot == 2).Sid == original.Sid &&
              restoredGrenade.Sid == 1317 && PracticeRoomChannelProtocol.ResolveGameWeaponDamage(restoredGrenade) == 891 &&
              PracticeRoomChannelProtocol.ResolveExplosionRadius(restoredGrenade, BlastKind.Grenade) == 7 &&
              Math.Abs(PracticeRoomChannelProtocol.ResolveGameWeaponRuntimeStats(restoredGrenade).ExplodeTime - .8f) < .001f,
            "the saved loadout retains each generation, including the grenade's damage, radius and fuse");
        snapshot.HotKeySlots[1] = snapshot.HotKeySlots[1] with { ItemId = "99999999" };
        var recovered = PlayerStore.PlayerState.FromSnapshot(snapshot).GetGameLoadoutItems().Single(item => item.Slot == 1);
        check(recovered.Sid == fifth.Sid && recovered.DisplayName == fifth.Display,
            "a legacy hotkey with a missing instance key falls back to its own SKU before using the shared asset");

        var room = manager.CreateOrReplaceRoom(new(player.Character.Id, player.Character.Name, "war dragon", "LEVEL01", false,
            "", 1, 1, 16, 3, true, false, 0, false, 0, 30, 0, 0, 0, 0));
        room.RoomState = 2;
        room.TryUpsertMember(new(target.Character.Id, target.Character.Name, 30, 0, 0, 0, 0), out var targetMember);
        targetMember.SlotIndex = 9;
        var (source, _) = Join(player, 0);
        var (enemy, enemyUid) = Join(target, 1);
        try
        {
            using var loadout = new PacketWriter();
            typeof(PracticeRoomChannelProtocol).GetMethod("WriteGameLoadoutItem", Private)!
                .Invoke(source, [loadout, restored[0]]);
            var reader = new PacketReader(loadout.ToBuffer());
            reader.ReadByte();
            reader.ReadByte();
            reader.ReadLong();
            check(reader.ReadString() == "smg_21" && reader.ReadByte() == 5 && reader.ReadString() == "翔龙之辉Ⅴ",
                "the battle client receives the shared asset and the selected generation's name");

            foreach (var (slot, damage) in new (byte, int)[] { (1, 407), (2, 334) })
            {
                manager.TryGetGamePlayerHealth(room.RoomId, enemyUid, out var oldHealth, out _);
                using var shot = new PacketWriter();
                shot.WriteByte(0);
                for (var i = 0; i < 5; i++) shot.WriteShort(0);
                shot.WriteByte(slot);
                shot.WriteFloat(1);
                shot.WriteFloat(0);
                shot.WriteFloat(0);
                shot.WriteByte(enemyUid);
                await (Task)typeof(PracticeRoomChannelProtocol).GetMethod("HandlePacket106GameActionPoseAsync", Private)!
                    .Invoke(source, [new PacketReader(shot.ToBuffer())])!;
                var targetArmor = target.GetCombatAttributes().Armor;
                var penetration = player.GetCombatAttributes().ArmorPenetration;
                check(manager.TryGetGamePlayerHealth(room.RoomId, enemyUid, out var newHealth, out _) &&
                      (oldHealth - newHealth == PlayerStore.ApplyArmorToDamage(damage, targetArmor, penetration) ||
                       oldHealth - newHealth == PlayerStore.ApplyArmorToDamage(damage * 2, targetArmor, penetration)),
                    $"a shot from slot {slot} uses its own war dragon damage in the room");
            }
        }
        finally
        {
            manager.UnregisterGameChannel(room.RoomId, source, out _);
            manager.UnregisterGameChannel(room.RoomId, enemy, out _);
        }

        async Task<InventoryItem> Buy(int sid)
        {
            var item = ShopItemDatabase.GetShopItem(sid)!;
            var reply = await lobby.RpcInMemory("shop_buy", ("buy", $"2,{item.Subtype},{sid},{item.Prices[0].PriceId}"));
            check(reply.StartsWith("ok = 1"), $"the shop accepts the reference offer for {item.Display}");
            return player.Storages[2].Values.Single(owned => owned.Sid == sid);
        }
        async Task Equip(int slot, InventoryItem item)
        {
            var reply = await lobby.RpcInMemory("slot_equip", ("slot", slot.ToString()), ("id", item.Pid));
            check(reply.StartsWith("ok = 1"), $"the weapon slot accepts {item.Display}");
        }
        (PracticeRoomChannelProtocol, byte) Join(PlayerStore.PlayerState state, byte team)
        {
            var channel = new PracticeRoomChannelProtocol(manager, store, _ => Task.CompletedTask, IPAddress.Loopback, "war-dragon-test");
            var uid = manager.RegisterGameChannel(room.RoomId, channel, state.Character.Id, state.Character.Name);
            typeof(PracticeRoomChannelProtocol).GetField("_currentGameRoom", Private)!.SetValue(channel, room);
            typeof(PracticeRoomChannelProtocol).GetField("_currentCharacterId", Private)!.SetValue(channel, (long)state.Character.Id);
            typeof(PracticeRoomChannelProtocol).GetField("_localGameUid", Private)!.SetValue(channel, uid);
            manager.ConfigureBattlePlayer(room.RoomId, uid, team, state);
            return (channel, uid);
        }
    }
}
