using AvatarStar.Server.Game.Resources;

namespace AvatarStar.Server.Game;

internal partial class GameClient
{
    internal static string BuildProfessionSkillTip(int skillId, int level, bool isEquipped = false)
    {
        if (SkillCatalog.FindSkill(skillId) is not { } skill) return "error=nil";

        var currentLevel = Math.Clamp(level, 1, SkillCatalog.MaxSkillLevel);
        var entries = new List<object> { BuildEntry(currentLevel) };
        if (SkillCatalog.IsInvestable(skillId) && currentLevel < SkillCatalog.MaxSkillLevel)
            entries.Add(BuildEntry(currentLevel + 1));

        var canEquip = skill.IsActive ? "Y" : "N";
        return "type=1\nskills=" + LuaSerializer.Serialize(entries) +
            $"\ncanEquip=\"{canEquip}\"\nisEquip=\"{(isEquipped && skill.IsActive ? "Y" : "N")}\"";

        object BuildEntry(int rank)
        {
            var prefix = "tips_abilities_" + skill.DisplayBase.Replace("id_datalist_", "", StringComparison.Ordinal);
            var description = skillId == 76
                ? GameTextDatabase.TranslateKnownOrEmpty("tips_buff_langwangshichou_tips1")
                : GameTextDatabase.TranslateFirstKnown(prefix + "_Desc_01", prefix + "_a1");
            var effect = skillId == 76
                ? GameTextDatabase.TranslateKnownOrEmpty("tips_buff_langwangshichou_tips2")
                : GameTextDatabase.TranslateFirstKnown(prefix + "_mode" + rank, prefix + "_b" + rank);
            return new
            {
                display = GameTextDatabase.Translate(skill.ResolveDisplay(rank)),
                resource = skill.Resource,
                isActive = skill.IsActive ? "Y" : "N",
                level = rank,
                description = description.Replace("\\n", "\n", StringComparison.Ordinal),
                effect = effect.Replace("\\n", "\n", StringComparison.Ordinal)
            };
        }
    }
}
