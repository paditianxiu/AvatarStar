using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using AvatarStar.Server.Game;
using AvatarStar.Server.Game.Config;
using AvatarStar.Server.Game.Resources;
using AvatarStar.Server.Utilities;
using Luaon.Linq;

internal static class BossSkillTests
{
    internal static async Task Run(SysAvatarPayloadConfig config, Action<bool, string> check)
    {
        var store = new PlayerStore();
        var player = store.CreateCharacter(80, "Mastery test", 1, config);
        var manager = new PracticeRoomManager();
        using var lobby = await InventoryActionsTests.LobbySocket.Connect(store, manager, player.Character.Id, 80);
        var gallery = Table(Parse(await lobby.Rpc("boss_skill_list"))["skills"]);
        var expected = new[] { 36, 57, 92, 35 };
        check(gallery.Count == expected.Length && expected.Select((id, index) =>
        {
            var entry = Table(gallery[index + 1]);
            return Number(entry["skillId"]) == id && Number(entry["proficientLevel"]) == 4 && Text(entry["isActive"]) == "N";
        }).All(valid => valid), "boss gallery sends all four passives before any map is mastered");
        var list = Parse(await lobby.Rpc("skill_list"));
        check(Table(list["bossList"]).Count == 0, "boss ownership starts empty independently of the gallery");
        check((await lobby.RpcInMemory("boss_skill_activate", ("skillId", "35"))).Contains("error") && player.ActiveBossSkillId == 0,
            "locked boss skill cannot be activated");
        foreach (var (skillId, systemId) in new[] { (35, "103"), (36, "104"), (57, "137"), (92, "139") })
        {
            var tip = await lobby.Rpc("tip_sys_skill", ("sid", skillId.ToString()));
            var detail = Parse(Regex.Replace(tip, " (level|type|occupation|skills)=", "\n$1=", RegexOptions.CultureInvariant));
            check(Text(detail["sid"]) == systemId && Table(detail["skills"]).Count == 1,
                $"boss skill {skillId} opens its correct system tooltip");
        }
        check(Table(Parse(await lobby.Rpc("proficient_level_info"))["levelTmp"]).Count == 4,
            "mastery map picker contains the four boss maps");

        var iron = BossSkillCatalog.Maps[0];
        var barrier = BossSkillCatalog.Maps[^1];
        player.Gp = 1_000_000;
        var gold = player.Gp;
        Grant(BossSkillCatalog.CommonBookResource, 80);
        var panel = Parse(await lobby.Rpc("proficient_property", ("mid", "10001")));
        check(Number(Table(panel["playerProficient"])["proficientLevel"]) == 0 &&
              Number(Table(Table(Table(panel["sysProficient"])["material"])[3])["unit"]) == 8000,
            "mastery panel quotes the first upgrade price shown to the player");
        await lobby.RpcInMemory("player_level_proficient", ("state", "0"), ("mid", "10001"));
        check(player.Gp == gold && player.GetBossMastery(iron.MapId).Level == 0 &&
              player.GetStorageResourceCount(3, BossSkillCatalog.CommonBookResource) == 80,
            "missing map notes do not charge coins or consume the common book");

        Grant(iron.BookResource, 30);
        Grant(barrier.BookResource, 50);
        foreach (var map in new[] { iron, barrier })
        {
            for (var level = 0; level < BossSkillCatalog.MaxLevel; level++)
            {
                gold -= map.GetUpgradeCost(level);
                var reply = Parse(await lobby.RpcInMemory("player_level_proficient", ("state", "0"), ("mid", map.MapId.ToString())));
                var progress = Table(reply["proficient"]);
                check(Number(progress["proficientLevel"]) == Math.Min(level + 1, 4) &&
                    Number(progress["attack"]) == 500 * (level + 1) && player.Gp == gold,
                    $"boss mastery {map.MapId} level {level + 1} consumes the quoted cost and updates the panel");
            }
            await lobby.RpcInMemory("player_level_proficient", ("state", "0"), ("mid", map.MapId.ToString()));
            check(player.Gp == gold && player.GetStorageResourceCount(3, map.BookResource) == 0,
                "maxed mastery does not charge an additional upgrade");
        }
        var area = Parse(await lobby.Rpc("proficient_local_info"));
        check(Number(area["proficientLevel"]) == 5 && Table(area["bossList"]).Count == 2 &&
            player.GetStorageResourceCount(3, BossSkillCatalog.CommonBookResource) == 0,
            "mastery summary shows actual max level and lists every unlocked passive");
        var conversion = Parse(await lobby.RpcInMemory("player_level_proficient", ("state", "2"), ("mid", "10001")));
        check(Number(Table(conversion["proficient"])["defend"]) == 5000 && player.Gp == gold,
            "mastery conversion preserves the total points and does not charge");
        await lobby.RpcInMemory("boss_skill_activate", ("skillId", "92"));
        var active = Parse(await lobby.RpcInMemory("boss_skill_activate", ("skillId", "35")));
        list = Parse(await lobby.Rpc("skill_list"));
        check(Number(Table(Table(active["skills"])[1])["activate"]) == 1 &&
              Number(Table(Table(list["bossList"])[1])["activate"]) == 0 &&
              Number(Table(Table(list["bossList"])[2])["activate"]) == 1 &&
              Text(Table(Table(list["bossList"])[2])["isActive"]) == "N",
            "activating a new passive selects it exclusively without marking it as a castable skill");

        var snapshot = JsonSerializer.Deserialize<PlayerStateSnapshot>(JsonSerializer.Serialize(player.ToSnapshot()))!;
        var restored = PlayerStore.PlayerState.FromSnapshot(snapshot);
        check(restored.ActiveBossSkillId == iron.SkillId && restored.GetBossMastery(iron.MapId).Defend == 5000 &&
              restored.GetBossMastery(barrier.MapId).Level == 5 && restored.Gp == gold,
            "mastery and activated skill survive serialization and role reload");
        await CheckCombat(store, manager, restored, check);

        void Grant(string resource, int count)
        {
            if (!ShopItemDatabase.TryGetShopItemByResource(resource, out var item) || item.Prices?.Length == 0)
                throw new InvalidOperationException($"Mastery book missing from the shop: {resource}");
            if (!player.TryGrantInventoryItem(3, 104, 3, item.Sid, resource, count, 3, count))
                throw new InvalidOperationException($"Cannot grant mastery book: {resource}");
        }
    }

