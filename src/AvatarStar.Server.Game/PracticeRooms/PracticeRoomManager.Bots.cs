using System.Numerics;
using AvatarStar.Server.Game.Config;
using Serilog;

namespace AvatarStar.Server.Game;

internal sealed partial class PracticeRoomManager
{
    private const int BotStepMilliseconds = 100;
    private const int BotCombatStepMilliseconds = 10;
    private const float BotSightDistance = 48f;
    private const int BotReactionMilliseconds = 650;
    private const int BotAimUpdateMilliseconds = 300;
    private const float BotAimErrorDegrees = 4.5f;
    private const string MissingNavigationMessage = "此地图缺少可用导航，暂时无法添加 AI 玩家";
    private readonly Dictionary<int, List<RoomBot>> _botsByRoom = new();
    private readonly Dictionary<long, PlayerStore.PlayerState> _botPlayers = new();
    private readonly Dictionary<int, CancellationTokenSource> _botLoops = new();
    private readonly HashSet<PracticeRoomChannelProtocol> _botReadyChannels = [];
    private int _nextBotId = 1_500_000_000;

    // StateLobby.GetSelfRoomInfo().RoomUid contains the channel's RoomId; the lobby
    // browser uses the packed token/id value. Both are valid client identifiers.
    internal bool TryGetAiRoom(int clientRoomUid, out PracticeRoomSession room)
    {
        lock (_lock)
            return TryGetByRoomUid(clientRoomUid, out room!) || _roomsById.TryGetValue(clientRoomUid, out room!);
    }

    internal PlayerStore.PlayerState? GetBotPlayer(long characterId)
    {
        lock (_lock) return _botPlayers.GetValueOrDefault(characterId);
    }

    internal GamePosition? GetBattleRoomSpawn(int roomId, long characterId)
    {
        lock (_lock)
        {
            if (!_roomsById.TryGetValue(roomId, out var room) || room.GameType == LobbyLevelCatalog.BossGameType)
                return null;
            var member = room.Members.FirstOrDefault(m => m.CharacterId == characterId);
            if (member is not { SlotIndex: >= 1 and <= 16 } || AiNavigation.ForLevel(room.LevelId) is not { } nav)
                return null;

            if (room.GameType == LobbyLevelCatalog.ParkGameType)
            {
                // The reference server uses (0,6,0). Snap to LEVEL52's walkable collision surface.
                return BotPosition(nav.Points[nav.Nearest(new Vector3(0, 6, 0))], 0);
            }

            var team = ResolveGameTeamId(member);
            var ordinal = (member.SlotIndex - 1) % 8;
            return BotPosition(nav.Points[nav.Spawn(team, ordinal)], team == 0 ? 0 : MathF.PI);
        }
    }

    private static bool CanUseRoomBots(long levelId, byte gameType) => gameType != LobbyLevelCatalog.BossGameType &&
        (levelId == 0 ? GetRandomLevelChoices(gameType, requireNavigation: true).Length > 0 : AiNavigation.HasLevel(levelId));

    private void RemoveRoomBotNoLock(PracticeRoomSession room, List<RoomBot> bots, RoomBot bot)
    {
        var characterId = bot.Player.Character.Id;
        room.RemoveMember(characterId);
        bots.Remove(bot);
        _botPlayers.Remove(characterId);
        if (_gamePlayersByRoomId.TryGetValue(room.RoomId, out var players)) players.Remove(bot.Uid);
        if (_gameMovementByRoomId.TryGetValue(room.RoomId, out var movement)) movement.Remove(bot.Uid);
    }

    private void ResizeRoomBotsNoLock(PracticeRoomSession room, int capacity, long levelId, byte gameType)
    {
        if (!_botsByRoom.TryGetValue(room.RoomId, out var bots) || bots.Count == 0) return;
        var slotsPerTeam = Math.Clamp(capacity / 2, 1, 8);
        var supported = CanUseRoomBots(levelId, gameType);
        foreach (var member in room.Members.OrderByDescending(m => (m.SlotIndex - 1) % 8).ToArray())
        {
            if (!_botPlayers.ContainsKey(member.CharacterId)) continue;
            if (!supported || room.Members.Count > capacity ||
                (capacity < (room.MaxClientNum == 0 ? 16 : room.MaxClientNum) && (member.SlotIndex - 1) % 8 >= slotsPerTeam))
            {
                var bot = bots.Single(b => b.Player.Character.Id == member.CharacterId);
                RemoveRoomBotNoLock(room, bots, bot);
            }
        }
    }

