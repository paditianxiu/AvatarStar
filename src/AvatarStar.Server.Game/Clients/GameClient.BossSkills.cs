namespace AvatarStar.Server.Game;

internal partial class GameClient
{
    private int _selectedMasteryMap = 10001;

    private static object BossSkillEntry(BossSkillDefinition skill, int activeSkillId) => new
    {
        id = skill.SkillId, display = skill.Display, level = 1, resource = skill.Resource,
        type = 1, subType = 2, isActive = "N", activate = skill.SkillId == activeSkillId ? 1 : 0
    };

    private static object[] GetUnlockedBossSkillEntries(PlayerStore.PlayerState player)
    {
        var (active, unlocked) = player.GetBossSkills();
        return unlocked.Select(skill => BossSkillEntry(skill, active)).ToArray();
    }

    private static string BuildBossSkillGallery() => "skills = " + LuaSerializer.Serialize(BossSkillCatalog.Gallery.Select(skill => new
    {
        id = skill.ListId, levelId = skill.MapId, levelDisplayName = skill.MapKey,
        proficientLevel = BossSkillCatalog.MaxLevel - 1, skillId = skill.SkillId,
        displayName = skill.Display, level = 1, resource = skill.Resource, type = 1, subType = 2, isActive = "N"
    }).ToArray());

    private async Task ActivateBossSkillAsync(PacketWriter writer, Dictionary<string, string> args)
    {
        var player = GetActivePlayerStateOrDefault();
        var skillId = GetIntArg(args, "skillId", GetIntArg(args, "id", 0));
        var skill = BossSkillCatalog.FindSkill(skillId);
        if (skill is null || !player.TryActivateBossSkill(skillId))
        {
            writer.WriteString("ok = 0\nerror = \"msgbox_common_conditionkey_010\"");
        }
        else
        {
            await SaveActiveAccountAsync();
            writer.WriteString("skills = " + LuaSerializer.Serialize(new[] { BossSkillEntry(skill, skillId) }));
        }
        await SendAsync(writer);
    }

    private string BuildMasteryArea(PlayerStore.PlayerState player) =>
        $"proficientLevel = {player.GetBossMastery(_selectedMasteryMap).Level}\nproficientVentureForce = 0.0\n" +
        "localList = {{localId=1,resource=\"area_00\",displayName=\"\",levelIds=\"10001,10002,10003,10009\"}," +
        "{localId=10001,resource=\"area_01\",displayName=\"AS卫一\",levelIds=\"10001,10002,10003,10009\"}}\n" +
        "bossList = " + LuaSerializer.Serialize(GetUnlockedBossSkillEntries(player));

    private static string BuildMasteryMaps() =>
        "levelTmp = " + LuaSerializer.Serialize(BossSkillCatalog.Maps.Select(skill => new
        {
            levelId = skill.MapId, name = "LEVEL" + skill.MapId, displayName = skill.MapName
        }).ToArray()) +
        "\nconfigMap = {{property=\"A\",value=0.5},{property=\"B\",value=0.0},{property=\"C\",value=0.0002}}";

    private async Task HandleBossMasteryAsync(PacketWriter writer, Dictionary<string, string> args, bool change)
    {
        var player = GetActivePlayerStateOrDefault();
        var mapId = GetIntArg(args, "mid", GetIntArg(args, "levelId", GetIntArg(args, "mapId", _selectedMasteryMap)));
        if (BossSkillCatalog.FindMap(mapId) is not { } skill)
        {
            writer.WriteString("ok = 0\nerror = \"msgbox_common_conditionkey_010\"");
            await SendAsync(writer);
            return;
        }

        _selectedMasteryMap = mapId;
        var previousGold = player.Gp;
        if (change && player.TryChangeBossMastery(skill, GetIntArg(args, "state", 0)))
            await SaveActiveAccountAsync();

        writer.WriteString(BuildMasteryPanel(player, skill, change));
        await SendAsync(writer);
        if (previousGold != player.Gp) await SendPlayerWalletUpdateAsync(player);
    }

    private static string BuildMasteryPanel(PlayerStore.PlayerState player, BossSkillDefinition skill, bool change)
    {
        var (mastery, commonBooks, mapBooks) = player.GetBossMasteryPanel(skill);
        var need = skill.BooksPerUpgrade;
        var index = Math.Min(mastery.Level, BossSkillCatalog.MaxLevel - 1);
        var systemMaterial = new[]
        {
            new { sysItemId = BossSkillCatalog.CommonBookSid, itemType = 3, unitType = 3, unit = need },
            new { sysItemId = skill.BookSid, itemType = 3, unitType = 3, unit = need },
            new { sysItemId = 0, itemType = 7, unitType = 3, unit = skill.GetUpgradeCost(index) }
        };
        var material = new[]
        {
            new { sysItemId = BossSkillCatalog.CommonBookSid, resource = BossSkillCatalog.CommonBookResource, grade = 3,
                displayName = BossSkillCatalog.CommonBookDisplay, subType = 104, needNum = need, ownNum = commonBooks },
            new { sysItemId = skill.BookSid, resource = skill.BookResource, grade = 3,
                displayName = skill.BookDisplay, subType = 104, needNum = need, ownNum = mapBooks }
        };
        var progress = new { attack = mastery.Attack, defend = mastery.Defend, proficientLevel = index, levelName = skill.MapKey };
        var skillMap = new[] { new { sid = skill.SkillId.ToString(), type = 1, level = 1, resource = skill.Resource } };
        var totalPoints = BossSkillCatalog.MaxLevel * BossSkillCatalog.PointsPerSide * 2;
        var progressKey = change ? "proficient" : "playerProficient";
        return $"{progressKey} = {LuaSerializer.Serialize(progress)}\n" +
               "totalSkillMap = " + LuaSerializer.Serialize(skillMap) + "\n" +
               "totalExpMap = " + LuaSerializer.Serialize(new[] { new { property = "4", value = totalPoints } }) + "\n" +
               "sysProficient = " + LuaSerializer.Serialize(new { material = systemMaterial }) + "\n" +
               "material = " + LuaSerializer.Serialize(material);
    }
}
