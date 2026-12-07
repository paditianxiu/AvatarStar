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

    private Task HandleWeaponDecompositionAsync(Dictionary<string, string> args, PacketWriter writer) =>
        HandleInventoryBatchAsync(args, writer, decompose: true);

    private Task HandleStorageRemoveAsync(Dictionary<string, string> args, PacketWriter writer) =>
        HandleInventoryBatchAsync(args, writer, decompose: false);

    private async Task HandleInventoryBatchAsync(Dictionary<string, string> args, PacketWriter writer, bool decompose)
    {
        var storage = GetIntArg(args, decompose ? "itemType" : "t", decompose ? 0 : 2);
        var batch = args.GetValueOrDefault("itemIds") ?? args.GetValueOrDefault("pids");
        var single = args.GetValueOrDefault("pid") ?? args.GetValueOrDefault("itemId");
        var player = GetInventoryActionPlayer();
        var pids = ReadInventoryBatchPids(batch, single, decompose);
        if (player is null || pids is null || storage is < 2 or > 6 || (decompose && storage == 4))
        {
            writer.WriteString($"error={LuaEscape(InvalidInventoryRequest)}");
        }
        else
        {
            var result = player.ApplyInventoryBatch(storage, pids, decompose);
            var counts = $"done={result.Done}\nskipped={result.Skipped}\n";
            if (result.Done == 0)
                writer.WriteString($"error={LuaEscape(result.SkipKey ?? InvalidInventoryRequest)}\n" + counts);
            else
            {
                var skipped = result.SkipKey is null ? "" : $"skipKey={LuaEscape(result.SkipKey)}\n";
                writer.WriteString(counts + "error=nil\n" + skipped +
                    (decompose ? $"list={LuaSerializer.SerializeSequential(result.Materials)}" : ""));
            }
        }

        await SendAsync(writer);
    }

    private static string[]? ReadInventoryBatchPids(string? batch, string? single, bool decompose)
    {
        const int maxBatch = 50;
        if (batch is not null && single is not null)
            return null;

        var raw = batch ?? single;
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 2048)
            return null;
        // Native multiselect sends semicolon-delimited decimal PIDs. Also accept the
        // reference server's comma/pipe lists and bare Lua list delimiters.
        var flags = StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries;
        var tokens = batch is not null || !decompose
            ? raw.Trim().Trim('{', '}', '[', ']').Split([',', ';', '|', ' ', '\t', '\n', '\r'], maxBatch + 1, flags)
            : new[] { raw.Trim() };
        var pids = tokens.Select(token => token.Trim('"', '\'')).ToArray();
        return pids.Length is > 0 and <= maxBatch &&
               pids.All(pid => pid.Length is > 0 and <= 20 && pid.All(char.IsAsciiDigit)) ? pids : null;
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
