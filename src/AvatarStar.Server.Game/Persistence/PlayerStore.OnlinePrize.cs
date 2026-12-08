namespace AvatarStar.Server.Game;

internal sealed record OnlinePrizeProgress(DateOnly Day = default, int ClaimedTiers = 0, long OnlineMilliseconds = 0);

internal static class OnlinePrize
{
    internal const int Gold = 500_000;
    internal const int Coins = 100_000;
    internal const int Experience = 99_999;
    internal const string NotReady = "msgbox_common_online_hortation_07";
    internal const string Finished = "msgbox_common_online_hortation_05";
    internal static IReadOnlyList<int> Thresholds { get; } = [180, 900, 1800];
    internal static readonly TimeSpan DayOffset = TimeSpan.FromHours(8);
}

internal sealed partial class PlayerStore
{
    public sealed partial class PlayerState
    {
        private const int LegacyStarterCurrency = 99_999_999;
        private const int LegacyStarterMaterial = 999_999;
        private static readonly (string Resource, int Category)[] LegacyRefitMaterials =
        [
            ("wim_steel", 108), ("wim_composite", 110), ("intensify_luck", 3), ("intensify_translation", 6)
        ];

        public long TotalExp { get; private set; }
        private OnlinePrizeProgress _onlinePrize = new();
        private long _onlinePrizeUpdatedAt;
        private int _onlinePrizeSessions;

        private void RemoveLegacyStarterEconomy()
        {
            Gp = Math.Max(0, Math.Max(0, Gp) - LegacyStarterCurrency);
            Mb = Math.Max(0, Math.Max(0, Mb) - LegacyStarterCurrency);
            Tb = Math.Max(0, Math.Max(0, Tb) - LegacyStarterCurrency);

            if (!RewardFlags.Contains("starter_refit_materials_v1") || !Storages.TryGetValue(PropStorage, out var props))
                return;
            foreach (var (resource, category) in LegacyRefitMaterials)
            {
                var starter = props.Where(entry => entry.Value.Category == category && !IsBoundProp(entry.Value) &&
                        string.Equals(entry.Value.Resource, resource, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(entry => TryParsePidAsLong(entry.Value.Pid))
                    .FirstOrDefault();
                if (starter.Value is not { } stack) continue;
                var remaining = GetItemCountForConsume(stack) - LegacyStarterMaterial;
                if (remaining > 0) props[starter.Key] = WithConsumedCount(stack, remaining);
                else props.Remove(starter.Key);
            }
        }

        internal void BeginOnlinePrizeSession(DateTimeOffset now)
        {
            lock (_stateLock)
            {
                UpdateOnlinePrizeTime(now);
                _onlinePrizeSessions++;
            }
        }

        internal void EndOnlinePrizeSession(DateTimeOffset now)
        {
            lock (_stateLock)
            {
                UpdateOnlinePrizeTime(now);
                if (_onlinePrizeSessions > 0) _onlinePrizeSessions--;
            }
        }

        internal OnlinePrizeProgress GetOnlinePrizeSnapshot(DateTimeOffset now)
        {
            lock (_stateLock)
            {
                UpdateOnlinePrizeTime(now);
                return _onlinePrize;
            }
        }

        private void UpdateOnlinePrizeTime(DateTimeOffset now)
        {
            var local = now.ToOffset(OnlinePrize.DayOffset);
            var day = DateOnly.FromDateTime(local.DateTime);
            var midnight = new DateTimeOffset(local.Date, OnlinePrize.DayOffset).ToUnixTimeMilliseconds();
            var timestamp = now.ToUnixTimeMilliseconds();
            if (timestamp < _onlinePrizeUpdatedAt) return;
            if (_onlinePrize.Day != day) _onlinePrize = new OnlinePrizeProgress(day);
            if (_onlinePrizeSessions > 0)
            {
                var elapsed = Math.Max(0, timestamp - Math.Max(midnight, _onlinePrizeUpdatedAt));
                var limit = OnlinePrize.Thresholds[^1] * 1000L;
                _onlinePrize = _onlinePrize with { OnlineMilliseconds = Math.Min(limit, _onlinePrize.OnlineMilliseconds + elapsed) };
            }
            _onlinePrizeUpdatedAt = timestamp;
        }

        internal bool TryClaimOnlinePrize(DateTimeOffset now, out int tier, out string error)
        {
            lock (_stateLock)
            {
                UpdateOnlinePrizeTime(now);
                tier = _onlinePrize.ClaimedTiers + 1;
                error = OnlinePrize.Finished;
                if (tier > OnlinePrize.Thresholds.Count) return false;
                error = OnlinePrize.NotReady;
                if (_onlinePrizeSessions == 0 || _onlinePrize.OnlineMilliseconds < OnlinePrize.Thresholds[tier - 1] * 1000L)
                    return false;
                if (Gp > int.MaxValue - OnlinePrize.Gold || Mb > int.MaxValue - OnlinePrize.Coins ||
                    TotalExp > long.MaxValue - OnlinePrize.Experience)
                    return false;

                Gp += OnlinePrize.Gold;
                Mb += OnlinePrize.Coins;
                TotalExp += OnlinePrize.Experience;
                _onlinePrize = _onlinePrize with { ClaimedTiers = tier };
                error = string.Empty;
                return true;
            }
        }

        internal void RollbackOnlinePrize(DateTimeOffset claimedAt, int tier)
        {
            lock (_stateLock)
            {
                var day = DateOnly.FromDateTime(claimedAt.ToOffset(OnlinePrize.DayOffset).DateTime);
                if (_onlinePrize.Day == day && _onlinePrize.ClaimedTiers == tier)
                    _onlinePrize = _onlinePrize with { ClaimedTiers = tier - 1 };
                Gp -= OnlinePrize.Gold;
                Mb -= OnlinePrize.Coins;
                TotalExp -= OnlinePrize.Experience;
            }
        }

        internal (int Current, int Next, int Percent) GetOnlinePrizeExpBar()
        {
            // This server starts at level 30. Keep the reference client's full-level bar
            // while retaining every reward in the character's cumulative experience.
            const int full = 1500;
            return (full, full, 100);
        }
    }
}
