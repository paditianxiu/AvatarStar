using AvatarStar.Server.Utilities;

namespace AvatarStar.Server.Game;

internal sealed partial class PracticeRoomChannelProtocol
{
    internal static void WriteGamePetBlock(PacketWriter writer, PetSnapshot pet, PetSpecies species)
    {
        writer.WriteString(species.Name);
        writer.WriteString(species.Resource);
        writer.WriteInt(pet.Grade);
        writer.WriteInt(1); // Pet ability count.
        writer.WriteByte(25);
        writer.WriteByte(1);
        writer.WriteByte(15);
        writer.WriteString("pet_skill01");
        writer.WriteString("tips_pet_attr_encourage_01");
        writer.WriteFloat(25f);
        writer.WriteInt(0);
        writer.WriteByte(5);

        var active = pet.Shortcuts?.Where(shortcut => shortcut.Active && shortcut.PackSlot > 0).ToArray() ?? [];
        writer.WriteInt(active.Length);
        foreach (var shortcut in active)
        {
            writer.WriteByte((byte)shortcut.Condition);
            writer.WriteByte((byte)shortcut.PackSlot);
        }
        writer.WriteInt(0);
    }
}
