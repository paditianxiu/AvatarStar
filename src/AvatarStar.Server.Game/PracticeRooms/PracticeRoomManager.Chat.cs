using System.Text;
using AvatarStar.Server;
using Serilog;

namespace AvatarStar.Server.Game;

internal partial class PracticeRoomManager
{
    internal enum BattleChatScope { All, Team, Whisper }

    internal const int BattleChatTextBytes = 240;
    internal const int BattleChatTargetBytes = 96;

    private readonly record struct BattleChatPeer(
        PracticeRoomChannelProtocol Channel, GamePlayerRuntime Player, byte Team, GameClient? Lobby);

    private BattleChatPeer[] GetBattleChatPeersNoLock(PracticeRoomSession room)
    {
        if (room.RoomState != 2 || room.Scores.Result is not null ||
            !_gameChannelsByRoomId.TryGetValue(room.RoomId, out var channels) ||
            !_gamePlayersByRoomId.TryGetValue(room.RoomId, out var players))
            return [];

        return channels.Where(entry => players.ContainsKey(entry.Value))
            .Select(entry => (entry.Key, Player: players[entry.Value]))
            .Where(entry => room.Members.Any(member => member.InGame && member.CharacterId == entry.Player.CharacterId))
            .Select(entry => new BattleChatPeer(entry.Key, entry.Player, ResolveGamePlayerTeamId(room, entry.Player),
                _gameClientsByCharacterId.GetValueOrDefault(entry.Player.CharacterId)))
            .ToArray();
    }

    public async Task<string?> SendBattleChatAsync(
        PracticeRoomChannelProtocol? channel, GameClient? lobby, long characterId,
        BattleChatScope scope, string target, string message)
    {
        if (!IsBattleChatTextSafe(message, BattleChatTextBytes) ||
            (scope == BattleChatScope.Whisper && !IsBattleChatTextSafe(target, BattleChatTargetBytes)))
            return "请输入有效的消息。";

        BattleChatPeer source = default;
        BattleChatPeer recipient = default;
        BattleChatPeer[] destinations = [];
        lock (_lock)
        {
            foreach (var room in _roomsById.Values)
            {
                if (!_gameChannelsByRoomId.TryGetValue(room.RoomId, out var channels) ||
                    (channel is not null && !channels.ContainsKey(channel)) ||
                    (channel is null && !room.Members.Any(member => member.CharacterId == characterId && member.InGame)))
                    continue;

                var peers = GetBattleChatPeersNoLock(room);
                source = Array.Find(peers, peer => channel is not null ? peer.Channel == channel :
                    peer.Player.CharacterId == characterId && peer.Lobby == lobby);
                if (source.Channel is null)
                    continue;

                if (scope == BattleChatScope.Whisper)
                {
                    recipient = Array.Find(peers, peer => peer.Channel != source.Channel &&
                        string.Equals(peer.Player.CharacterName, target, StringComparison.OrdinalIgnoreCase));
                    if (recipient.Channel is null)
                        return "该玩家不在当前对局。";
                }
                else if (scope == BattleChatScope.Team && source.Team == GameTeamSpectator)
                {
                    return "观战时无法发送队伍消息。";
                }

                destinations = scope switch
                {
                    BattleChatScope.All => peers,
                    BattleChatScope.Team => peers.Where(peer => peer.Team == source.Team).ToArray(),
                    _ => [source, recipient]
                };
                break;
            }
        }

        if (source.Channel is null)
            return "当前未进入对局。";

        var sender = source.Player.CharacterName;
        var recipientName = recipient.Player?.CharacterName;
        var nativeChannel = scope switch
        {
            BattleChatScope.Team => "/team",
            BattleChatScope.Whisper => recipientName!,
            _ => ""
        };

        await Task.WhenAll(destinations.Select(async peer =>
        {
            try
            {
                // The battle connection feeds the stock HUD, and the lobby push feeds the expanded history.
                await peer.Channel.SendBattleChatLineAsync(nativeChannel, sender, message);
                if (peer.Lobby is not null)
                    await peer.Lobby.SendBattleChatPushAsync(scope, sender, recipientName, message,
                        outgoing: scope == BattleChatScope.Whisper && peer.Channel == source.Channel);
            }
            catch (Exception ex) when (ex is System.Net.Sockets.SocketException or IOException or ObjectDisposedException)
            {
                Log.Debug(ex, "Battle chat recipient disconnected");
            }
        }));
        return null;
    }

    internal static bool IsBattleChatTextSafe(string text, int maxBytes) =>
        !string.IsNullOrWhiteSpace(text) && text.Length <= maxBytes && Encoding.UTF8.GetByteCount(text) <= maxBytes &&
        !text.Any(ch => char.IsControl(ch) || ch is '\u2028' or '\u2029' or '\uFFFD');

    public Task OpenBattleChatPanelAsync(int roomId, PracticeRoomChannelProtocol channel)
    {
        GameClient? lobby;
        lock (_lock)
        {
            lobby = _roomsById.TryGetValue(roomId, out var room)
                ? Array.Find(GetBattleChatPeersNoLock(room), peer => peer.Channel == channel).Lobby
                : null;
        }
        return lobby?.SendBattleChatOpenAsync() ?? Task.CompletedTask;
    }
}
