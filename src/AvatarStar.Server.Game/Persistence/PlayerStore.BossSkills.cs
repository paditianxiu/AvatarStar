namespace AvatarStar.Server.Game;

internal sealed partial class PlayerStore
{
    public sealed partial class PlayerState
    {
        private const int MasteryBookStorage = 3;
        private readonly Dictionary<int, BossMastery> _bossMastery = new();
        private int _activeBossSkillId;

        public int ActiveBossSkillId
        {
            get { lock (_stateLock) return _activeBossSkillId; }
        }

        public BossMastery GetBossMastery(int mapId)
        {
            lock (_stateLock) return _bossMastery.GetValueOrDefault(mapId) ?? new();
        }

        public (int ActiveSkillId, BossSkillDefinition[] Unlocked) GetBossSkills()
        {
            lock (_stateLock)
                return (_activeBossSkillId, BossSkillCatalog.Maps.Reverse().Where(IsBossSkillUnlocked).ToArray());
        }

        private bool IsBossSkillUnlocked(BossSkillDefinition skill) =>
            _bossMastery.GetValueOrDefault(skill.MapId)?.Level == BossSkillCatalog.MaxLevel;

        public bool TryActivateBossSkill(int skillId)
        {
            lock (_stateLock)
            {
                if (BossSkillCatalog.FindSkill(skillId) is not { } skill || !IsBossSkillUnlocked(skill)) return false;
                _activeBossSkillId = skillId;
                return true;
            }
        }

        public (BossMastery Mastery, long CommonBooks, long MapBooks) GetBossMasteryPanel(BossSkillDefinition skill)
        {
            lock (_stateLock)
                return (GetBossMastery(skill.MapId), CountMasteryBooks(BossSkillCatalog.CommonBookResource),
                    CountMasteryBooks(skill.BookResource));
        }

        private long CountMasteryBooks(string resource) => GetStorageResourceCount(MasteryBookStorage, resource);

        public bool TryChangeBossMastery(BossSkillDefinition skill, int state)
        {
            lock (_stateLock)
            {
                var mastery = GetBossMastery(skill.MapId);
                if (state is 1 or 2)
                {
                    var total = mastery.Attack + mastery.Defend;
                    _bossMastery[skill.MapId] = mastery with
                    {
                        Attack = state == 1 ? total : 0,
                        Defend = state == 2 ? total : 0
                    };
                    return true;
                }

                var cost = skill.GetUpgradeCost(mastery.Level);
                var bookCount = skill.BooksPerUpgrade;
                if (state != 0 || mastery.Level >= BossSkillCatalog.MaxLevel || Gp < cost ||
                    CountMasteryBooks(BossSkillCatalog.CommonBookResource) < bookCount ||
                    CountMasteryBooks(skill.BookResource) < bookCount)
                    return false;

                TryConsumeStorageResource(MasteryBookStorage, BossSkillCatalog.CommonBookResource, bookCount);
                TryConsumeStorageResource(MasteryBookStorage, skill.BookResource, bookCount);
                Gp -= cost;
                _bossMastery[skill.MapId] = new(mastery.Level + 1,
                    mastery.Attack + BossSkillCatalog.PointsPerSide, mastery.Defend + BossSkillCatalog.PointsPerSide);
                return true;
            }
        }

        private void RestoreBossMastery(PlayerStateSnapshot snapshot)
        {
            foreach (var (mapId, mastery) in snapshot.BossMastery ?? new())
            {
                if (BossSkillCatalog.FindMap(mapId) is not null && mastery is not null)
                    _bossMastery[mapId] = mastery;
            }
            TryActivateBossSkill(snapshot.ActiveBossSkillId);
        }
    }
}
