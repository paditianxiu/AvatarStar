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

    private async Task<bool> TryActivateBattleMedicineAsync(PracticeRoomManager.PracticeRoomSession room, byte slot)
    {
        var player = GetLocalPlayerState(room);
        var item = player?.GetGameLoadoutItems().FirstOrDefault(item => item.Slot == slot && IsBattleMedicineEntry(item));
        if (player is null || item is null || BattleMedicine.Find(item.Resource) is not { } medicine) return false;

        if (!_practiceRoomManager.TryApplyBattleMedicine(room, this, _localGameUid, player, item, medicine,
                out var batch, out var lobbyClient, out var remaining)) return true;

        player.CompleteLobbyQuest("3012");
        if (lobbyClient is not null) await lobbyClient.SaveBattleMedicineUseAsync(player.Character.Id);
        await SendPacket160GameSkillActivateAsync(_localGameUid, slot, "medicine");
        await CloseOpenSkillAbilitiesAsync("medicine");
        await _practiceRoomManager.BroadcastSamuraiCombatAsync(room.RoomId, batch);
        Log.Information("Battle medicine used: room={RoomId} uid={Uid} slot={Slot} resource={Resource} remaining={Quantity}",
            room.RoomId, _localGameUid, slot, item.Resource, remaining);
        return true;
    }
}