    internal bool ManageBots(int roomUid, long actorId, int team, int occupation, int count, bool remove,
        SysAvatarPayloadConfig config, out string message)
    {
        lock (_lock)
        {
            message = "参数无效";
            if (team is < 0 or > 1 || occupation is < 0 or > 4 || count is < 1 or > 8) return false;
            if (!TryGetAiRoom(roomUid, out var room)) { message = "房间已关闭"; return false; }
            if (actorId != room.HostCharacterId) { message = "只有房主可以管理 AI 玩家"; return false; }
            if (room.RoomState != 1) { message = "请在开始比赛前管理 AI 玩家"; return false; }
            if (room.GameType == LobbyLevelCatalog.BossGameType) { message = "远征模式暂不支持房间 AI"; return false; }
            _botsByRoom.TryGetValue(room.RoomId, out var bots);
            if (remove)
            {
                var removed = 0;
                foreach (var bot in (bots ?? []).ToArray())
                {
                    var member = room.Members.FirstOrDefault(m => m.CharacterId == bot.Player.Character.Id);
                    if (member is null || (member.SlotIndex - 1) / 8 != team) continue;
                    RemoveRoomBotNoLock(room, bots!, bot);
                    removed++;
                }
                room.RefreshCurrentClientNum();
                if (removed > 0) QueueLobbyRoomListUpdateNoLock();
                message = $"已移除 {removed} 名 AI 玩家";
                return true;
            }
            if (!CanUseRoomBots(room.LevelId, room.GameType))
            { message = MissingNavigationMessage; return false; }
            var slots = Enumerable.Range(team * 8 + 1, 8).Select(i => (byte)i)
                .Where(i => room.Members.All(m => m.SlotIndex != i)).Take(count).ToArray();
            if (slots.Length != count || room.Members.Count + count > (room.MaxClientNum == 0 ? 16 : room.MaxClientNum))
            { message = "队伍位置或房间人数不足，请减少数量"; return false; }
            if (!AddBotsNoLock(room, slots.Select(slot => (slot, occupation)).ToArray(), config, out message)) return false;
            message = $"已向{(team == 0 ? "红" : "蓝")}队添加 {count} 名 AI 玩家"; return true;
        }
    }

    internal bool FillRoomWithBots(int roomUid, long actorId, SysAvatarPayloadConfig config, out string message)
    {
        lock (_lock)
        {
            if (!TryGetAiRoom(roomUid, out var room)) { message = "房间已关闭"; return false; }
            if (actorId != room.HostCharacterId) { message = "只有房主可以管理 AI 玩家"; return false; }
            if (room.RoomState != 1) { message = "请在开始比赛前管理 AI 玩家"; return false; }
            if (room.GameType == LobbyLevelCatalog.BossGameType) { message = "远征模式暂不支持房间 AI"; return false; }
            if (!CanUseRoomBots(room.LevelId, room.GameType))
            { message = MissingNavigationMessage; return false; }
            var occupied = room.Members.Select(m => m.SlotIndex).ToHashSet();
            var free = new[] { new Queue<byte>(), new Queue<byte>() };
            for (byte slot = 1; slot <= 16; slot++)
                if (!occupied.Contains(slot)) free[(slot - 1) / 8].Enqueue(slot);
            var remaining = Math.Max(0, (room.MaxClientNum == 0 ? 16 : room.MaxClientNum) - room.Members.Count);
            var placements = new List<(byte Slot, int Occupation)>();
            while (remaining-- > 0 && (free[0].Count > 0 || free[1].Count > 0))
            {
                // Fill the smaller team first; ties vary while every existing member stays put.
                var team = free[0].Count == free[1].Count ? Random.Shared.Next(2) : free[0].Count > free[1].Count ? 0 : 1;
                placements.Add((free[team].Dequeue(), Random.Shared.Next(5)));
            }
            if (placements.Count == 0) { message = "房间已满，无需添加 AI"; return true; }
            if (!AddBotsNoLock(room, placements, config, out message)) return false;
            var red = placements.Count(p => p.Slot <= 8);
            message = $"已随机填满：红队新增 {red} 名，蓝队新增 {placements.Count - red} 名 AI";
            return true;
        }
    }

    private bool AddBotsNoLock(PracticeRoomSession room, IReadOnlyList<(byte Slot, int Occupation)> placements,
        SysAvatarPayloadConfig config, out string message)
    {
        // Prepare every model/loadout before adding any member, so failed fills remain atomic.
        var additions = new List<(byte Slot, RoomBot Bot)>();
        try
        {
            foreach (var placement in placements)
                additions.Add((placement.Slot, new RoomBot(AiPlayerFactory.Create(_nextBotId++, placement.Occupation, config, Random.Shared))));
        }
        catch (InvalidOperationException ex) { message = ex.Message; return false; }
        if (!_botsByRoom.TryGetValue(room.RoomId, out var bots)) _botsByRoom[room.RoomId] = bots = [];
        foreach (var (slot, bot) in additions)
        {
            var character = bot.Player.Character;
            if (!room.TryUpsertMember(new(character.Id, character.Name, character.Level, character.Occupation, 0, 0, 0), out var member))
                throw new InvalidOperationException("Prevalidated bot capacity changed");
            member.SlotIndex = slot; member.Ready = true;
            bots.Add(bot); _botPlayers.Add(character.Id, bot.Player);
        }
        room.RefreshCurrentClientNum();
        QueueLobbyRoomListUpdateNoLock();
        message = string.Empty;
        return true;
    }

    private bool PrepareBotsNoLock(PracticeRoomSession room)
    {
        if (!_botsByRoom.TryGetValue(room.RoomId, out var bots) || bots.Count == 0) return true;
        var nav = AiNavigation.ForLevel(room.LevelId);
        if (nav is null || room.GameType == LobbyLevelCatalog.BossGameType) return false;
        StopBotsNoLock(room.RoomId);
        if (_gameChannelsByRoomId.TryGetValue(room.RoomId, out var currentChannels))
            foreach (var channel in currentChannels.Keys) _botReadyChannels.Remove(channel);
        if (!_gamePlayersByRoomId.TryGetValue(room.RoomId, out var players)) _gamePlayersByRoomId[room.RoomId] = players = [];
        foreach (var bot in bots) if (bot.Uid != 0) players.Remove(bot.Uid);
        var reservedSpawns = room.Members.Where(m => !_botPlayers.ContainsKey(m.CharacterId) && m.SlotIndex <= 16)
            .Select(m => nav.Points[nav.Spawn((byte)((m.SlotIndex - 1) / 8), (m.SlotIndex - 1) % 8)]).ToList();
        byte uid = 128;
        foreach (var bot in bots)
        {
            while (players.ContainsKey(uid)) uid++;
            bot.Uid = uid++;
            var member = room.Members.Single(m => m.CharacterId == bot.Player.Character.Id);
            var team = (byte)((member.SlotIndex - 1) / 8);
            var runtime = new GamePlayerRuntime(bot.Uid, member.CharacterId, member.CharacterName)
            { TeamId = team };
            players.Add(bot.Uid, runtime);
            ConfigureBattlePlayer(room.RoomId, bot.Uid, team, bot.Player);
            bot.SpawnOrdinal = (member.SlotIndex - 1) % 8;
            ResetBotNoLock(bot, runtime, nav, bot.SpawnOrdinal, reservedSpawns);
            reservedSpawns.Add(BotWorld(runtime.LastPosition!.Value));
        }
        return true;
    }

