namespace AvatarStar.Server.Game;

internal sealed partial class PracticeRoomChannelProtocol
{
    internal Task SendBossBuffAsync(PracticeRoomManager.BossBuffChange buff)
    {
        if (!buff.Open) return SendPacket155SkillCastStateAsync(buff.Uid, buff.BuffId, "boss-passive-close");

        using var writer = new PacketWriter();
        writer.WriteShort(162);
        writer.WriteShort(1);
        writer.WriteShort(buff.Duration > 0 ? (short)0x0380 : (short)0x0300);
        writer.WriteByte(buff.Uid);
        writer.WriteByte(buff.Uid);
        writer.WriteByte(buff.BuffId);
        writer.WriteByte(buff.Duration > 0 ? (byte)0 : buff.Value);
        if (buff.Duration > 0) writer.WriteFloat(buff.Duration);
        return SendPacketAsync(writer);
    }
}
