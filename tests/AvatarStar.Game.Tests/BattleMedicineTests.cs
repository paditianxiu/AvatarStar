using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Text.Json;
using AvatarStar.Server;
using AvatarStar.Server.Game;
using AvatarStar.Server.Game.Config;
using AvatarStar.Server.Utilities;

internal static class BattleMedicineTests
{
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;

    internal static async Task Run(SysAvatarPayloadConfig config, Action<bool, string> check)
    {
        var store = new PlayerStore();
        var player = store.CreateCharacter(75, "Medicine", 0, config);
        const string cardiac = "leechdom_cardiac";
        const string bandage = "bandage_02";
        Equip(7, cardiac, 20722, 2);
        Equip(8, bandage, 7301, 1);
        Equip(9, "book_worldview01", 823, 1);
        CheckLegacyPropStacks(player, cardiac, check);
        var initialLoadout = player.GetGameLoadoutItems();
        check(initialLoadout.Any(item => item is { Slot: 7, ItemType: 3, Resource: cardiac, Quantity: 2 }) &&
            initialLoadout.All(item => item.Resource != "book_worldview01"),
            "battle pack preserves the equipped medicine slot and quantity and excludes non-battle items");

        var manager = new PracticeRoomManager();
        var room = manager.CreateOrReplaceRoom(new(player.Character.Id, player.Character.Name, "medicine test", "LEVEL01",
            false, "", 1, 1, 16, 3, true, false, 0, false, 0, 30, 0, 0, 0, 0));
        room.RoomState = 2;
        var sent = new ConcurrentQueue<byte[]>();
        uint decode = 0;
        var channel = new PracticeRoomChannelProtocol(manager, store, packet =>
        {
            var bytes = packet.ToArray();
            XorNetworkCodec.DecodeInPlace(bytes, ref decode);
            sent.Enqueue(bytes);
            return Task.CompletedTask;
        }, IPAddress.Loopback, "medicine-test");
        var uid = manager.RegisterGameChannel(room.RoomId, channel, player.Character.Id, player.Character.Name);
        typeof(PracticeRoomChannelProtocol).GetField("_currentGameRoom", Private)!.SetValue(channel, room);
        typeof(PracticeRoomChannelProtocol).GetField("_localGameUid", Private)!.SetValue(channel, uid);
        manager.UpdateGamePlayerState(room.RoomId, uid, 0, 2000);
        manager.TrySetGamePlayerHealth(room.RoomId, uid, 500, out _);
        manager.ApplyProfessionShield(room.RoomId, uid, 1, 0f);

        await SendCharacterCreate();
        check(sent.Any(frame => Opcode(frame) == 103 && ContainsCardiacEntry(frame, 2)),
            "actor-create packet emits slot 7, type 3, marker 2, cooldown and the correct 16-bit quantity");
        await Tap(7);
        check(Health() == 1300 && player.GetStorageResourceCount(3, cardiac) == 1 &&
            sent.Any(frame => frame.SequenceEqual(new byte[] { 160, 0, uid, 7, 1, 1 })) &&
            sent.Any(frame => IsVitals(frame, 1300)) && sent.All(frame => Opcode(frame) != 184),
            "cardiac consumes one dose, heals by 800 and publishes vitals without a hit reaction or shield loss");
        await Tap(7);
        check(Health() == 1300 && player.GetStorageResourceCount(3, cardiac) == 1 &&
            sent.Count(frame => Opcode(frame) == 160) == 1,
            "a second press during the cooldown does not consume or heal");
        await SendCharacterCreate();
        check(ContainsCardiacEntry(sent.Last(frame => Opcode(frame) == 103), 1),
            "recreating the actor sends the remaining medicine stack");
        await Tap(8);
        check(Health() == 1300 && player.GetStorageResourceCount(3, bandage) == 0 &&
            player.GetGameLoadoutItems().All(item => item.Resource != bandage),
            "bandage consumes its final dose and clears the slot before the first healing tick");
        using var tickTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!sent.Any(frame => IsVitals(frame, 1400)) && !tickTimeout.IsCancellationRequested) await Task.Delay(50);
        check(Health() == 1400 && sent.Any(frame => IsVitals(frame, 1400)) && sent.All(frame => Opcode(frame) != 184),
            "bandage ticks publish the healed health and shield without a hit reaction");

        var snapshot = JsonSerializer.Deserialize<PlayerStateSnapshot>(JsonSerializer.Serialize(player.ToSnapshot()))!;
        var restored = PlayerStore.PlayerState.FromSnapshot(snapshot);
        check(restored.GetGameLoadoutItems().Any(item => item is { Slot: 7, Resource: cardiac, Quantity: 1 }) &&
            restored.GetGameLoadoutItems().All(item => item.Resource != bandage),
            "serialized character retains the remaining dose and the depleted bandage stays removed");
        Equip(7, cardiac, 20722, 300);
        await SendCharacterCreate();
        check(player.GetStorageResourceCount(3, cardiac) == 301 && ContainsCardiacEntry(sent.Last(frame => Opcode(frame) == 103), 301),
            "medicine stacks above 255 keep both count bytes when sent to the client");
        manager.UnregisterGameChannel(room.RoomId, channel, out _);