    private static async Task CheckCombat(PlayerStore store, PracticeRoomManager manager,
        PlayerStore.PlayerState player, Action<bool, string> check)
    {
        var room = manager.CreateOrReplaceRoom(new(player.Character.Id, "Boss-test", "test", "LEVEL01", false, "", 1, 1, 16, 3,
            true, false, 0, false, 0, 30, 1, 0, 0, 0));
        room.RoomState = 2;
        var packets = new List<byte[]>();
        var own = Channel(player.Character.Id, 0, 0, packets, out var uid);
        var enemy = Channel(player.Character.Id + 1, 1, 2, [], out var attacker);
        manager.ConfigureProfessionSkills(room.RoomId, uid, player);
        manager.TrySetGamePlayerHealth(room.RoomId, uid, 650, out _);
        var crossing = await manager.BroadcastGameDamageAsync(room.RoomId, enemy, attacker, 100, clientTargetUid: uid);
        var low = await manager.BroadcastGameDamageAsync(room.RoomId, enemy, attacker, 100, clientTargetUid: uid);
        check(crossing.Damage == 100 && low.Damage == 75 && packets.Any(f => f.Length == 10 && f[0] == 162 && f[8] == 0x35),
            "iron wall opens on crossing below 30% and then mitigates damage");
        var beforeHeal = packets.Count;
        await manager.HealGamePlayersAroundAsync(room.RoomId, uid, null, 300, 0, true, "test");
        var healFrames = packets.Skip(beforeHeal).ToArray();
        check(healFrames.Select(f => BitConverter.ToInt16(f)).SequenceEqual(new short[] { 158, 155 }) &&
            healFrames[0][2] == uid && BitConverter.ToInt32(healFrames[0], 8) == 775 &&
            healFrames[1].Length == 8 && healFrames[1][6] == 0x35,
            "area healing publishes health without a hit reaction and closes iron wall above the threshold");

        player.TryActivateBossSkill(92);
        manager.ConfigureProfessionSkills(room.RoomId, uid, player);
        manager.TrySetGamePlayerHealth(room.RoomId, uid, 650, out _);
        await manager.BroadcastGameDamageAsync(room.RoomId, enemy, attacker, 100, clientTargetUid: uid);
        var absorbed = await manager.BroadcastGameDamageAsync(room.RoomId, enemy, attacker, 150, clientTargetUid: uid);
        var burst = await manager.BroadcastGameDamageAsync(room.RoomId, enemy, attacker, 300, clientTargetUid: uid);
        manager.TryGetGamePlayerHealth(room.RoomId, attacker, out var enemyHealth, out _);
        check(absorbed.Damage == 0 && burst.Damage == 50 && enemyHealth == 1600 &&
            packets.Any(f => f.Length == 14 && f[0] == 162 && f[8] == 0x96),
            "energy barrier absorbs 400 damage and hits a nearby enemy for 400 on breaking");
        var allUnlocked = player.ToSnapshot();
        foreach (var map in BossSkillCatalog.Maps)
            allUnlocked.BossMastery[map.MapId] = new(5, 2500, 2500);
        player = PlayerStore.PlayerState.FromSnapshot(allUnlocked);
        player.TryActivateBossSkill(BossSkillCatalog.HellFire);
        manager.ConfigureProfessionSkills(room.RoomId, uid, player);
        await manager.HealGamePlayersAroundAsync(room.RoomId, uid, null, 450, 0, true, "test");
        manager.TrySetGamePlayerHealth(room.RoomId, uid, 650, out _);
        await manager.BroadcastGameDamageAsync(room.RoomId, enemy, attacker, 100, clientTargetUid: uid);
        var fire = await manager.BroadcastGameDamageAsync(room.RoomId, own, uid, 100, clientTargetUid: attacker);
        check(fire.Damage == 120 && packets.Any(f => f.Length == 10 && f[0] == 162 && f[8] == 0x37),
            "hellfire increases only the outgoing weapon hit and opens the fire effect");
        var bleedDeadline = DateTime.UtcNow.AddSeconds(4);
        var burnHealth = fire.VictimHealth;
        do
        {
            await Task.Delay(100);
            manager.TryGetGamePlayerHealth(room.RoomId, attacker, out burnHealth, out _);
        } while (burnHealth == fire.VictimHealth && DateTime.UtcNow < bleedDeadline);
        check(burnHealth == fire.VictimHealth - 100, "hellfire ticks 5% maximum health on a nearby enemy");

        await manager.HealGamePlayersAroundAsync(room.RoomId, uid, null, 300, 0, true, "test");
        player.TryActivateBossSkill(BossSkillCatalog.Bolt);
        manager.ConfigureProfessionSkills(room.RoomId, uid, player);
        manager.TrySetGamePlayerHealth(room.RoomId, uid, 650, out _);
        await manager.BroadcastGameDamageAsync(room.RoomId, enemy, attacker, 100, clientTargetUid: uid);
        await manager.HealGamePlayersAroundAsync(room.RoomId, uid, null, 100, 0, true, "test");
        manager.TryGetGamePlayerHealth(room.RoomId, uid, out var healedHealth, out _);
        check(healedHealth == 665 && packets.Any(f => f.Length == 10 && f[0] == 162 && f[8] == 0x60),
            "bolt boosts healing by 15% below 30% health and opens the lightning effect");

        manager.UnregisterGameChannel(room.RoomId, own, out _);
        manager.UnregisterGameChannel(room.RoomId, enemy, out _);

        PracticeRoomChannelProtocol Channel(long id, byte team, int x, List<byte[]> frames, out byte actor)
        {
            uint decode = 0;
            var channel = new PracticeRoomChannelProtocol(manager, store, packet =>
            {
                var bytes = packet.ToArray();
                XorNetworkCodec.DecodeInPlace(bytes, ref decode);
                frames.Add(bytes);
                return Task.CompletedTask;
            }, IPAddress.Loopback, "boss-test");
            actor = manager.RegisterGameChannel(room.RoomId, channel, id, "test");
            typeof(PracticeRoomChannelProtocol).GetField("_currentGameRoom", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(channel, room);
            typeof(PracticeRoomChannelProtocol).GetField("_localGameUid", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(channel, actor);
            manager.UpdateGamePlayerState(room.RoomId, actor, team, 2000);
            manager.UpdateGamePosition(room.RoomId, actor, new((short)(x * 256), 0, 0, 0, 0, 0, DateTimeOffset.UtcNow));
            return channel;
        }
    }

    private static LTable Parse(string payload) => (LTable)LToken.Parse("{" + payload.Replace('\n', ',') + "}");
    private static LTable Table(LToken token) => (LTable)token;
    private static long Number(LToken token) => Convert.ToInt64(((LValue)token).Value);
    private static string Text(LToken token) => (string)((LValue)token).Value!;
}
