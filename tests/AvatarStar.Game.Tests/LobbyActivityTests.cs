using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Text;
using AvatarStar.Server.Utilities;
using AvatarStar.Server;
using AvatarStar.Server.Game;
using AvatarStar.Server.Game.Config;
using AvatarStar.Server.Game.Resources;

internal static class LobbyActivityTests
{
    internal static async Task Run(SysAvatarPayloadConfig config, Action<bool, string> check)
    {
        var manager = new PracticeRoomManager();
        var store = new PlayerStore();
        var first = store.CreateCharacter(1, "First", 0, config);
        var second = store.CreateCharacter(2, "Second", 0, config);
        using var socket = await InventoryActionsTests.LobbySocket.Connect(store, manager, first.Character.Id, 0);
        Task<string> Rpc(string name, params (string, string)[] args) => socket.RpcInMemory(name, args);
        var now = new DateTimeOffset(2026, 12, 9, 1, 0, 0, TimeSpan.Zero);
        var catalog = await Rpc("sys_quest_list", ("t", "1"));
        check(catalog.Contains("新兵上阵") && catalog.Contains("宝石合成"), "native mission list contains captured tasks");
        check((await Rpc("sys_quest_accept", ("qid", "1017"))).Contains("ok=1"), "accept captured mission");
        check((await Rpc("player_quest_list")).Contains("state=1"), "accepted quest appears in journal");
        check((await Rpc("player_quest_info", ("id", "1017"))).Contains("isAccepted=\"Y\""), "accepted quest detail reads captured fields");
        check((await Rpc("player_quest_deliver", ("qid", "1017"))).Contains("ok=0"), "unfinished quest cannot be delivered");
        await Rpc("player_quest_accompish_client", ("questId", "1017"));
        check(first.GetLobbyQuests()["1017"] == 1, "server-tracked mission cannot be completed by a client acknowledgment");
        first.CompleteLobbyQuest("1017");
        var gold = first.Gp;
        var reward = await Rpc("player_quest_deliver", ("qid", "1017"));
        check(reward.Contains("reward=") && first.Gp == gold + 1000, "quest reward gives the captured currency and items");
        check((await Rpc("player_quest_deliver", ("qid", "1017"))).Contains("ok=0") &&
            PlayerStore.PlayerState.FromSnapshot(first.ToSnapshot()).GetLobbyQuests()["1017"] == 4,
            "reward cannot be claimed twice or reset by reloading");
        var normalVenture = await Rpc("player_venture_info", ("mid", "10001"));
        check((await Rpc("player_venture_detail")).Contains("itemId=\"637\"") &&
            normalVenture.StartsWith("ok=1 ") && normalVenture.Contains("level=10 minCount=1 maxCount=4 venturePower=0 fitnessConsumer=20") &&
            (await Rpc("player_venture_info", ("mid", "20001"))).Contains("venturePower=0"), "venture RPCs expose captured normal-map requirements and a separate elite entry");
        check((await Rpc("player_venture_info", ("mid", "999999"))).Contains("ok=0"), "unknown expedition map is rejected");
        check(PlayerStore.PlayerState.TryPayVentureFitness([second], 90) &&
            !PlayerStore.PlayerState.TryPayVentureFitness([first, second], 20) && first.VentureFitness == 100 && second.VentureFitness == 10,
            "insufficient member fitness refunds the rest of the party");
        check(first.TryPurchaseToInventory(ShopItemDatabase.GetShopItem(637)!, 1), "fixture receives a real venture ticket");
        var full = await Rpc("use_venture_property");
        check(full.Contains("ok=0") && first.GetStorageResourceCount(3, PlayerStore.PlayerState.VentureTicket) == 1,
            "full fitness does not consume a ticket");
        check(PlayerStore.PlayerState.TryPayVentureFitness([first], 30), "venture start charges the participant");
        var refill = await Rpc("use_venture_property");
        check(refill.Contains("fitnessValue=90") && refill.Contains("ownNum=0") &&
            PlayerStore.PlayerState.FromSnapshot(first.ToSnapshot()).VentureFitness == 90, "one ticket restores 20 and persists");
        check((await Rpc("get_room_player_info", ("playerIds", $"{first.Character.Id},{second.Character.Id},999999,")))
            .Contains("fitness=10"), "expedition party panel uses each player's own fitness");

        check(await Rpc("park_enter") == "gameType=15" && (await Rpc("park_list")).Contains("inPark=false"), "park RPC opens the native map without starting the timer prematurely");
        var nativeLobby = typeof(GameClient).GetMethod("HandleConnected", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)nativeLobby.Invoke(socket.Client, [new PacketReader(new byte[] { 4, 15, 0 })])!;
        var response = await socket.Read();
        check(response.ReadByte() == 54 && response.ReadInt() == 0, "park entry returns a native room-created packet");
        var parkUid = response.ReadInt();
        check(manager.TryGetByRoomUid(parkUid, out var park) && park.LevelId == LobbyLevelCatalog.ParkLevelId && park.GameType == 15 && park.AutoStartOnHostJoin,
            "park room uses the original map and kickoff flow");
        var parkFrames = new ConcurrentQueue<byte[]>();
        var parkChannel = await JoinRoom(park!, first, parkFrames);
        var parkEntered = await WaitForMap(parkFrames, "LEVEL52");
        check(park.RoomState == 2 && parkEntered && first.GetParkStatus(DateTimeOffset.UtcNow).InPark,
            "native park channel auto-starts, loads LEVEL52, and starts the visit clock");
        var parkSpawn = manager.GetBattleRoomSpawn(park.RoomId, first.Character.Id);
        check(parkSpawn is { XRaw: 0, ZRaw: 0, YRaw: >= 1500 and <= 1540 },
            "park spawn sits on the walkable central platform of LEVEL52");
        check(parkFrames.Any(frame => frame is [100, 0, 0, 0, 0, 0, 5]) && parkFrames.Any(frame =>
            frame.Length == 19 && BitConverter.ToUInt16(frame) == 102 && frame[13] == 15 &&
            BitConverter.ToSingle(frame.AsSpan(15)) == 0.05f), "park uses the captured enter code and map payload");
        await (Task)typeof(PracticeRoomChannelProtocol).GetMethod("HandleDecodedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(parkChannel, [new PacketReader(new byte[] { 4, 0 })])!;
        check(!first.GetParkStatus(DateTimeOffset.UtcNow).InPark, "exiting through the channel stops the park visit");
        var connection = new object();
        first.SetParkPresence(connection, true, now);
        check(!first.TryClaimParkReward(now.AddMinutes(29)) && first.GetParkStatus(now.AddMinutes(29)).Minutes == 29,
            "park reward waits for actual time inside");
        first.SetParkPresence(connection, false, now.AddMinutes(30));
        var parked = first.GetParkStatus(now.AddHours(1));
        check(parked is { Minutes: 30, InPark: false } && first.TryClaimParkReward(now.AddHours(1)) &&
            !first.TryClaimParkReward(now.AddHours(2)), "park reward pays once after leaving the park");
        check(first.GetParkStatus(now.AddDays(1)) is { Minutes: 0, Claimed: false }, "park resets the next day");

        check((await Rpc("battlefield_queue_join", ("mode", "0"))).Contains("ok=1"), "quick match RPC enqueues a character");
        check(manager.PollBattlefieldQueue(first.Character.Id, DateTimeOffset.UtcNow, config) is { RoomUid: 0, Queued: true }, "queue waits before the solo fallback");
        await Rpc("battlefield_queue_cancel");
        check(!manager.PollBattlefieldQueue(first.Character.Id, now, config).Queued, "cancel removes the queue entry");
        check(manager.JoinBattlefieldQueue(first.Character, 0, now) && manager.JoinBattlefieldQueue(second.Character, 4, now),
            "compatible players can queue together");
        var a = manager.PollBattlefieldQueue(first.Character.Id, now.AddSeconds(1), config);
        var b = manager.PollBattlefieldQueue(second.Character.Id, now.AddSeconds(1), config);
        check(a.RoomUid > 0 && a.RoomUid == b.RoomUid && manager.TryGetByRoomUid(a.RoomUid, out var match) &&
            match.IsBattlefieldMatch && match.Members.Single(m => m.CharacterId == second.Character.Id).SlotIndex == 9 &&
            !manager.TryAuthorizeBattlefieldRoom(match, 999), "compatible players receive a private shared room on opposing teams");
        if (!manager.TryGetByRoomUid(a.RoomUid, out var pairRoom)) throw new InvalidOperationException("Match room missing");
        var firstFrames = new ConcurrentQueue<byte[]>();
        var secondFrames = new ConcurrentQueue<byte[]>();
        var firstChannel = await JoinRoom(pairRoom, first, firstFrames);
        check(pairRoom.RoomState == 1, "match waits for the reserved opponent");
        var secondChannel = await JoinRoom(pairRoom, second, secondFrames);
        check(pairRoom.RoomState == 2, "joining the reserved opponent auto-starts the battlefield");
        await LeaveRoom(secondChannel);
        await LeaveRoom(firstChannel);
        manager.JoinBattlefieldQueue(first.Character, 0, now);
        var solo = manager.PollBattlefieldQueue(first.Character.Id, now.AddSeconds(6), config);
        check(solo.RoomUid > 0 && manager.TryGetByRoomUid(solo.RoomUid, out var soloRoom) &&
            soloRoom.Members.Any(member => manager.GetBotPlayer(member.CharacterId) is not null), "solo queue fills the opponent slot after five seconds");
        manager.CancelBattlefieldQueue(first.Character.Id);

        var venture = manager.CreateOrReplaceRoom(new(first.Character.Id, first.Character.Name, "venture", "LEVEL10001",
            false, "", 20001, 9, 4, 0, false, false, 0, false, 0, first.Character.Level, first.Character.Occupation, 0, 0, 0));
        var ventureFrames = new ConcurrentQueue<byte[]>();
        var ventureChannel = await JoinRoom(venture, first, ventureFrames);
        await manager.StartVentureFromLobbyAsync(venture.RoomUid, second.Character.Id);
        check(first.VentureFitness == 90 && venture.RoomState == 1, "non-host cannot start the expedition");
        await manager.StartVentureFromLobbyAsync(venture.RoomUid, first.Character.Id);
        await manager.StartVentureFromLobbyAsync(venture.RoomUid, first.Character.Id);
        check(first.VentureFitness == 70 && venture.RoomState == 2 && await WaitForMap(ventureFrames, "LEVEL10001"),
            "lobby start routes to the channel and deducts one expedition entry");
        await LeaveRoom(ventureChannel);

        async Task<PracticeRoomChannelProtocol> JoinRoom(PracticeRoomManager.PracticeRoomSession room,
            PlayerStore.PlayerState player, ConcurrentQueue<byte[]> frames)
        {
            // This test enters after the seed exchange, with the protocol’s default zero state.
            uint decode = 0;
            var channel = new PracticeRoomChannelProtocol(manager, store, payload =>
            {
                var data = payload.ToArray();
                XorNetworkCodec.DecodeInPlace(data, ref decode);
                frames.Enqueue(data);
                return Task.CompletedTask;
            }, IPAddress.Loopback, "lobby-activities-test");
            manager.RegisterPendingChannelJoin(room.ChannelToken, IPAddress.Loopback,
                new(player.Character.Id, player.Character.Name, player.Character.Level, player.Character.Occupation, 0, 0, 0));
            using var request = new PacketWriter();
            request.WriteInt(room.RoomId);
            request.WriteString(string.Empty);
            request.WriteInt(room.ChannelToken);
            await (Task)typeof(PracticeRoomChannelProtocol).GetMethod("HandlePacket2RoomEnterAsync",
                BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(channel, [new PacketReader(request.ToBuffer().ToArray())])!;
            return channel;
        }

        static Task LeaveRoom(PracticeRoomChannelProtocol channel) => (Task)typeof(PracticeRoomChannelProtocol)
            .GetMethod("CleanupRoomStateAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(channel, [false, "lobby-activities-test"])!;

        static async Task<bool> WaitForMap(ConcurrentQueue<byte[]> frames, string level)
        {
            var deadline = DateTimeOffset.UtcNow.AddSeconds(4);
            while (DateTimeOffset.UtcNow < deadline)
            {
                if (frames.Any(frame => frame.Length > 2 && BitConverter.ToUInt16(frame) == 102 &&
                    Encoding.UTF8.GetString(frame).Contains(level, StringComparison.Ordinal))) return true;
                await Task.Delay(20);
            }
            return false;
        }
    }
}