    private static short EncodeBotAngle(float radians) => (short)MathF.Round(radians * FacingRawAngleScale);

    // Native CharacterRotation is ZXY: signed pitch X, signed yaw Y. In world
    // coordinates the client's forward axis is -Z, and positive yaw turns toward -X.
    private static GamePosition BotPosition(Vector3 position, float yaw, float pitch = 0) => new(
        (short)Math.Clamp(position.X * 256, short.MinValue, short.MaxValue),
        (short)Math.Clamp(position.Y * 256, short.MinValue, short.MaxValue),
        (short)Math.Clamp(position.Z * 256, short.MinValue, short.MaxValue),
        EncodeBotAngle(yaw), EncodeBotAngle(pitch), EncodeBotAngle(-yaw), DateTimeOffset.UtcNow);

    private static Vector3 BotWorld(GamePosition p) => new(p.XRaw / 256f, p.YRaw / 256f, p.ZRaw / 256f);

    private static void ResetBotNoLock(RoomBot bot, GamePlayerRuntime runtime, AiNavigation nav, int ordinal,
        IReadOnlyList<Vector3>? occupied = null)
    {
        bot.Node = nav.Spawn(runtime.TeamId, ordinal);
        if (occupied is { Count: > 0 })
        {
            var home = nav.Points[bot.Node];
            bot.Node = nav.Nearby(home, 12, bot.Node).OrderBy(n =>
                Vector3.DistanceSquared(nav.Points[n], home) + AiSteering.Crowding(nav.Points[n], occupied) * 100).FirstOrDefault(bot.Node);
        }
        bot.Route.Clear(); bot.Target = 0; bot.Goal = -1; bot.BlockedTicks = 0; bot.MovementTimeRemainder = 0;
        bot.AimPoint = null;
        bot.Slot = 0; bot.Ammo.Clear(); bot.NextShot = Environment.TickCount64 + 1200;
        bot.NextPlan = 0; bot.ReloadUntil = 0; bot.NextTarget = 0; bot.NextFlank = 0;
        runtime.LastPosition = BotPosition(nav.Points[bot.Node], runtime.TeamId == 0 ? 0 : MathF.PI);
        bot.LastMovementAt = null;
        runtime.ActiveBlastMotion = null;
        runtime.LastShoot = null;
    }

    internal async Task ActivateBotsAsync(int roomId, PracticeRoomChannelProtocol channel)
    {
        (long Id, byte Uid)[] bots;
        PracticeRoomSession room;
        lock (_lock)
        {
            if (!_roomsById.TryGetValue(roomId, out room!) || room.RoomState != 2 || room.Scores.Result is not null ||
                !_botsByRoom.TryGetValue(roomId, out var list) || !_botReadyChannels.Add(channel)) return;
            bots = list.Select(b => ((long)b.Player.Character.Id, b.Uid)).ToArray();
        }
        foreach (var bot in bots)
        {
            await channel.SendRemoteGamePlayerRespawnAsync(room, bot.Id, bot.Uid, "ai-initial-spawn");
            var member = room.Members.Single(m => m.CharacterId == bot.Id);
            await channel.SendPacket107GamePlayerEnterAsync(bot.Uid, (byte)((member.SlotIndex - 1) / 8), "ai-ready");
        }
        lock (_lock)
        {
            if (!_roomsById.ContainsKey(roomId) || room.Scores.Result is not null || _botLoops.ContainsKey(roomId)) return;
            var cancellation = new CancellationTokenSource(); _botLoops.Add(roomId, cancellation);
            _ = RunBotsAsync(roomId, cancellation);
        }
    }

