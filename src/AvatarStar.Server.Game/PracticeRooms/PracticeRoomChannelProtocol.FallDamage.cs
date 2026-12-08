using AvatarStar.Server;

namespace AvatarStar.Server.Game;

internal sealed partial class PracticeRoomChannelProtocol
{
    private static readonly byte[] FallDeathBuffs = [0x1e, 0x7f, 0x48, 0x3f, 0x46, 0x15, 0x14];
    // Retail SC211 curve, including the final camera release value.
    private static readonly byte[] FallDeathCamera = Convert.FromHexString(
        "0000a040f4fd9c400c029b4000009840f4fd94400c02934000009040f4fd8c400c028b4000008840f4fd84400c028340" +
        "00008040e7fb79401904764000007040e7fb69401904664000006040e7fb59401904564000005040e7fb494019044640" +
        "00004040e7fb39401904364000003040e7fb29401904264000002040e7fb19401904164000001040e7fb094019040640" +
        "00000040cff7f33f3108ec3f0000e03fcff7d33f3108cc3f0000c03fcff7b33f3108ac3f0000a03fcff7933f31088c3f" +
        "0000803f9eef673f6210583f0000403f9eef273f6210183f0000003f3bdfcf3ec520b03e0000803e77be1f3e1283c03d" +
        "50247449");

    internal async Task SendGameFallDamageAsync(PracticeRoomManager.GameFallDamage fall)
    {
        var uid = fall.Player.Uid;
        if (fall.HadImpact)
        {
            using var writer = new PacketWriter();
            writer.WriteShort(120);
            WriteGameObjectDeltaFlags(writer, 0x00004301);
            writer.WriteByte(uid);
            writer.WriteShort((short)Math.Clamp(fall.Vitals.Shield, 0, ushort.MaxValue));
            writer.WriteByte(fall.Killed ? (byte)1 : (byte)0);
            writer.WriteByte(0);
            writer.WriteInt(fall.Vitals.Health);
            await SendPacketAsync(writer);
        }
        await SendGameActorVitalsAsync(uid, fall.Vitals);
        if (!fall.Killed) return;

        foreach (var buff in FallDeathBuffs)
            await SendPacket155SkillCastStateAsync(uid, buff, "fall-death");
        _openSkillAbilityIds.Clear();
        using (var writer = new PacketWriter())
        {
            writer.WriteShort(201);
            writer.WriteRaw(Convert.FromHexString("00000100000000000000"));
            await SendPacketAsync(writer);
        }
        for (var offset = 0; offset < FallDeathCamera.Length; offset += sizeof(int))
        {
            using var writer = new PacketWriter();
            writer.WriteShort(211);
            if (offset == 0) writer.WriteByte(0); // The opening frame has a leading zero before its float.
            writer.WriteRaw(FallDeathCamera.AsSpan(offset, sizeof(int)).ToArray());
            await SendPacketAsync(writer);
        }
    }
}
