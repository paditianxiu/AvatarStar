using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Text.Json;
using AvatarStar.Server;
using AvatarStar.Server.Game;
using AvatarStar.Server.Game.Config;
using AvatarStar.Server.Game.Resources;
using AvatarStar.Server.Utilities;

internal static class GemBattleTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    internal static async Task Run(SysAvatarPayloadConfig config, Action<bool, string> check)
    {
        var store = new PlayerStore();
        var player = store.CreateCharacter(77, "Gem loadout", 0, config);
        var opponent = store.CreateCharacter(78, "Gem opponent", 0, config);
        player.Character = player.Character with { Level = 30, MaxHealth = 2000 };
        var manager = new PracticeRoomManager();
        using var lobby = await InventoryActionsTests.LobbySocket.Connect(store, manager, player.Character.Id, 77);
        const int yellow = 58;
        const string yellowResource = "gem_yellow02";
        var gold = player.Gp = 9999;
        var card = player.GetEquippedAvatarItem()!;
        var baseArmor = player.GetCombatAttributes().Armor;
        var baseMaxHealth = player.GetBattleMaxHealth();

        var recipe = await lobby.Rpc("get_item_synthesis_info", ("sid", yellow.ToString()));
        check(recipe.Contains("count=5") && recipe.Contains("price=10000") && recipe.Contains("rate=1.0"),
            "the client fetches a recipe of five stones and ten thousand gold");
        var missing = await Synthesize(yellow);
        check(missing.Contains("successFlag=\"false\"") && player.Gp == gold,
            "a missing-material synthesis preserves gold");
        Grant(0, 1999999658, yellowResource, 3);
        Grant(302, yellow, yellowResource, 2);
        var legacy = player.Storages[3].Single(entry => entry.Value.Sid == 1999999658);
        player.Storages[3][legacy.Key] = legacy.Value with { IsBind = "Y" };
        var amount = await lobby.Rpc("player_item_count", ("t", "3"), ("st", "302"), ("category", "1"), ("sid", yellow.ToString()));
        check(amount.Contains("count = 5"), "the UI count includes the two saved stone stacks that share a canonical resource");
        var tooExpensive = await Synthesize(yellow);
        check(tooExpensive.Contains("successFlag=\"false\"") && player.Gp == gold && player.CountStorageItems(3, yellow, 0, 0) == 5,
            "a missing-gold synthesis preserves both stone stacks");

        player.Gp = 50000;
        var success = await Synthesize(yellow);
        var armor = player.Storages[3].Values.Single(item => item.Sid == 62);
        check(success.Contains("successFlag=\"true\"") && success.Contains("resource=\"gem_yellow03\"") &&
              armor is { Grade: 3, Quantity: 1, IsBind: "Y" } && player.Gp == 40000 &&
              player.CountStorageItems(3, yellow, 0, 0) == 0,
            "synthesis consumes five stones across stacks and produces a bound same-color upgrade");
        Grant(302, 88, "gem_blue04", 5);
        success = await Synthesize(88);
        var blue = player.Storages[3].Values.Single(item => item.Resource.StartsWith("gem_blue05_", StringComparison.Ordinal));
        check(success.Contains("successFlag=\"true\"") && success.Contains(blue.Resource) && blue.Grade == 5 && player.Gp == 30000,
            "fourth-tier synthesis produces a fifth-tier variant of the same color");
        var top = await Synthesize(blue.Sid);
        check(top.Contains("msgbox_common_num_1342") && player.Gp == 30000 &&
              player.FindInventoryItemByPid(blue.Pid)?.Quantity == 1,
            "fifth-tier gems cannot be synthesized a second time");
        Grant(302, 56, "gem_01", 5);
        var raw = await Synthesize(56);
        check(raw.Contains("successFlag=\"true\"") && raw.Contains("grade=2") &&
              player.CountStorageItems(3, 56, 0, 0) == 0 && player.Gp == 20000,
            "raw stones synthesize into a second-tier colored stone");

        // Equip the synthesized gem and all three other attribute types through the same card RPC.
        Grant(302, 61, "gem_red03", 1);
        Grant(302, 63, "gem_green03", 1);
        Grant(302, 64, "gem_blue03", 1);
        Grant(301, 0, SocketGemCatalog.DrillResource, 2);
        check(await lobby.Rpc("avatar_slot_create", ("aid", card.Pid), ("slotNum", "1")) == "isSuccess=\"Y\"" &&
              await lobby.Rpc("avatar_slot_create", ("aid", card.Pid), ("slotNum", "3")) == "isSuccess=\"Y\"",
            "the avatar has four enabled sockets before equipping the four attributes");
        var red = player.Storages[3].Values.Single(item => item.Sid == 61);
        var green = player.Storages[3].Values.Single(item => item.Sid == 63);
        var cure = player.Storages[3].Values.Single(item => item.Sid == 64);
        var placement = await lobby.Rpc("medal_enchase", ("aid", card.Pid), ("pos", $"0,{armor.Pid};1,{red.Pid};2,{green.Pid};3,{cure.Pid};"));
        var snapshot = JsonSerializer.Deserialize<PlayerStateSnapshot>(JsonSerializer.Serialize(player.ToSnapshot()))!;
        var reloaded = PlayerStore.PlayerState.FromSnapshot(snapshot);
        var expectedMax = baseMaxHealth + 108;
        check(placement == "error=nil" && reloaded.GetCombatAttributes().Armor == baseArmor + 30 &&
              reloaded.GetBattleMaxHealth() == expectedMax && reloaded.GetEquippedAvatarItem()?.SocketedGems?.Count == 4,
            "synthesized and other socketed gems survive the persistent snapshot with their attributes");

        const string cardiac = "leechdom_cardiac";
        Grant(100, 20722, cardiac, 1);
        var dose = player.Storages[3].Values.Single(item => item.Sid == 20722);
        check(player.TrySetHotKeySlot(7, dose.Pid), "a healing dose is equipped for the battle gem check");
        var room = manager.CreateOrReplaceRoom(new(player.Character.Id, player.Character.Name, "gem battle", "LEVEL01", false,
            "", 1, 1, 16, 3, true, false, 0, false, 0, 30, 0, 0, 0, 0));
        room.RoomState = 2;
        room.TryUpsertMember(new(opponent.Character.Id, opponent.Character.Name, 30, 0, 0, 0, 0), out var enemyMember);
        enemyMember.SlotIndex = 9;
        var sent = new ConcurrentQueue<byte[]>();
        uint decode = 0;
        var source = new PracticeRoomChannelProtocol(manager, store, packet =>
        {
            var frame = packet.ToArray();
            XorNetworkCodec.DecodeInPlace(frame, ref decode);
            sent.Enqueue(frame);
            return Task.CompletedTask;
        }, IPAddress.Loopback, "gem-battle");
        var enemy = new PracticeRoomChannelProtocol(manager, store, _ => Task.CompletedTask, IPAddress.Loopback, "gem-enemy");
        var uid = manager.RegisterGameChannel(room.RoomId, source, player.Character.Id, player.Character.Name);
        var enemyUid = manager.RegisterGameChannel(room.RoomId, enemy, opponent.Character.Id, opponent.Character.Name);
        typeof(PracticeRoomChannelProtocol).GetField("_currentGameRoom", Private)!.SetValue(source, room);
        typeof(PracticeRoomChannelProtocol).GetField("_localGameUid", Private)!.SetValue(source, uid);
        try
        {
            manager.ConfigureBattlePlayer(room.RoomId, uid, 0, player);
            manager.ConfigureBattlePlayer(room.RoomId, enemyUid, 1, opponent);
            check(manager.TryGetGamePlayerHealth(room.RoomId, uid, out var health, out var max) &&
                  health == expectedMax && max == expectedMax,
                "stamina is included in the actual first-spawn health and cap");
            var penetration = opponent.GetCombatAttributes().ArmorPenetration;
            var expectedDamage = PlayerStore.ApplyArmorToDamage(1600, baseArmor + 30, penetration);
            var hit = await manager.BroadcastGameDamageAsync(room.RoomId, enemy, enemyUid, 1600, clientTargetUid: uid);
            check(hit.Applied && hit.Damage == expectedDamage && hit.VictimHealth == expectedMax - expectedDamage &&
                  expectedDamage < PlayerStore.ApplyArmorToDamage(1600, baseArmor, penetration),
                "the synthesized armor gem mitigates an actual enemy hit exactly once");

            sent.Clear(); // Inspect healing frames separately from the preceding damage broadcast.
            await (Task)typeof(PracticeRoomChannelProtocol).GetMethod("HandlePacket136GameSkillActivateAsync", Private)!
                .Invoke(source, [new PacketReader(new byte[] { 7 })])!;
            var afterHealing = expectedMax - expectedDamage + 848;
            check(HasVitals(afterHealing), "30 healing points scale the actual 800-point medicine to 848 with the correct cap in frame 158");
            var deadline = Environment.TickCount64 + 7000;
            while (!HasVitals(afterHealing + 33) && Environment.TickCount64 < deadline) await Task.Delay(50);
            check(HasVitals(afterHealing + 33) && sent.All(frame => BitConverter.ToInt16(frame) != 184),
                "30 recovery points restore 33 HP in the battle tick without a hit reaction");
        }
        finally
        {
            manager.UnregisterGameChannel(room.RoomId, enemy, out _);
            manager.UnregisterGameChannel(room.RoomId, source, out _);
        }

        bool HasVitals(int health) => sent.Any(frame => frame.Length == 16 && BitConverter.ToInt16(frame) == 158 &&
            frame[2] == uid && BitConverter.ToInt32(frame, 4) == expectedMax && BitConverter.ToInt32(frame, 8) == health);
        Task<string> Synthesize(int sid) => lobby.Rpc("item_synthesize", ("sid", sid.ToString()));
        void Grant(int subtype, int sid, string resource, int count)
        {
            if (!player.TryGrantInventoryItem(3, subtype, 1, sid, resource, count, 1, count))
                throw new InvalidOperationException($"Unable to grant {resource} for the gem test.");
        }
    }
}
