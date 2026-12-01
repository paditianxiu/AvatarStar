using System.Text;
using AvatarStar.Server.Utilities;
using Serilog;

namespace AvatarStar.Server.Game;

internal partial class GameClient
{
    private const string InvalidInventoryRequest = "msgbox_common_conditionkey_010";

    private PlayerStore.PlayerState? GetInventoryActionPlayer() =>
        _accountId > 0 && _activeRoleId > 0 && _playerStore.ListCharacters(_accountId).Any(role => role.Id == _activeRoleId)
            ? GetActivePlayerStateOrDefault()
            : null;

    private async Task HandleWeaponDecompositionAsync(Dictionary<string, string> args, PacketWriter writer)
    {
        const int maxBatch = 50;
        var single = args.GetValueOrDefault("itemId");
        var batch = args.GetValueOrDefault("itemIds");
        string[] pids = batch is null
            ? (string.IsNullOrWhiteSpace(single) ? [] : [single])
            : batch.Split(';', maxBatch + 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var player = GetInventoryActionPlayer();
        if (player is null || pids.Length is 0 or > maxBatch || (single is not null && batch is not null))
        {
            writer.WriteString($"error={LuaEscape(InvalidInventoryRequest)}");
        }
        else if (args.GetValueOrDefault("itemType") != "2")
        {
            writer.WriteString("error=\"msgbox_common_conditionkey_181\"");
        }
        else
        {
            var result = player.DecomposeWeapons(pids);
            writer.WriteString(result.Done == 0
                ? $"error={LuaEscape(result.SkipKey ?? "msgbox_common_conditionkey_183")}"
                : $"done={result.Done}\nskipped={result.Skipped}\n" +
                  (result.SkipKey is null ? "" : $"skipKey={LuaEscape(result.SkipKey)}\n") +
                  $"list={LuaSerializer.SerializeSequential(result.Materials)}");
        }

        await SendAsync(writer);
    }

    private async Task HandleLoudspeakerAsync(Dictionary<string, string> args, PacketWriter writer)
    {
        var player = GetInventoryActionPlayer();
        var raw = args.GetValueOrDefault("msg") ?? "";
        var message = raw.Trim();
        string? error = null;
        if (player is null || raw.Any(ch => char.IsControl(ch) || ch is '\u2028' or '\u2029'))
            error = InvalidInventoryRequest;
        else if (message.Length == 0)
            error = "msgbox_common_conditionkey_135";
        else if (raw.EnumerateRunes().Take(61).Count() > 60)
            error = "msgbox_common_conditionkey_137";
        else if (!player.TryConsumeLoudspeaker(args.GetValueOrDefault("pid")))
            error = "msgbox_common_conditionkey_134";
        if (error is not null)
        {
            writer.WriteString($"error={LuaEscape(error)}");
            await SendAsync(writer);
            return;
        }

        writer.WriteString("ok=1");
        await SendAsync(writer);
        await _practiceRoomManager.BroadcastPublicChatAsync(player!.Character.Name, message);
    }

    internal async Task SendPublicChatAsync(string sender, string message, bool systemAnnouncement)
    {
        using var writer = new PacketWriter();
        writer.WriteByte(0x20);
        var payload = $"cmd=\"loudspeaker\"\nsender={LuaEscape(sender)}\nmessage={LuaEscape(message)}";
        if (systemAnnouncement)
            payload += "\nsystemAnnouncement=true";
        writer.WriteString(payload);
        try
        {
            await SendAsync(writer);
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or ObjectDisposedException or IOException)
        {
            Log.Debug(ex, "Public chat recipient disconnected");
        }
    }
}
