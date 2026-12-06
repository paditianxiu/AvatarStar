using AvatarStar.Server;

namespace AvatarStar.Server.Game;

internal partial class GameClient
{
    private async Task HandleBattleChatRpcAsync(Dictionary<string, string> args, PacketWriter reply)
    {
        var scope = args.GetValueOrDefault("scope") switch
        {
            "all" => PracticeRoomManager.BattleChatScope.All,
            "team" => PracticeRoomManager.BattleChatScope.Team,
            "whisper" => PracticeRoomManager.BattleChatScope.Whisper,
            _ => (PracticeRoomManager.BattleChatScope?)null
        };
        var error = scope.HasValue
            ? await _practiceRoomManager.SendBattleChatAsync(null, this, _activeRoleId, scope.Value,
                (args.GetValueOrDefault("target") ?? "").Trim(), (args.GetValueOrDefault("message") ?? "").Trim())
            : "无效的聊天频道。";
        // Return validation failures as chat status text so the input stays usable.
        reply.WriteString(error is null ? "ok=1" : $"ok=1\nmessage={LuaEscape(error)}");
        await SendAsync(reply);
    }

    private async Task HandleNativeWhisperAsync(PacketReader reader)
    {
        if (!reader.TryReadString(out var target, PracticeRoomManager.BattleChatTargetBytes) ||
            !reader.TryReadString(out var message, PracticeRoomManager.BattleChatTextBytes) || reader.Remaining != 0 ||
            target.StartsWith('/'))
            return;

        var error = await _practiceRoomManager.SendBattleChatAsync(null, this, _activeRoleId,
            PracticeRoomManager.BattleChatScope.Whisper, target.Trim(), message.Trim());
        if (error is not null)
        {
            using var reply = new PacketWriter();
            reply.WriteByte(4);
            reply.WriteString("/info");
            reply.WriteString("");
            reply.WriteString(error);
            await SendAsync(reply);
        }
    }

    internal Task SendBattleChatPushAsync(PracticeRoomManager.BattleChatScope scope, string sender,
        string? target, string message, bool outgoing)
    {
        var channel = scope switch
        {
            PracticeRoomManager.BattleChatScope.Team => "team",
            PracticeRoomManager.BattleChatScope.Whisper => "whisper",
            _ => "all"
        };
        return SendBattleChatScriptAsync($"cmd=\"battle_chat\"\nscope=\"{channel}\"\n" +
            $"sender={LuaEscape(sender)}\ntarget={LuaEscape(target ?? "")}\nmessage={LuaEscape(message)}\n" +
            $"outgoing={(outgoing ? "true" : "false")}");
    }

    internal Task SendBattleChatOpenAsync() => SendBattleChatScriptAsync("cmd=\"battle_chat_open\"");

    private async Task SendBattleChatScriptAsync(string script)
    {
        using var writer = new PacketWriter();
        writer.WriteByte(0x20);
        writer.WriteString(script);
        await SendAsync(writer);
    }
}
