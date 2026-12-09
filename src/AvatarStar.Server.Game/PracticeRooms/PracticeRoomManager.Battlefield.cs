using AvatarStar.Server.Game.Config;

namespace AvatarStar.Server.Game;

internal sealed partial class PracticeRoomManager
{
    private sealed record BattlefieldEntry(CharacterInfo Character, byte Mode, DateTimeOffset Joined, int RoomId = 0);
    private readonly Dictionary<long, BattlefieldEntry> _battlefieldQueue = new();
    private static readonly TimeSpan BattlefieldFallbackDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan BattlefieldEntryTimeout = TimeSpan.FromSeconds(30);

    internal bool JoinBattlefieldQueue(CharacterInfo character, byte mode, DateTimeOffset now)
    {
        if (mode is not (0 or 1 or 2 or 3 or 4 or 8 or 11)) return false;
        lock (_lock)
        {
            PruneBattlefieldQueueNoLock(now);
            if (_roomChannelsByRoomId.Values.Any(channels => channels.Any(c => c.RoomCharacterId == character.Id)))
                return false;
            _battlefieldQueue.TryAdd(character.Id, new(character, mode, now));
            return true;
        }
    }

    internal void CancelBattlefieldQueue(long characterId)
    {
        lock (_lock) CancelBattlefieldQueueNoLock(characterId);
    }

    private void CancelBattlefieldQueueNoLock(long characterId)
    {
        if (!_battlefieldQueue.Remove(characterId, out var entry) || entry.RoomId == 0 ||
            !_roomsById.TryGetValue(entry.RoomId, out var room) || room.RoomState != 1) return;
        var otherPlayers = _battlefieldQueue.Values.Where(e => e.RoomId == entry.RoomId).ToArray();
        if (room.HostCharacterId != characterId)
        {
            room.RemoveMember(characterId);
            room.RefreshCurrentClientNum();
        }
        else if (!_roomChannelsByRoomId.ContainsKey(room.RoomId))
        {
            RemoveRoomNoLock(room.RoomId);
            foreach (var other in otherPlayers)
                _battlefieldQueue[other.Character.Id] = other with { RoomId = 0 };
        }
    }

    private void PruneBattlefieldQueueNoLock(DateTimeOffset now)
    {
        foreach (var entry in _battlefieldQueue.Values.Where(e => now - e.Joined > BattlefieldEntryTimeout).ToArray())
            CancelBattlefieldQueueNoLock(entry.Character.Id);
    }

    internal (int RoomUid, int Players, bool Queued) PollBattlefieldQueue(long characterId, DateTimeOffset now, SysAvatarPayloadConfig config)
    {
        lock (_lock)
        {
            PruneBattlefieldQueueNoLock(now);
            if (!_battlefieldQueue.TryGetValue(characterId, out var entry)) return default;
            if (entry.RoomId != 0 && _roomsById.TryGetValue(entry.RoomId, out var assignedRoom))
                return (assignedRoom.RoomUid, assignedRoom.CurrentClientNum, true);

            var partner = _battlefieldQueue.Values.Where(e => e.Character.Id != characterId && e.RoomId == 0 &&
                (e.Mode == 0 || entry.Mode == 0 || e.Mode == entry.Mode)).OrderBy(e => e.Joined).FirstOrDefault();
            if (partner is null && now - entry.Joined < BattlefieldFallbackDelay) return (0, 1, true);

            var mode = entry.Mode != 0 ? entry.Mode : partner?.Mode ?? 0;
            if (mode == 0) mode = 4;
            var maps = LobbyLevelCatalog.Levels.Where(e => e.GameType == mode && !e.Imported &&
                (partner is not null || AiNavigation.ForLevel(e.Id) is not null)).ToArray();
            if (maps.Length == 0)
            {
                // A solo match needs a map with AI navigation.
                if (partner is null) return (0, 1, true);
                _battlefieldQueue.Remove(characterId);
                return default;
            }

            var map = maps[Random.Shared.Next(maps.Length)];
            var host = entry.Character;
            var room = CreateOrReplaceRoom(new(host.Id, host.Name, "战场匹配", map.ShowName, false, string.Empty,
                map.Id, mode, 16, 0, true, false, 0, true, 0, host.Level, host.Occupation, 0, 0, 0));
            room.AutoStartOnHostJoin = true;
            room.IsBattlefieldMatch = true;
            if (partner is not null)
            {
                var other = partner.Character;
                if (room.TryUpsertMember(new(other.Id, other.Name, other.Level, other.Occupation, 0, 0, 0), out var member))
                    member.SlotIndex = 9;
                _battlefieldQueue[other.Id] = partner with { RoomId = room.RoomId, Joined = now };
            }
            else if (!ManageBots(room.RoomUid, host.Id, 1, 0, 1, false, config, out _))
            {
                RemoveRoomNoLock(room.RoomId);
                return (0, 1, true);
            }
            room.RefreshCurrentClientNum();
            _battlefieldQueue[characterId] = entry with { RoomId = room.RoomId, Joined = now };
            return (room.RoomUid, room.CurrentClientNum, true);
        }
    }

    internal bool TryAuthorizeBattlefieldRoom(PracticeRoomSession room, long characterId)
    {
        lock (_lock) return !room.IsBattlefieldMatch || room.Members.Any(member => member.CharacterId == characterId);
    }

    internal PracticeRoomChannelProtocol? ResolveAutoStartChannel(PracticeRoomSession room)
    {
        lock (_lock)
        {
            if (!room.AutoStartOnHostJoin || room.RoomState != 1 ||
                !_roomChannelsByRoomId.TryGetValue(room.RoomId, out var channels) ||
                room.Members.Any(member => !_botPlayers.ContainsKey(member.CharacterId) &&
                    !channels.Any(channel => channel.RoomCharacterId == member.CharacterId))) return null;
            var host = channels.FirstOrDefault(channel => channel.RoomCharacterId == room.HostCharacterId);
            if (host is null) return null;
            room.AutoStartOnHostJoin = false;
            if (room.IsBattlefieldMatch)
                foreach (var member in room.Members) _battlefieldQueue.Remove(member.CharacterId);
            return host;
        }
    }
}
