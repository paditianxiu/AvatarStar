using System.Net;
using System.Reflection;
using AvatarStar.Server;
using AvatarStar.Server.Game;
using AvatarStar.Server.Utilities;

internal static class BattleChatTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    internal static async Task Run(Action<bool, string> check)
    {
        var manager = new PracticeRoomManager();
        var store = new PlayerStore();
        var room = CreateRoom(1, "蓝星");
        var otherRoom = CreateRoom(5, "隔壁房");
        foreach (var (id, name, slot) in new[] { (2L, "队友", 2), (3L, "对手", 9), (4L, "观战", 17) })
        {
            if (!manager.TryEnterRoom(room.RoomId, "", new(id, name, 30, 0, 0, 0, 0), out _, out _))
                throw new InvalidOperationException("Battle chat test could not join the room");
            room.Members.Single(member => member.CharacterId == id).SlotIndex = (byte)slot;
        }
        check(manager.TryStartGame(room.RoomId, out _, out _) && manager.TryStartGame(otherRoom.RoomId, out _, out _),
            "battle chat test starts both rooms");
        var frames = new Dictionary<long, List<byte[]>>();
        var source = Join(room, 1);
        Join(room, 2);
        Join(room, 3);
        var spectator = Join(room, 4);
        Join(otherRoom, 5);

        using var lobbySocket = await InventoryActionsTests.LobbySocket.Connect(store, manager, role: 1, account: 0);
        var lobby = lobbySocket.Client;

        await SendNative(source, "/G", "  大家好  ");
        CheckRecipients([1, 2, 3, 4], "", "蓝星", "大家好", "all chat echoes to everyone in the match only");
        var push = await lobbySocket.Read();
        check(push.ReadByte() == 0x20 && push.ReadString().Contains("scope=\"all\"\nsender=\"蓝星\"", StringComparison.Ordinal),
            "game panel receives the same match message through its server command");

        await SendNative(source, "/C", "集合");
        CheckRecipients([1, 2], "/team", "蓝星", "集合", "team chat follows authoritative team membership");
        await lobbySocket.Read();

        const string message = "中文 \"引号\" \\ 路径";
        using (var writer = new PacketWriter())
        {
            writer.WriteInt(21);
            writer.WriteString("battle_chat");
            foreach (var (key, value) in new[] { ("scope", "whisper"), ("target", "对手"), ("message", message), ("sender", "fake") })
            {
                writer.WriteString(key);
                writer.WriteString(value);
            }
            await (Task)typeof(GameClient).GetMethod("HandleRpcCall", Private)!
                .Invoke(lobby, [new PacketReader(writer.ToBuffer()), 0u])!;
        }
        CheckRecipients([1, 3], "对手", "蓝星", message, "a whisper crosses teams but reaches only sender and recipient");
        push = await lobbySocket.Read();
        check(push.ReadByte() == 0x20 && push.ReadString().Contains("message=\"中文 \\\"引号\\\" \\\\ 路径\"\noutgoing=true", StringComparison.Ordinal),
            "chat push keeps text with quotes and backslashes in a Lua string literal");
        var reply = await lobbySocket.Read();
        check(reply.ReadByte() == 0 && reply.ReadInt() == 21 && reply.ReadString() == "ok=1", "expanded editor receives the send acknowledgement");

        await SendNative(source, "隔壁房", "秘密");
        CheckRecipients([1], "/info", "", "该玩家不在当前对局。", "an out-of-room target cannot receive a whisper");
        await SendNative(spectator, "/C", "窥屏");
        CheckRecipients([4], "/info", "", "观战时无法发送队伍消息。", "spectators cannot send team chat");

        await SendNative(source, "", "换\n行");
        CheckRecipients([1], "/info", "", "请输入有效的消息。", "message controls are not relayed");
        await SendNative(source, "", "超" + new string('长', 80));
        check(frames.Values.All(row => row.Count == 0), "oversize battle chat is rejected before fan-out");
        await SendNative(source, "", "/chat");
        push = await lobbySocket.Read();
        check(frames.Values.All(row => row.Count == 0) && push.ReadByte() == 0x20 && push.ReadString() == "cmd=\"battle_chat_open\"",
            "the native shortcut opens the sender's panel without publishing the command as chat");

        await manager.BroadcastPublicChatAsync("系统公告", "强化成功", systemAnnouncement: true);
        push = await lobbySocket.Read();
        check(push.ReadByte() == 0x20 && push.ReadString() == "cmd=\"loudspeaker\"\nsender=\"系统公告\"\nmessage=\"强化成功\"\nsystemAnnouncement=true" && lobbySocket.Pending == 0,
            "a player with both connections receives one public announcement push");

        manager.UnregisterGameChannel(room.RoomId, source, out _);
        check(await manager.SendBattleChatAsync(null, lobby, 1, PracticeRoomManager.BattleChatScope.All, "", "未入场") is not null,
            "lobby RPC cannot speak after leaving the battle channel");
        manager.RemoveRoom(room.RoomId);
        manager.RemoveRoom(otherRoom.RoomId);

        PracticeRoomManager.PracticeRoomSession CreateRoom(long id, string name) => manager.CreateOrReplaceRoom(new(id, name,
            "chat test", "LEVEL01", false, "", 1, 4, 24, 3, true, false, 0, false, 0, 30, 0, 0, 0, 0));

        PracticeRoomChannelProtocol Join(PracticeRoomManager.PracticeRoomSession gameRoom, long id)
        {
            uint decoder = 0;
            var lines = frames[id] = [];
            var channel = new PracticeRoomChannelProtocol(manager, store, payload =>
            {
                var decoded = payload.ToArray();
                XorNetworkCodec.DecodeInPlace(decoded, ref decoder);
                lines.Add(decoded);
                return Task.CompletedTask;
            }, IPAddress.Loopback, "chat-test");
            var uid = manager.RegisterGameChannel(gameRoom.RoomId, channel, id, gameRoom.Members.Single(member => member.CharacterId == id).CharacterName);
            var type = typeof(PracticeRoomChannelProtocol);
            type.GetField("_localGameUid", Private)!.SetValue(channel, uid);
            type.GetField("_currentGameRoom", Private)!.SetValue(channel, gameRoom);
            var state = type.GetField("_state", Private)!;
            state.SetValue(channel, Enum.Parse(state.FieldType, "InGame"));
            return channel;
        }

        static Task SendNative(PracticeRoomChannelProtocol channel, string target, string text)
        {
            using var writer = new PacketWriter();
            writer.WriteShort(102);
            writer.WriteString(target);
            writer.WriteString(text);
            return (Task)typeof(PracticeRoomChannelProtocol).GetMethod("HandleDecodedAsync", Private)!
                .Invoke(channel, [new PacketReader(writer.ToBuffer())])!;
        }

        void CheckRecipients(long[] expected, string destination, string name, string text, string caption)
        {
            check(frames.All(pair => expected.Contains(pair.Key) ? pair.Value.Count == 1 && Matches(pair.Value[0]) : pair.Value.Count == 0), caption);
            foreach (var lines in frames.Values) lines.Clear();
            bool Matches(byte[] payload)
            {
                var reader = new PacketReader(payload);
                return reader.TryReadShort(out var packet) && packet == 101 && reader.ReadString() == destination &&
                    reader.ReadString() == name && reader.ReadString() == text && reader.Remaining == 0;
            }
        }
    }
}
