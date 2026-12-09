using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using AvatarStar.Server;
using AvatarStar.Server.Game;
using AvatarStar.Server.Game.Config;
using AvatarStar.Server.Utilities;

internal static class PracticeRoomLifecycleTests
{
    internal static async Task Run(SysAvatarPayloadConfig config, Action<bool, string> check)
    {
        var manager = new PracticeRoomManager();
        using var host = await InventoryActionsTests.LobbySocket.Connect(new PlayerStore(), manager, 1, 1);
        using var viewer = await InventoryActionsTests.LobbySocket.Connect(new PlayerStore(), manager, 2, 2);
        const BindingFlags privateInstance = BindingFlags.NonPublic | BindingFlags.Instance;
        var state = typeof(GameClient).GetField("_state", privateInstance)!;
        var listReady = typeof(GameClient).GetField("_lobbyRoomListReady", privateInstance)!;
        foreach (var socket in new[] { host, viewer })
        {
            state.SetValue(socket.Client, Enum.Parse(state.FieldType, "Connected"));
            listReady.SetValue(socket.Client, true);
        }
        var room = manager.CreateOrReplaceRoom(new(1, "host", "practice", "", false, "", 0, 4, 16, 3,
            false, false, 0, false, 0, 20, 0, 0, 0, 0));

        async Task ExpectLists(string? name, byte occupants)
        {
            foreach (var socket in new[] { host, viewer })
            {
                var frame = await socket.Read();
                check(frame.ReadByte() == 51, "room mutations push native SC51 without requesting a refresh");
                check(frame.ReadInt() == (name is null ? 0 : room.RoomUid), "room list contains the current joinable rooms");
                if (name is null) continue;
                check(frame.ReadByte() == 1 && frame.ReadString() == name, "room list has the current waiting state and name");
                frame.ReadString();
                frame.ReadByte();
                frame.ReadString();
                frame.ReadByte();
                frame.ReadByte();
                check(frame.ReadByte() == occupants, "room list has the current member count");
            }
        }

        await ExpectLists("practice", 1);
        var update = new PracticeRoomManager.PracticeRoomUpdateRequest("renamed", false, "", 0, 4, 4, 3,
            false, false, false, 0, "", 0);
        check(!manager.TryUpdateRoomOptions(room.RoomId, 2, update, out _, out _), "only the host can edit room settings");
        check(manager.TryEnterRoom(room.RoomId, "", new(2, "guest", 20, 0, 0, 0, 0), out _, out _), "guest enters room");
        await ExpectLists("practice", 2);
        check(manager.TryLeaveRoom(room.RoomId, 2, out _, out _), "guest leaves room");
        await ExpectLists("practice", 1);
        check(manager.TryStartGame(room.RoomId, out _, out _), "ordinary random room starts");
        await ExpectLists(null, 0);
        var channel = new PracticeRoomChannelProtocol(manager, new PlayerStore(), _ => Task.CompletedTask, IPAddress.Loopback, "room-lifecycle");
        manager.RegisterGameChannel(room.RoomId, channel, 1, "host");
        check(!manager.TryUpdateRoomOptions(room.RoomId, 1, update, out _, out _), "settings stay locked during active game");
        check(manager.TryLeaveGame(room.RoomId, 1, channel, out _, out _) && room.RoomState == 1 && room.Members.All(m => !m.InGame),
            "last player leaving a game returns a bot-free room to waiting state");
        await ExpectLists("practice", 1);

        check(manager.TryUpdateRoomOptions(room.RoomId, 1, update with { MaxClientNum = 16 }, out _, out _) && room.LevelId == 0,
            "the sole host can edit settings and select random maps again after a match");
        await ExpectLists("renamed", 1);
        check(manager.FillRoomWithBots(room.RoomId, 1, config, out _) && room.LevelId == 0, "bots can be added before a random map is picked");
        await ExpectLists("renamed", 16);
        check(manager.TryUpdateRoomOptions(room.RoomId, 1, update, out _, out _) && room.Members.Count == 4 &&
            room.Members.All(m => (m.SlotIndex - 1) % 8 < 2), "resizing a bot-filled room frees AI slots instead of blocking the host");
        await ExpectLists("renamed", 4);
        check(manager.TryStartGame(room.RoomId, out _, out _) && AiNavigation.HasLevel(room.LevelId) &&
            manager.ListGamePlayers(room.RoomId).Count(p => p.CharacterId != 1 && p.LastPosition.HasValue) == 3, "random room resolves one map with usable bot navigation upon starting");
        await ExpectLists(null, 0);
        manager.RemoveRoom(room.RoomId);
        await ExpectLists(null, 0);

        var maps = LobbyLevelCatalog.Levels.Where(l => l.GameType != LobbyLevelCatalog.BossGameType).ToArray();
        check(maps.Length > 100 && maps.All(l => AiNavigation.HasLevel(l.Id)), "all offered non-expedition maps have matching navigation data");
        var nav = new AiNavigation([[8, 1, 3, 1], [2, 9, 1, 0], [0, 0, 0]], []);
        check(AiSteering.SelectSearchGoal(nav, 0, []) == 1 && nav.Path(0, 1).Count == 2,
            "AI chooses the reachable node closest to the XZ origin irrespective of elevation");
    }

