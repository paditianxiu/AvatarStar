using AvatarStar.Server.Utilities;

namespace AvatarStar.Server.Game;

internal partial class GameClient
{
    private static (int Gp, int Mb, int Tb) GetWallet(PlayerStore.PlayerState player) =>
        (player.Gp, player.Mb, player.Tb);

    internal static string BuildPlayerWalletUpdatePayload(PlayerStore.PlayerState player)
    {
        var character = player.Character;
        var expBar = player.GetOnlinePrizeExpBar();
        // Older clients read tk in medal-disabled regions. Both fields refer to
        // the same ticket balance, including after a purchase or reward.
        return "cmd = \"updatePlayer\"\r\n" +
               $"playerId=\"{character.Id}\"\r\n" +
               $"playerName={LuaEscape(character.Name)}\r\n" +
               $"gp={player.Gp}\r\n" +
               $"mb={player.Mb}\r\n" +
               $"tb={player.Tb}\r\n" +
               $"tk={player.Tb}\r\n" +
               $"lv={character.Level}\r\n" +
               $"exp={expBar.Current}\r\n" +
               $"expPercent={expBar.Percent}\r\n" +
               $"expNextLevel={expBar.Next}\r\n" +
               $"totalExp={player.TotalExp}";
    }

    private async Task SendPlayerWalletUpdateAsync(PlayerStore.PlayerState player)
    {
        using var writer = new PacketWriter();
        writer.WriteByte(0x20);
        writer.WriteString(BuildPlayerWalletUpdatePayload(player));
        await SendAsync(writer);
    }
}
