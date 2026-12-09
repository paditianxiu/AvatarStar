using AvatarStar.Server.Game.Config;

namespace AvatarStar.Server.Game;

internal sealed partial class PracticeRoomManager
{
    internal Task StartVentureFromLobbyAsync(int roomId, long characterId)
    {
        PracticeRoomChannelProtocol? channel;
        lock (_lock)
        {
            if (!_roomsById.TryGetValue(roomId, out var room) && !TryGetByRoomUid(roomId, out room))
                return Task.CompletedTask;
            if (room.GameType != LobbyLevelCatalog.BossGameType || room.HostCharacterId != characterId ||
                !_roomChannelsByRoomId.TryGetValue(room.RoomId, out var channels)) return Task.CompletedTask;
            channel = channels.FirstOrDefault(candidate => candidate.RoomCharacterId == characterId);
        }
        return channel?.StartRoomGameAsync() ?? Task.CompletedTask;
    }

    internal Task SaveActivityProgressAsync(long characterId)
    {
        GameClient? client;
        lock (_lock) _gameClientsByCharacterId.TryGetValue(characterId, out client);
        return client?.SaveActivityProgressAsync(characterId) ?? Task.CompletedTask;
    }
}