    internal static async Task RunRestart(SysAvatarPayloadConfig config, Action<bool, string> check)
    {
        var manager = new PracticeRoomManager();
        var store = new PlayerStore();
        var room = manager.CreateOrReplaceRoom(new(1, "host", "restart", "LEVEL13", false, "", 14, 4, 16, 3,
            true, false, 0, false, 0, 20, 0, 0, 0, 0));
        const BindingFlags privateInstance = BindingFlags.NonPublic | BindingFlags.Instance;
        var protocol = typeof(PracticeRoomChannelProtocol);
        var handle = protocol.GetMethod("HandleDecodedAsync", privateInstance)!;
        var state = protocol.GetField("_state", privateInstance)!;
        var hostFrames = new ConcurrentQueue<byte[]>();
        var guestFrames = new ConcurrentQueue<byte[]>();

        Task Dispatch(PracticeRoomChannelProtocol channel, short opcode, Action<PacketWriter>? write = null)
        {
            using var writer = new PacketWriter();
            writer.WriteShort(opcode);
            write?.Invoke(writer);
            return (Task)handle.Invoke(channel, [new PacketReader(writer.ToBuffer().ToArray())])!;
        }

        async Task<PracticeRoomChannelProtocol> Join(int characterId, ConcurrentQueue<byte[]> frames)
        {
            uint decodeState = 0;
            var channel = new PracticeRoomChannelProtocol(manager, store, packet =>
            {
                var data = packet.ToArray();
                XorNetworkCodec.DecodeInPlace(data, ref decodeState);
                frames.Enqueue(data);
                return Task.CompletedTask;
            }, IPAddress.Loopback, $"restart-test-{characterId}");
            state.SetValue(channel, Enum.Parse(state.FieldType, "AwaitRoomEnter"));
            await Dispatch(channel, 2, writer =>
            {
                writer.WriteInt(room.RoomId);
                writer.WriteString("");
                writer.WriteInt(characterId);
            });
            return channel;
        }

        bool SentResult(ConcurrentQueue<byte[]> frames, short opcode, int result) =>
            frames.Any(frame => BitConverter.ToInt16(frame) == opcode && BitConverter.ToInt32(frame, 2) == result);

        async Task CheckMap(ConcurrentQueue<byte[]> frames, string levelCode)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            while (!frames.Any(frame => BitConverter.ToInt16(frame) == 105))
                await Task.Delay(20, timeout.Token);
            var map = new PacketReader(frames.Single(frame => BitConverter.ToInt16(frame) == 102));
            check(SentResult(frames, 100, 0) && map.ReadShort() == 102 && map.ReadString() == levelCode && map.ReadByte() == 4,
                $"client receives a successful enter response and loads {levelCode}");
        }

        var roomHost = await Join(1, hostFrames);
        await Dispatch(roomHost, 100);
        check(SentResult(hostFrames, 100, 1) && room.RoomState == 1, "fresh waiting room cannot be started with enter request");
        hostFrames.Clear();
        check(manager.ManageBots(room.RoomId, 1, 1, 0, 1, false, config, out _), "restart test room has a bot");
        await Dispatch(roomHost, 10);
        await CheckMap(hostFrames, "LEVEL13");
        var guest = await Join(2, guestFrames);
        await Dispatch(guest, 100);
        await CheckMap(guestFrames, "LEVEL13");

        await Dispatch(roomHost, 121);
        check(room.RoomState == 2, "host returning leaves the match active while a guest is playing");
        await Dispatch(guest, 121);
        check(room.RoomState == 1, "both players have returned to the waiting room");
        guestFrames.Clear();
        await Dispatch(guest, 100);
        check(SentResult(guestFrames, 100, 1) && room.RoomState == 1, "returning guest cannot start a waiting match");
        hostFrames.Clear();
        await Dispatch(roomHost, 6, writer =>
        {
            writer.WriteString("restart after map change");
            writer.WriteByte(0);
            writer.WriteString("");
            writer.WriteLong(18);
            writer.WriteByte(4);
            writer.WriteByte(16);
            writer.WriteShort(3);
            writer.WriteByte(1);
            writer.WriteByte(0);
            writer.WriteByte(0);
            writer.WriteByte(0);
            writer.WriteString("");
            writer.WriteByte(0);
        });
        check(SentResult(hostFrames, 20, 0) && room.LevelId == 18, "room option request switches to the new map");
        var firstGeneration = room.Scores.Generation;
        await Dispatch(roomHost, 100);
        check(room.RoomState == 2 && room.Scores.Generation > firstGeneration, "returning host's stale enter button starts a new match");
        await CheckMap(hostFrames, "LEVEL17");
        check(hostFrames.All(frame => BitConverter.ToInt16(frame) != 22), "stale enter request receives the normal enter response");
        await Dispatch(roomHost, 3);
    }
}
