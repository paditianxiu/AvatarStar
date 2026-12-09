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
        Equip(10, "food_cookies", 20725, 2);
        Equip(11, "leechdom_blood_serum", 20723, 1);
        Equip(12, "leechdom_first_aid_kit", 20724, 1);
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
            sent.Any(frame => frame.SequenceEqual(new byte[] { 160, 0, uid, 7, 1, 0 })) &&
            sent.Any(frame => IsVitals(frame, 1300)) && sent.Any(frame => IsInstantEffect(frame, 22, 1300)) &&
            sent.All(frame => Opcode(frame) != 184),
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
            player.GetGameLoadoutItems().All(item => item.Resource != bandage) &&
            sent.Any(frame => IsTimedEffect(frame, 162, 20, 10f)),
            "bandage consumes its final dose and clears the slot before the first healing tick");
        using var tickTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!sent.Any(frame => IsVitals(frame, 1400)) && !tickTimeout.IsCancellationRequested) await Task.Delay(50);
        check(Health() == 1400 && sent.Any(frame => IsVitals(frame, 1400)) &&
            sent.Any(frame => IsPeriodicEffect(frame, 20)) && sent.All(frame => Opcode(frame) != 184),
            "bandage ticks publish captured recovery feedback, health and shield without a hit reaction");

        var snapshot = JsonSerializer.Deserialize<PlayerStateSnapshot>(JsonSerializer.Serialize(player.ToSnapshot()))!;
        var restored = PlayerStore.PlayerState.FromSnapshot(snapshot);
        check(restored.GetGameLoadoutItems().Any(item => item is { Slot: 7, Resource: cardiac, Quantity: 1 }) &&
            restored.GetGameLoadoutItems().All(item => item.Resource != bandage),
            "serialized character retains the remaining dose and the depleted bandage stays removed");
        Equip(7, cardiac, 20722, 300);
        await SendCharacterCreate();
        check(player.GetStorageResourceCount(3, cardiac) == 301 && ContainsCardiacEntry(sent.Last(frame => Opcode(frame) == 103), 301),
            "medicine stacks above 255 keep both count bytes when sent to the client");
        var allActors = (Dictionary<int, Dictionary<byte, PracticeRoomManager.GamePlayerRuntime>>)
            typeof(PracticeRoomManager).GetField("_gamePlayersByRoomId", Private)!.GetValue(manager)!;
        var sync = typeof(PracticeRoomManager).GetField("_lock", Private)!.GetValue(manager)!;
        var actor = allActors[room.RoomId][uid];
        await Tap(10);
        check(sent.Any(frame => IsTimedEffect(frame, 162, 21, 60f)) &&
              player.GetStorageResourceCount(3, "food_cookies") == 1 && Health() < 2000,
            "food emits the captured 60-second assimilation status and does not heal immediately");
        lock (sync)
        {
            var now = Environment.TickCount64;
            actor.Profession.Poison = new(2, 991, 200, now + 5000, 6);
        }
        var beforeSerum = Health();
        await Tap(11);
        check(sent.Any(frame => IsTimedEffect(frame, 162, 23, 180f)) &&
              actor.Profession.Poison is not null && actor.Profession.ResistPoison(200, Environment.TickCount64) == 140 &&
              Health() == beforeSerum, "serum shows its icon and reduces subsequent poison damage by 30 percent");
        await Tap(12);
        check(actor.Profession.Poison is null && Health() == Math.Min(2000, beforeSerum + 300) &&
              sent.Any(frame => IsInstantEffect(frame, 24, Math.Min(2000, beforeSerum + 300))) &&
              sent.Any(frame => frame.SequenceEqual(new byte[] { 155, 0, uid, 0, 0, 0, 7, 0 })),
            "first-aid removes poison immediately, closes the poisoned icon, and publishes the real heal");
        lock (sync)
        {
            var now = Environment.TickCount64;
            actor.Profession.MedicineBuffs[23] = now;
            actor.Profession.PoisonResistanceUntil = now;
        }
        var expiresAt = Environment.TickCount64 + 2000;
        while (!sent.Any(IsSerumClose) && Environment.TickCount64 < expiresAt)
            await Task.Delay(25);
        check(sent.Any(IsSerumClose) &&
              actor.Profession.ResistPoison(200, Environment.TickCount64) == 200,
            "serum expiry closes its icon and restores ordinary poison damage");
        var foodTickDeadline = Environment.TickCount64 + 5000;
        while (!sent.Any(frame => IsPeriodicEffect(frame, 21)) && Environment.TickCount64 < foodTickDeadline)
            await Task.Delay(25);
        check(sent.Any(frame => IsPeriodicEffect(frame, 21)), "food applies the captured periodic recovery status");
        await Tap(10);
        check(player.GetStorageResourceCount(3, "food_cookies") == 1 &&
              sent.Count(frame => IsTimedEffect(frame, 162, 21, 60f)) == 1,
            "food stays on cooldown during the same life");
        lock (sync) actor.CurrentHealth = 0;
        await (Task)typeof(PracticeRoomChannelProtocol).GetMethod("HandlePacket162ConfirmRefreshBornPointAsync", Private)!
            .Invoke(channel, [new PacketReader([])])!;
        check(Health() == 2000 && sent.Any(frame => Opcode(frame) == 111) &&
              actor.Profession.MedicineHeals.Count == 0 && actor.Profession.MedicineBuffs.Count == 0 &&
              player.GetStorageResourceCount(3, "food_cookies") == 1,
            "respawn clears the previous life food effect and leaves the remaining dose in inventory");
        await Tap(10);
        await Tap(7);
        check(player.GetStorageResourceCount(3, "food_cookies") == 0 &&
              player.GetStorageResourceCount(3, cardiac) == 301 &&
              sent.Count(frame => IsTimedEffect(frame, 162, 21, 60f)) == 2,
            "respawn permits the next food dose and preserves the cardiac medicine cooldown");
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

        bool IsTimedEffect(byte[] frame, short opcode, byte buff, float seconds) =>
            frame.Length == 14 && Opcode(frame) == opcode &&
            frame.AsSpan(2, 8).SequenceEqual(new byte[] { 1, 0, 0x80, 3, uid, uid, buff, 0 }) &&
            BitConverter.ToSingle(frame, 10) == seconds;

        bool IsInstantEffect(byte[] frame, byte buff, int hp) => frame.Length == 16 && Opcode(frame) == 162 &&
            frame.AsSpan(2, 10).SequenceEqual(new byte[] { 1, 0x10, 2, 3, uid, uid, 0, 0, buff, 0 }) &&
            BitConverter.ToInt32(frame, 12) == hp;

        bool IsSerumClose(byte[] frame) => frame.SequenceEqual(new byte[] { 155, 0, uid, 0, 0, 0, 23, 0 });

        bool IsPeriodicEffect(byte[] frame, byte buff) => frame.Length == 17 && Opcode(frame) == 163 &&
            frame.AsSpan(2, 11).SequenceEqual(new byte[] { 1, 0x10, 2, 0x0b, uid, uid, 0, 0, 0, buff, 0 });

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
