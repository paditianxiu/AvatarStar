namespace AvatarStar.Server.Game;

internal sealed record BossSkillDefinition(
    int SkillId, int ListId, int MapId, string MapKey, string MapName,
    string Display, string Resource, int BookSid, string BookResource, string BookDisplay,
    int BooksPerUpgrade, int GoldBase)
{
    public int GetUpgradeCost(int level) => GoldBase * (level + 2);
}

internal static class BossSkillCatalog
{
    public const int IronWall = 35;
    public const int HellFire = 36;
    public const int Bolt = 57;
    public const int EnergyBarrier = 92;
    public const int MaxLevel = 5;
    public const int PointsPerSide = 500;
    public const int CommonBookSid = 823;
    public const string CommonBookResource = "book_worldview01";
    public const string CommonBookDisplay = "远征之路";

    public static IReadOnlyList<BossSkillDefinition> Maps { get; } =
    [
        new(IronWall, 5, 10001, "UI_inGame_BOSS1_MAP", "蓝魔前哨", "超耐磨-铁壁防御", "defenseup",
            824, "book_boss_01", "笔记:蓝魔前哨", 6, 4000),
        new(HellFire, 10, 10002, "UI_common_hell_hollow", "炼狱谷", "超耐热-炼狱燃烧", "fire",
            873, "book_boss_02", "笔记:炼狱谷", 10, 5000),
        new(Bolt, 15, 10003, "UI_inGame_BOSS3_MAP", "能源灌装中心", "闪电光速", "bolt",
            1327, "book_boss_03", "冒险笔记之“巨颚奴役者”战报", 10, 6000),
        new(EnergyBarrier, 20, 10009, "UI_lobby_siwangzhijing", "死亡之井", "能源壁垒", "energybarrier",
            1548, "book_boss_04", "冒险笔记之“奔塔蒂斯号”战报", 10, 7000)
    ];

    public static IEnumerable<BossSkillDefinition> Gallery => Maps.Skip(1).Append(Maps[0]);
    public static BossSkillDefinition? FindMap(int mapId) => Maps.FirstOrDefault(skill => skill.MapId == mapId);
    public static BossSkillDefinition? FindSkill(int skillId) => Maps.FirstOrDefault(skill => skill.SkillId == skillId);
}

internal sealed record BossMastery(int Level = 0, int Attack = 0, int Defend = 0);
