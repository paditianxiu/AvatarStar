namespace AvatarStar.Server.Game;

internal sealed class ProfessionSkillCasts
{
    private readonly object _lock = new();
    private int _generation;
    private readonly Dictionary<int, long> _readyAt = new();
    private readonly Dictionary<byte, (int SkillId, long Until)> _pending = new();

    internal int Generation => Volatile.Read(ref _generation);

    internal bool TryActivate(SkillDefinition skill, int level, byte slot, long now)
    {
        lock (_lock)
        {
            if (_readyAt.GetValueOrDefault(skill.Id, long.MinValue) > now) return false;
            var cooldown = skill.ResolveCooldown(level);
            if (cooldown > 0) _readyAt[skill.Id] = now + (long)(cooldown * 1000);
            if (skill.Id is 13 or 14) _pending[slot] = (skill.Id, now + 10_000);
            return true;
        }
    }

    internal bool TryRelease(int skillId, byte slot, long now)
    {
        lock (_lock)
        {
            if (!_pending.TryGetValue(slot, out var cast) || cast.SkillId != skillId) return false;
            _pending.Remove(slot);
            return cast.Until >= now;
        }
    }

    internal void ClearPending()
    {
        lock (_lock) _pending.Clear();
    }

    internal void Clear()
    {
        lock (_lock)
        {
            Interlocked.Increment(ref _generation);
            _readyAt.Clear();
            _pending.Clear();
        }
    }
}
