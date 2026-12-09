using AvatarStar.Server.Game.Resources;
using Serilog;

namespace AvatarStar.Server.Game;

internal sealed partial class PracticeRoomChannelProtocol
{
    private static bool IsBattleMedicineEntry(PlayerStore.PlayerState.GameLoadoutItem item) =>
        item.ItemType == (byte)ShopItemDatabase.ItemType.Item && item.Quantity > 0 &&
        BattleMedicine.Find(item.Resource) is not null;

    private static void WriteBattleMedicineEntry(PacketWriter writer, PlayerStore.PlayerState.GameLoadoutItem item,
        BattleMedicine medicine)
    {
        writer.WriteByte(item.Slot);
        writer.WriteByte(item.ItemType);
        writer.WriteByte(medicine.Marker);
        writer.WriteString(TrimProtocolString(item.Resource, 63));
        writer.WriteString(TrimProtocolString(item.DisplayName, 255));
        writer.WriteFloat(medicine.CooldownSeconds);
        writer.WriteFloat(0f);
        // The client reads both bytes as one little-endian item count.
        writer.WriteShort(unchecked((short)Math.Clamp(item.Quantity, 0, ushort.MaxValue)));
    }

    internal Task SendRecoveryEffectAsync(PracticeRoomManager.GameRecoveryEffect effect)
    {
        using var writer = new PacketWriter();
        writer.WriteShort((short)(effect.Periodic ? 163 : 162));
        // 9511 #2209/#2936/#3433: instant heals. #4007/#4393: bandage and food pulses.
        WriteGameObjectDeltaFlags(writer, effect.Periodic ? 0x0110020B : 0x01100203);
        writer.WriteByte(effect.SourceUid);
        writer.WriteByte(effect.TargetUid);
        writer.WriteShort(0);
        if (effect.Periodic) writer.WriteByte(0);
        writer.WriteShort(effect.BuffId);
        writer.WriteInt(effect.Health);
        return SendPacketAsync(writer);
    }

    internal Task SendStatusEffectAsync(PracticeRoomManager.GameStatusEffect effect)
    {
        // 9511 #1327/#5097/#6378: status ends use packet 155 and the victim's UID.
        if (!effect.Open) return SendPacket155SkillCastStateAsync(effect.TargetUid, effect.BuffId, "battle-status-expired");

        using var writer = new PacketWriter();
        writer.WriteShort(162);
        var timed = effect.Seconds.HasValue;
        // 9511 #2848/#3436/#3712: timed effects. Poison uses the short shape for buff/7.lua.
        WriteGameObjectDeltaFlags(writer, timed ? 0x01008003 : 0x01000003);
        writer.WriteByte(effect.SourceUid);
        writer.WriteByte(effect.TargetUid);
        writer.WriteByte(effect.BuffId);
        writer.WriteByte(0);
        if (timed) writer.WriteFloat(effect.Seconds.GetValueOrDefault());
        return SendPacketAsync(writer);
    }

    private async Task<bool> TryActivateBattleMedicineAsync(PracticeRoomManager.PracticeRoomSession room, byte slot)
    {
        var player = GetLocalPlayerState(room);
        var item = player?.GetGameLoadoutItems().FirstOrDefault(item => item.Slot == slot && IsBattleMedicineEntry(item));
        if (player is null || item is null || BattleMedicine.Find(item.Resource) is not { } medicine) return false;

        if (!_practiceRoomManager.TryApplyBattleMedicine(room, this, _localGameUid, player, item, medicine,
                out var batch, out var lobbyClient, out var remaining)) return true;

        player.CompleteLobbyQuest("3012");
        try
        {
            await SendPacket160GameSkillActivateAsync(_localGameUid, slot, "medicine", hasSlotEffect: false);
            await _practiceRoomManager.BroadcastSamuraiCombatAsync(room.RoomId, batch);
        }
        finally
        {
            if (lobbyClient is not null) await lobbyClient.SaveBattleMedicineUseAsync(player.Character.Id);
        }
        Log.Information("Battle medicine used: room={RoomId} uid={Uid} slot={Slot} resource={Resource} remaining={Quantity}",
            room.RoomId, _localGameUid, slot, item.Resource, remaining);
        return true;
    }
}