    private async Task RunBotsAsync(int roomId, CancellationTokenSource cancellation)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(BotCombatStepMilliseconds));
            var nextMovement = Environment.TickCount64 + BotStepMilliseconds;
            while (await timer.WaitForNextTickAsync(cancellation.Token))
            {
                BotFrame frame;
                PracticeRoomChannelProtocol[] targets;
                lock (_lock)
                {
                    if (!_roomsById.TryGetValue(roomId, out var room) || room.RoomState != 2 || room.Scores.Result is not null ||
                        !_gameChannelsByRoomId.TryGetValue(roomId, out var channels)) break;
                    targets = channels.Keys.Where(_botReadyChannels.Contains).ToArray();
                    if (targets.Length == 0) continue;
                    var now = Environment.TickCount64;
                    if (now >= nextMovement)
                    {
                        nextMovement += BotStepMilliseconds;
                        if (nextMovement <= now) nextMovement = now + BotStepMilliseconds;
                        frame = StepBotsNoLock(room, now);
                    }
                    else
                    {
                        frame = new BotFrame();
                        frame.Combat.Generation = room.Scores.Generation;
                        StepBotCombatNoLock(room, now, frame);
                    }
                }
                if (frame.Moves.Count + frame.Switches.Count + frame.Shots.Count + frame.Reloads.Count != 0)
                    await BroadcastBotFrameAsync(roomId, frame, targets);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.Error(ex, "AI loop failed in room {RoomId}", roomId); }
        finally
        {
            lock (_lock) if (_botLoops.GetValueOrDefault(roomId) == cancellation) _botLoops.Remove(roomId);
            cancellation.Dispose();
        }
    }

    private async Task BroadcastBotFrameAsync(int roomId, BotFrame frame, PracticeRoomChannelProtocol[] targets)
    {
        PracticeRoomSession room;
        lock (_lock)
            if (!_roomsById.TryGetValue(roomId, out room!)) return;

        // Serialize AI movement writes with blast samples. A navigation frame computed
        // before an impact may have been waiting for a client connection to drain.
        await room.BotMovementGate.WaitAsync();
        try
        {
            GameMovementDelta[] moves;
            lock (_lock)
            {
                if (!_roomsById.TryGetValue(roomId, out var current) || !ReferenceEquals(room, current) ||
                    room.Scores.EndAnnounced || frame.Combat.Generation != room.Scores.Generation ||
                    room.Scores.Result is not null && !ReferenceEquals(frame.Combat.MatchResult, room.Scores.Result) ||
                    !_gamePlayersByRoomId.TryGetValue(roomId, out var players)) return;
                moves = frame.Moves.Where(move => players.TryGetValue(move.Uid, out var actor) &&
                    actor.ActiveBlastMotion is null && actor.LastPosition?.LastSeenAt == move.LastSeenAt).ToArray();
            }
            foreach (var target in targets)
            {
                try { foreach (var move in moves) await target.SendPacket110GameMovementAsync(move); }
                catch { UnregisterGameChannel(roomId, target, out _); }
            }
        }
        finally { room.BotMovementGate.Release(); }

        foreach (var target in targets)
        {
            try
            {
                foreach (var (uid, slotZeroBased) in frame.Switches)
                    await target.SendPacket128RemoteWeaponSlotAsync(uid, slotZeroBased, "ai-switch");
                foreach (var shot in frame.Shots.Where(s => !frame.Combat.Damage.Any(d => d.WeaponHit?.Shot == s)))
                    await target.SendPacket113RemoteShootAsync(shot);
            }
            catch { UnregisterGameChannel(roomId, target, out _); }
        }
        if (frame.Combat.Damage.Count > 0) await BroadcastSamuraiCombatAsync(roomId, frame.Combat);
        foreach (var projectile in frame.Projectiles) _ = ResolveBotProjectileAsync(projectile);
        foreach (var bolt in frame.CrossbowHits) _ = ResolveCrossbowHitAsync(bolt);
        if (frame.Reloads.Count == 0) return;
        foreach (var target in targets)
        {
            try { foreach (var uid in frame.Reloads) await target.SendPacket117RemoteReloadActionAsync(uid); }
            catch { UnregisterGameChannel(roomId, target, out _); }
        }
    }

    private BotFrame StepBotsNoLock(PracticeRoomSession room, long now)
    {
        var frame = new BotFrame();
        frame.Combat.Generation = room.Scores.Generation;
        if (room.Scores.Result is not null) return frame;
        if (!_botsByRoom.TryGetValue(room.RoomId, out var bots) || !_gamePlayersByRoomId.TryGetValue(room.RoomId, out var players)) return frame;
        var nav = AiNavigation.ForLevel(room.LevelId)!;
        var readyHumans = _gameChannelsByRoomId.GetValueOrDefault(room.RoomId)?
            .Where(p => _botReadyChannels.Contains(p.Key)).Select(p => p.Value).ToHashSet() ?? [];
        // Rotate movement priority so the same actor does not always claim a narrow doorway first.
        var rotation = bots.Count == 0 ? 0 : (int)(now / 100 % bots.Count);
        foreach (var bot in bots.Skip(rotation).Concat(bots.Take(rotation)))
        {
            if (room.Scores.Result is not null) break;
            if (!players.TryGetValue(bot.Uid, out var actor) || actor.CurrentHealth <= 0 ||
                actor.ActiveBlastMotion is not null || actor.LastPosition is not { } pose) continue;
            var position = BotWorld(pose);
            var muzzle = position + Vector3.UnitY * 1.3f;
            var enemies = players.Values.Where(p => p.CurrentHealth > 0 && p.TeamId < 2 && p.TeamId != actor.TeamId &&
                p.LastPosition is { } enemyPose && (readyHumans.Contains(p.Uid) || _botPlayers.ContainsKey(p.CharacterId)) &&
                Vector3.DistanceSquared(position, BotWorld(enemyPose)) <= BotSightDistance * BotSightDistance &&
                nav.Visible(muzzle, BotWorld(enemyPose) + Vector3.UnitY * 1.2f)).ToArray();
            var target = enemies.FirstOrDefault(p => p.Uid == bot.Target);
            if (target is null || now >= bot.NextTarget)
            {
                target = enemies.MinBy(p => Vector3.Distance(position, BotWorld(p.LastPosition!.Value)) +
                    bots.Count(b => b != bot && b.Target == p.Uid) * 8 + AiSteering.Noise(bot.Seed, p.Uid, 0) * 5 -
                    (p.Uid == bot.Target ? 4 : 0));
                bot.NextTarget = now + bot.Random.Next(1200, 2400);
            }
            var occupied = players.Values.Where(p => p.Uid != bot.Uid && p.CurrentHealth > 0 && p.LastPosition.HasValue)
                .Select(p => BotWorld(p.LastPosition!.Value)).ToArray();
            var targetPosition = target?.LastPosition is { } tp ? BotWorld(tp) : position;
            var distance = target is null ? float.PositiveInfinity : Vector3.Distance(position, targetPosition);
            if (bot.Target != (target?.Uid ?? 0))
            {
                bot.Target = target?.Uid ?? 0;
                bot.AimPoint = null;
                bot.NextShot = Math.Max(bot.NextShot, now + BotReactionMilliseconds);
                // Replan once the current baked edge is completed.
                bot.NextPlan = now;
            }
            var weapon = target is null
                ? bot.Weapons.FirstOrDefault(w => w.Item.Slot == bot.Slot) ?? bot.Weapons[0]
                : bot.Weapons.MinBy(w => WeaponSuitability(w, distance))!;
            if (bot.Slot != weapon.Item.Slot && now >= bot.ReloadUntil)
            {
                bot.Slot = weapon.Item.Slot;
                // Packet 128 takes a zero-based index; 113 and loadout slots are one-based.
                // Sending 3 here selects equipment slot 4 and can activate a local skill.
                frame.Switches.Add((bot.Uid, (byte)(bot.Slot - 1)));
                bot.NextShot = Math.Max(bot.NextShot, now + 300);
            }
            if (now >= bot.NextPlan && bot.Route.Count == 0)
            {
                bot.Node = nav.Nearest(position);
                if (now >= bot.NextFlank)
                {
                    bot.FlankAngle += (bot.Random.NextSingle() * 2 - 1) * 2.2f;
                    bot.NextFlank = now + bot.Random.Next(4000, 7500);
                }
                var desired = actor.CurrentHealth < actor.MaxHealth * .3f ? Math.Min(weapon.Range * .85f, 22) : Math.Min(weapon.Range * bot.RangeBias, 15);
                // Reserve upcoming route positions as well as destinations, spreading traffic
                // before several bots enter the same corridor.
                var reservations = occupied.Concat(bots.Where(b => b != bot && b.Goal >= 0 &&
                    players.TryGetValue(b.Uid, out var other) && other.CurrentHealth > 0 && other.ActiveBlastMotion is null).SelectMany(b =>
                        b.Route.Take(6).Where((_, i) => i % 2 == 1).Append(b.Goal).Distinct().Select(n => nav.Points[n]))).ToArray();
                var routeSeed = bot.Random.Next(1, int.MaxValue);
                bot.Goal = target is null
                    ? AiSteering.SelectSearchGoal(nav, bot.Node, occupied)
                    : AiSteering.SelectGoal(nav, bot.Node, position, targetPosition,
                        desired, bot.FlankAngle, routeSeed, reservations);
                var path = nav.Path(bot.Node, bot.Goal, routeSeed, reservations);
                // Follow only baked edges, with no straight-line shortcut through obstacles.
                bot.Route = new Queue<int>(path.Where((n, i) => i != 0 || Vector3.Distance(position, nav.Points[n]) > .05f));
                bot.NextPlan = now + bot.Random.Next(1800, 3200);
            }
            var before = position;
            var budget = bot.Speed * (BotStepMilliseconds / 1000f);
            while (budget > 0 && bot.Route.TryPeek(out var next))
            {
                var delta = nav.Points[next] - position; var length = delta.Length();
                var reachedNode = length <= budget;
                var step = reachedNode ? nav.Points[next] : position + delta / length * budget;
                if (!AiSteering.CanMove(position, step, occupied))
                {
                    bot.BlockedTicks++;
                    if (bot.BlockedTicks >= 3)
                    {
                        // At a node sidestep along another baked edge; mid-edge yield back to its start.
                        var alternatives = Vector3.Distance(position, nav.Points[bot.Node]) < .08f
                            ? nav.Edges[bot.Node] : new[] { bot.Node };
                        var detour = alternatives.Where(n => AiSteering.CanMove(position, nav.Points[n], occupied))
                            .OrderBy(n => AiSteering.Crowding(nav.Points[n], occupied) * 4 +
                                bot.Random.NextSingle()).Select(n => (int?)n).FirstOrDefault();
                        bot.Route.Clear(); bot.Goal = -1;
                        if (detour.HasValue) bot.Route.Enqueue(detour.Value);
                        bot.NextPlan = now + bot.Random.Next(250, 650);
                        bot.BlockedTicks = 0;
                    }
                    break;
                }
                bot.BlockedTicks = 0; position = step;
                if (reachedNode) { bot.Node = next; bot.Route.Dequeue(); budget -= length; }
                else budget = 0;
                // Re-evaluate pursuit at every reached node instead of following a stale enemy position.
                if (reachedNode && now >= bot.NextPlan && bot.Route.Count > 0)
                {
                    bot.Route.Clear();
                    break;
                }
            }
            var moved = position - before;
            var origin = position + Vector3.UnitY * 1.3f;
            var aim = targetPosition + Vector3.UnitY * 1.2f;
            var hasShotLine = target is not null && nav.Visible(origin, aim);
            if (!hasShotLine)
            {
                bot.AimPoint = null;
            }
            else if (bot.AimPoint is null || now >= bot.NextAimUpdate)
            {
                // Hold the same imperfect aim through a burst. A moving target can leave that spot
                // before the bot corrects its aim, and weapon spread still applies to each shot.
                var sightLine = aim - origin;
                var distanceToAim = sightLine.Length();
                bot.AimPoint = distanceToAim > .01f
                    ? origin + SampleBotSpread(sightLine / distanceToAim, BotAimErrorDegrees, bot.Random) * distanceToAim
                    : aim;
                bot.NextAimUpdate = now + BotAimUpdateMilliseconds;
            }
            var look = bot.AimPoint is { } aimPoint ? aimPoint - origin : moved;
            var lookHorizontal = new Vector2(look.X, look.Z).Length();
            var yaw = lookHorizontal > .02f ? MathF.Atan2(look.X, -look.Z) : (pose.YawRaw ?? 0) / FacingRawAngleScale;
            if (target is null && lookHorizontal <= .02f)
                yaw = MathF.IEEERemainder(yaw + .13f, MathF.Tau);
            var pitch = hasShotLine ? MathF.Atan2(look.Y, lookHorizontal) : 0f;
            var newPose = BotPosition(position, yaw, pitch);
            actor.LastPosition = newPose;
            // Native PS_OnGround. Without it, directional movement plays an airborne pose.
            var input = (byte)0x02;
            if (moved.LengthSquared() > .0001f)
            {
                var forward = new Vector3(MathF.Sin(yaw), 0, -MathF.Cos(yaw));
                var side = new Vector3(MathF.Cos(yaw), 0, MathF.Sin(yaw));
                var f = Vector3.Dot(moved, forward); var s = Vector3.Dot(moved, side);
                input |= Math.Abs(f) >= Math.Abs(s) ? (byte)(f >= 0 ? 0x10 : 0x20) : (byte)(s >= 0 ? 0x80 : 0x40);
            }
            frame.Moves.Add(BuildBotMovement(bot, newPose, input, now, BotStepMilliseconds));
        }
        StepBotCombatNoLock(room, now, frame);
        return frame;
    }

    private void StepBotCombatNoLock(PracticeRoomSession room, long now, BotFrame frame)
    {
        if (!_botsByRoom.TryGetValue(room.RoomId, out var bots) ||
            !_gamePlayersByRoomId.TryGetValue(room.RoomId, out var players)) return;
        var nav = AiNavigation.ForLevel(room.LevelId)!;
        foreach (var bot in bots)
        {
            if (room.Scores.Result is not null) break;
            if (now < bot.NextShot || now < bot.ReloadUntil || bot.Target == 0 ||
                !players.TryGetValue(bot.Uid, out var actor) || actor.CurrentHealth <= 0 ||
                actor.ActiveBlastMotion is not null || actor.LastPosition is not { } pose ||
                !players.TryGetValue(bot.Target, out var target) || target.CurrentHealth <= 0 ||
                !IsEnemyTeam(actor.TeamId, target.TeamId) || target.LastPosition is not { } targetPose ||
                !_botPlayers.ContainsKey(target.CharacterId) &&
                !(_gameChannelsByRoomId.GetValueOrDefault(room.RoomId)?.Any(entry =>
                    entry.Value == target.Uid && _botReadyChannels.Contains(entry.Key)) ?? false))
                continue;

            var weapon = bot.Weapons.FirstOrDefault(w => w.Item.Slot == bot.Slot);
            if (weapon is null || bot.AimPoint is not { } aimPoint) continue;
            var originY = (short)Math.Clamp(pose.YRaw + (int)(1.3f * 256), short.MinValue, short.MaxValue);
            var origin = new Vector3(pose.XRaw, originY, pose.ZRaw) / 256f;
            var feet = BotWorld(targetPose);
            var aim = feet + Vector3.UnitY * 1.2f;
            // The live target determines whether firing is allowed and whether the ray hits.
            // Its current position must not update the aim on every combat tick.
            var toAim = (weapon.Melee ? aim : aimPoint) - origin;
            if (Vector3.DistanceSquared(BotWorld(pose), feet) > weapon.Range * weapon.Range ||
                toAim.LengthSquared() < .0001f || !nav.Visible(origin, aim)) continue;

            var ammo = bot.Ammo.GetValueOrDefault(bot.Slot, weapon.Stats.AmmoOneClip);
            var aimDirection = Vector3.Normalize(toAim);
            var direction = weapon.Melee ? aimDirection : SampleBotSpread(aimDirection, weapon.Stats.ShotSpread, bot.Random);
            var shoot = new GameShootAction(bot.Uid, 0, bot.Slot, pose.XRaw, originY, pose.ZRaw,
                EncodeBotAngle(MathF.Asin(direction.Y)), EncodeBotAngle(MathF.Atan2(-direction.X, -direction.Z)),
                direction.X, direction.Y, direction.Z, DateTimeOffset.UtcNow);
            var projectileKind = weapon.ProjectileKind;
            if (projectileKind is { } kind)
            {
                var owner = new ExplosionOwner(room, room.Scores.Generation, bot.Uid, actor);
                var contact = ResolveExplosionAim(owner, shoot, origin, kind, weapon.Range, clientTargetUid: 0);
                if (kind.IsArrow() && players.TryGetValue(contact.TargetUid, out var blocker) &&
                    IsSameGameTeam(actor.TeamId, blocker.TeamId))
                {
                    // The arrow would stick to a teammate in front of the intended target.
                    bot.NextShot = now + BotStepMilliseconds;
                    continue;
                }
                if (kind != BlastKind.Rocket || !contact.Missed)
                {
                    var fuse = PracticeRoomChannelProtocol.ResolveProjectileFuse(weapon.Item, kind, origin, contact);
                    frame.Projectiles.Add(new(owner, weapon, kind, origin, contact, fuse, now));
                }
            }
            actor.LastShoot = shoot;
            frame.Shots.Add(shoot);
            // Keep the cadence through small timer rounding errors without firing a backlog after a pause.
            bot.NextShot = Math.Max(bot.NextShot, now - (BotCombatStepMilliseconds - 1)) + weapon.FireIntervalMs;
            if (!weapon.Melee && ammo <= 1)
            {
                bot.ReloadUntil = now + weapon.ReloadMs;
                bot.Ammo.Remove(bot.Slot);
                frame.Reloads.Add(bot.Uid);
            }
            else if (!weapon.Melee)
            {
                bot.Ammo[bot.Slot] = ammo - 1;
            }

            if (projectileKind.HasValue) continue;
            if (weapon.Crossbow)
            {
                var owner = new ExplosionOwner(room, room.Scores.Generation, bot.Uid, actor);
                if (PrepareCrossbowHitNoLock(owner, null, shoot, origin, direction, weapon.Damage, weapon.HitRule, players, now) is { } bolt)
                    frame.CrossbowHits.Add(bolt);
                continue;
            }

            var hits = weapon.Melee || BotRayHits(origin, direction, feet, weapon.Range, nav) ? 1 : 0;
            for (var pellet = 1; pellet < weapon.Stats.ShootBulletCount; pellet++)
            {
                var pelletDirection = SampleBotSpread(aimDirection, weapon.Stats.ShotSpread, bot.Random);
                if (BotRayHits(origin, pelletDirection, feet, weapon.Range, nav)) hits++;
            }
            if (hits > 0)
                ApplyCombatDamageNoLock(room, actor, target, (int)Math.Min(int.MaxValue, (long)weapon.Damage * hits), true,
                    null, frame.Combat, now, players, new GameWeaponHit(shoot, PlayShot: true), weapon.HitRule);
        }
    }

    private bool IsBotExplosionOwnerCurrentNoLock(ExplosionOwner owner) =>
        _roomsById.GetValueOrDefault(owner.Room.RoomId) == owner.Room && owner.Room.RoomState == 2 &&
        owner.Room.Scores.Generation == owner.Generation && owner.Room.Scores.Result is null &&
        _gameChannelsByRoomId.ContainsKey(owner.Room.RoomId) &&
        _gamePlayersByRoomId.GetValueOrDefault(owner.Room.RoomId)?.GetValueOrDefault(owner.Uid) is { } actor &&
        ReferenceEquals(actor, owner.PlayerIdentity) && _botPlayers.ContainsKey(actor.CharacterId);

    private async Task ResolveBotProjectileAsync(BotProjectile projectile)
    {
        try
        {
            var delay = projectile.LaunchedAt + (long)Math.Ceiling(projectile.Fuse * 1000d) - Environment.TickCount64;
            if (delay > 0) await Task.Delay((int)delay);
            var (owner, weapon, kind, origin, contact, fuse, _) = projectile;
            lock (_lock)
                if (!IsBotExplosionOwnerCurrentNoLock(owner)) return;

            var center = kind == BlastKind.Launcher
                ? PracticeRoomChannelProtocol.ResolveLauncherShellCenter(origin, contact.Direction, contact.Center,
                    AiNavigation.ForLevel(owner.Room.LevelId), fuse)
                : contact.Center;
            var blast = new WeaponExplosion(kind, weapon.Item.Slot, center, weapon.BlastRadius, contact.Direction,
                ReportedDisplacement: null, AttachedUid: kind.IsArrow() ? contact.TargetUid : (byte)0,
                ExcludeShooter: contact.Missed && kind != BlastKind.Launcher);
            await ApplyWeaponExplosionAsync(owner, source: null, blast, weapon.Damage, weapon.HitRule);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "AI projectile resolution failed in room {RoomId}, uid={Uid}, weapon={Weapon}",
                projectile.Owner.Room.RoomId, projectile.Owner.Uid, projectile.Weapon.Item.Resource);
        }
    }

    private sealed record BotProjectile(ExplosionOwner Owner, BotWeapon Weapon, BlastKind Kind, Vector3 Origin,
        ExplosionAim Contact, float Fuse, long LaunchedAt);

    internal static Vector3 SampleBotSpread(Vector3 forward, float spread, Random random)
    {
        if (spread <= 0f) return forward;
        // Sample a circular cone using the supplied half-angle in degrees.
        var axis = MathF.Abs(forward.Y) < .99f ? Vector3.UnitY : Vector3.UnitZ;
        var right = Vector3.Normalize(Vector3.Cross(forward, axis));
        var up = Vector3.Cross(right, forward);
        var angle = random.NextSingle() * MathF.Tau;
        var radius = MathF.Sqrt(random.NextSingle()) * MathF.Tan(Math.Clamp(spread, 0f, 89f) * (MathF.PI / 180f));
        return Vector3.Normalize(forward + radius * (MathF.Cos(angle) * right + MathF.Sin(angle) * up));
    }

    private static bool BotRayHits(Vector3 origin, Vector3 direction, Vector3 feet, float range, AiNavigation nav)
    {
        // Test a compact body volume so the generous tolerance for player reports does not erase bot spread.
        var hit = RayBodyContact(origin, direction, feet, .32f);
        return hit <= range && nav.Visible(origin, origin + hit * direction);
    }

    private static float RayBodyContact(Vector3 origin, Vector3 direction, Vector3 feet, float radius)
    {
        var hit = float.PositiveInfinity;
        for (var height = .35f; height <= 1.55f; height += .38f)
        {
            var toBody = feet + Vector3.UnitY * height - origin;
            var along = Vector3.Dot(toBody, direction);
            var lateralSquared = (toBody - along * direction).LengthSquared();
            if (lateralSquared > radius * radius) continue;
            var halfChord = MathF.Sqrt(radius * radius - lateralSquared);
            if (along + halfChord >= 0f) hit = MathF.Min(hit, MathF.Max(0f, along - halfChord));
        }
        return hit;
    }

    private static float WeaponSuitability(BotWeapon weapon, float distance)
    {
        var preference = weapon.Item.Subtype switch
        {
            6 or 13 => distance < 2.4f ? 0 : 100,
            4 or 15 => Math.Abs(distance - 7),
            2 or 12 or 16 => Math.Abs(distance - 25),
            11 or 14 => distance < 7 ? 80 : Math.Abs(distance - 20),
            _ => Math.Abs(distance - 14) + 1
        };
        return distance > weapon.Range ? preference + 200 : preference;
    }

    private sealed class BotWeapon(PlayerStore.PlayerState.GameLoadoutItem item)
    {
        internal PlayerStore.PlayerState.GameLoadoutItem Item { get; } = item;
        internal PracticeRoomChannelProtocol.GameWeaponRuntimeStats Stats { get; } = PracticeRoomChannelProtocol.ResolveGameWeaponRuntimeStats(item);
        internal GameDamageHitRule HitRule { get; } = PracticeRoomChannelProtocol.ResolveGameWeaponHitRule(item);
        internal bool Melee => HitRule.UseProximityHit;
        internal bool Crossbow => HitRule.WeaponSubtype == 16;
        internal float Range => Crossbow || HitRule.AllowServerHitWithoutClientTarget
            ? HitRule.MaxRange : WeaponUpgrades.NormalizeDistance(Stats.Range);
        internal int Damage { get; } = PracticeRoomChannelProtocol.ResolveGameWeaponDamage(item);
        internal BlastKind? ProjectileKind => HitRule.AllowServerHitWithoutClientTarget
            ? PracticeRoomChannelProtocol.ResolveProjectileBlastKind(Item) : null;
        internal float BlastRadius => ProjectileKind is { } kind
            ? PracticeRoomChannelProtocol.ResolveExplosionRadius(Item, kind) : 0f;
        internal long FireIntervalMs => (long)Math.Round(Stats.FireTime * 1000d);
        internal long ReloadMs => (long)Math.Round(Stats.CoolDown * 1000d);
    }

    private void StopBotsNoLock(int roomId)
    {
        if (_botLoops.Remove(roomId, out var loop)) loop.Cancel();
    }

    private void RemoveBotsNoLock(int roomId)
    {
        StopBotsNoLock(roomId);
        if (_gameChannelsByRoomId.TryGetValue(roomId, out var channels)) foreach (var channel in channels.Keys) _botReadyChannels.Remove(channel);
        if (_botsByRoom.Remove(roomId, out var bots)) foreach (var bot in bots) _botPlayers.Remove(bot.Player.Character.Id);
    }

    private static GameMovementDelta BuildBotMovement(RoomBot bot, GamePosition pose, byte input, long now, int stepMs)
    {
        // Packet 110 uses elapsed time in units of 1/255 s. Keep one clock across
        // navigation, takeoff, and landing so switching streams preserves interpolation.
        var milliseconds = bot.LastMovementAt is { } last ? Math.Clamp(now - last, 4, 1000) : stepMs;
        bot.LastMovementAt = now;
        bot.MovementTimeRemainder += (int)milliseconds * 255;
        var elapsed = (byte)(bot.MovementTimeRemainder / 1000);
        bot.MovementTimeRemainder %= 1000;
        // The optional word after position is ping. The facing fields carry orientation.
        var (flags, payload) = PracticeRoomChannelProtocol.BuildTeleportMovementPayload(pose with { YawRaw = null });
        return new(bot.Uid, elapsed, (byte)(flags | 1), [input, .. payload], pose.LastSeenAt);
    }

    private sealed class RoomBot(PlayerStore.PlayerState player)
    {
        internal PlayerStore.PlayerState Player { get; } = player;
        internal BotWeapon[] Weapons { get; } = player.GetGameLoadoutItems()
            .Where(w => w.ItemType == 2 && w.Slot <= 3).Select(w => new BotWeapon(w)).ToArray();
        internal byte Uid, Slot, Target;
        internal readonly int Seed = Random.Shared.Next(1, int.MaxValue);
        internal readonly Random Random = new(Random.Shared.Next());
        internal readonly float Speed = 3.7f + Random.Shared.NextSingle() * .8f;
        internal readonly float RangeBias = .48f + Random.Shared.NextSingle() * .24f;
        internal float FlankAngle = Random.Shared.NextSingle() * MathF.Tau;
        internal int Node, SpawnOrdinal, BlockedTicks, MovementTimeRemainder, Goal = -1;
        internal Vector3? AimPoint;
        internal long NextPlan, NextShot, ReloadUntil, NextTarget, NextFlank, NextAimUpdate;
        internal long? LastMovementAt;
        internal Queue<int> Route = new();
        internal Dictionary<byte, int> Ammo = [];
    }

    private sealed class BotFrame
    {
        internal List<GameMovementDelta> Moves { get; } = [];
        internal List<GameShootAction> Shots { get; } = [];
        internal List<BotProjectile> Projectiles { get; } = [];
        internal List<PendingCrossbowHit> CrossbowHits { get; } = [];
        internal List<(byte Uid, byte SlotZeroBased)> Switches { get; } = [];
        internal List<byte> Reloads { get; } = [];
        internal SamuraiCombatBatch Combat { get; } = new();
    }
}
