using System.Globalization;

namespace AvatarStar.Server.Game;

internal sealed partial class PlayerStore
{
    internal bool TryGetPlayer(long characterId, out PlayerState player)
    {
        player = null!;
        if (characterId is <= 0 or > int.MaxValue) return false;
        lock (_lock)
        {
            return _players.TryGetValue((int)characterId, out player!);
        }
    }

    public sealed partial class PlayerState
    {
        internal const int VentureFitnessMax = 100;
        internal const int ParkRewardGold = 500;
        internal static readonly TimeSpan ParkRewardTime = TimeSpan.FromMinutes(30);
        internal const string VentureTicket = "ticket_complementarity";
        internal const int QuestAccepted = 1;
        internal const int QuestComplete = 2;
        internal const int QuestClaimed = 4;

        private int _ventureFitness = VentureFitnessMax;
        private string _parkDay = string.Empty;
        private long _parkTicks;
        private bool _parkClaimed;
        private readonly Dictionary<object, DateTimeOffset> _parkVisits = new();
        private Dictionary<string, int> _lobbyQuests = new();

        internal int VentureFitness { get { lock (_stateLock) return _ventureFitness; } }

        internal bool TryRefillVentureFitness()
        {
            lock (_stateLock)
            {
                if (_ventureFitness >= VentureFitnessMax || !TryConsumeStorageResource(3, VentureTicket, 1))
                    return false;

                _ventureFitness = Math.Min(VentureFitnessMax, _ventureFitness + 20);
                return true;
            }
        }

        internal static bool TryPayVentureFitness(IReadOnlyList<PlayerState> party, int cost)
        {
            var paid = new List<PlayerState>();
            foreach (var member in party)
            {
                lock (member._stateLock)
                {
                    if (member._ventureFitness >= cost)
                    {
                        member._ventureFitness -= cost;
                        paid.Add(member);
                        continue;
                    }
                }

                RestoreVentureFitness(paid, cost);
                return false;
            }
            return true;
        }

        private static void RestoreVentureFitness(IEnumerable<PlayerState> party, int cost)
        {
            foreach (var member in party)
            {
                lock (member._stateLock)
                    member._ventureFitness = Math.Min(VentureFitnessMax, member._ventureFitness + cost);
            }
        }

        internal void SetParkPresence(object visit, bool present, DateTimeOffset now)
        {
            lock (_stateLock)
            {
                EnsureParkDayNoLock(now);
                _parkTicks = GetParkTicksNoLock(now);
                foreach (var active in _parkVisits.Keys.ToArray()) _parkVisits[active] = now;
                if (present) _parkVisits[visit] = now;
                else _parkVisits.Remove(visit);
            }
        }

        internal (int Minutes, bool InPark, bool Claimed) GetParkStatus(DateTimeOffset now)
        {
            lock (_stateLock)
            {
                EnsureParkDayNoLock(now);
                return ((int)TimeSpan.FromTicks(GetParkTicksNoLock(now)).TotalMinutes, _parkVisits.Count > 0, _parkClaimed);
            }
        }

        internal bool TryClaimParkReward(DateTimeOffset now)
        {
            lock (_stateLock)
            {
                EnsureParkDayNoLock(now);
                if (_parkClaimed || GetParkTicksNoLock(now) < ParkRewardTime.Ticks) return false;
                _parkClaimed = true;
                Gp = (int)Math.Min(int.MaxValue, (long)Gp + ParkRewardGold);
                return true;
            }
        }

        private void EnsureParkDayNoLock(DateTimeOffset now)
        {
            var local = now.ToOffset(TimeSpan.FromHours(8));
            var day = local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (day == _parkDay) return;
            _parkDay = day;
            _parkTicks = 0;
            _parkClaimed = false;
            var midnight = new DateTimeOffset(local.Date, local.Offset);
            foreach (var active in _parkVisits.Keys.ToArray())
                if (_parkVisits[active] < midnight) _parkVisits[active] = midnight;
        }

        private long GetParkTicksNoLock(DateTimeOffset now) => Math.Min(ParkRewardTime.Ticks,
            _parkTicks + (_parkVisits.Count == 0 ? 0 : Math.Max(0, (now - _parkVisits.Values.Min()).Ticks)));

        internal Dictionary<string, int> GetLobbyQuests()
        {
            lock (_stateLock) return new(_lobbyQuests);
        }

        internal bool TryAcceptLobbyQuest(string id)
        {
            lock (_stateLock)
            {
                return _lobbyQuests.Count(pair => pair.Value != QuestClaimed) < 20 &&
                    _lobbyQuests.TryAdd(id, QuestAccepted);
            }
        }

        internal bool CompleteLobbyQuest(string id)
        {
            lock (_stateLock)
            {
                if (_lobbyQuests.GetValueOrDefault(id) != QuestAccepted) return false;
                _lobbyQuests[id] = QuestComplete;
                return true;
            }
        }

        internal bool TryGiveUpLobbyQuest(string id)
        {
            lock (_stateLock) return _lobbyQuests.GetValueOrDefault(id) != QuestClaimed && _lobbyQuests.Remove(id);
        }

        internal bool TryClaimLobbyQuest(string id, Func<bool> grant)
        {
            lock (_stateLock)
            {
                if (_lobbyQuests.GetValueOrDefault(id) != QuestComplete || !grant()) return false;
                _lobbyQuests[id] = QuestClaimed;
                return true;
            }
        }
    }
}