        void Equip(int slot, string resource, int sid, int count)
        {
            if (!player.TryGrantInventoryItem(3, 100, 3, sid, resource, count, 1, count))
                throw new InvalidOperationException($"Could not grant {resource}.");
            var item = player.Storages[3].Values.Single(item => item.Resource == resource);
            if (!player.TrySetHotKeySlot(slot, item.Pid)) throw new InvalidOperationException($"Could not equip {resource}.");
        }

        int Health()
        {
            manager.TryGetGamePlayerHealth(room.RoomId, uid, out var health, out _);
            return health;
        }

        Task Tap(byte slot) => (Task)typeof(PracticeRoomChannelProtocol).GetMethod("HandlePacket136GameSkillActivateAsync", Private)!
            .Invoke(channel, [new PacketReader(new[] { slot })])!;

        Task SendCharacterCreate() => (Task)typeof(PracticeRoomChannelProtocol).GetMethod("SendPacket103GameCharacterCreateListAsync", Private)!
            .Invoke(channel, [room])!;

        bool IsVitals(byte[] frame, int health) => frame.Length == 16 && Opcode(frame) == 158 &&
            frame[2] == uid && frame[3] == 0 && BitConverter.ToInt32(frame, 4) == 2000 &&
            BitConverter.ToInt32(frame, 8) == health && BitConverter.ToUInt16(frame, 12) == 420 &&
            BitConverter.ToUInt16(frame, 14) == 420;

        static short Opcode(byte[] frame) => BitConverter.ToInt16(frame);
        static bool ContainsCardiacEntry(byte[] frame, ushort quantity)
        {
            using var writer = new PacketWriter();
            writer.WriteByte(7);
            writer.WriteByte(3);
            writer.WriteByte(2);
            writer.WriteString(cardiac);
            writer.WriteString(cardiac);
            writer.WriteFloat(120);
            writer.WriteFloat(0);
            writer.WriteByte((byte)(quantity & 0xff));
            writer.WriteByte((byte)(quantity >> 8));
            return frame.AsSpan().IndexOf(writer.ToBuffer()) >= 0;
        }
    }

    private static void CheckLegacyPropStacks(PlayerStore.PlayerState player, string cardiac, Action<bool, string> check)
    {
        var legacy = player.ToSnapshot();
        var bag = legacy.Storages[3];
        var original = bag.Values.Single(item => item.Resource == cardiac);
        const string equippedDuplicate = "8900001";
        // Old consumptions reduced quantity without always updating unit for shop packs.
        bag.Add(121, original with { Pid = equippedDuplicate, Slot = 121, Quantity = 3, Unit = 10, UnitType = 3 });
        bag.Add(122, original with { Pid = "8900002", Slot = 122, Quantity = 1, Unit = 1, IsBind = "Y" });
        bag.Add(123, original with { Pid = "8900003", Slot = 123, Quantity = 1, Unit = 30, UnitType = 2, Remain = 30 });
        bag.Add(124, original with { Pid = "8900004", Slot = 124, Quantity = 1, Unit = 1, Sid = original.Sid + 10000 });
        legacy.HotKeySlots[7] = legacy.HotKeySlots[7] with { ItemId = equippedDuplicate };

        var restored = ReadSnapshot(legacy);
        var savedAgain = ReadSnapshot(restored.ToSnapshot());
        check(savedAgain.Storages[3][original.Slot] is { Quantity: 5, Unit: 5, UnitType: 3 } stack && stack.Pid == original.Pid &&
              !savedAgain.Storages[3].ContainsKey(121) && new[] { 122, 123, 124 }.All(savedAgain.Storages[3].ContainsKey),
            "legacy prop duplicates consolidate idempotently and preserve bound, timed and distinct variants");
        var equipped = savedAgain.GetGameLoadoutItems().Single(item => item.Slot == 7);
        check(equipped.ItemId.ToString() == original.Pid && equipped.Quantity == 5 &&
              savedAgain.TryConsumeBattleMedicine(equipped, out var remaining) && remaining == 4 &&
              savedAgain.Storages[3][original.Slot] is { Quantity: 4, Unit: 4 },
            "the migrated shortcut still uses and decrements the canonical medicine stack after saving");

        static PlayerStore.PlayerState ReadSnapshot(PlayerStateSnapshot snapshot) =>
            PlayerStore.PlayerState.FromSnapshot(JsonSerializer.Deserialize<PlayerStateSnapshot>(JsonSerializer.Serialize(snapshot))!);
    }

}
