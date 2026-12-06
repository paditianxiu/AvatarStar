namespace AvatarStar.Server.Game;

internal sealed record LeaderboardCharacter(
    int Id, string Name, int Level, int Occupation, int BattleForce, int VentureForce = 0,
    int AvatarId = 0, string AvatarName = "");

internal static class PlayerLeaderboard
{
    internal const int PageSize = 10;
    internal const int BattleStrength = 2;
    internal const int FashionPraise = 5;
    internal const int FashionDefame = 6;
    internal const int ExpeditionStrength = 9;
    internal const int Guild = 7;
    private const int NearbySize = 11;

    internal static string BuildPayload(
        IEnumerable<LeaderboardCharacter> characters, int type, int requestedPage, int requestedSize,
        int? nearbyCharacterId = null)
    {
        var sorted = characters
            .OrderByDescending(character => Score(character, type))
            .ThenByDescending(character => character.Level)
            .ThenBy(character => character.Id)
            .ToArray();
        var pageSize = Math.Clamp(requestedSize, 1, PageSize);
        var pageCount = Math.Max(1, 1 + (sorted.Length - 1) / pageSize);
        var page = Math.Clamp(requestedPage, 1, pageCount);
        var start = (page - 1) * pageSize;
        if (nearbyCharacterId is int id)
        {
            var position = Array.FindIndex(sorted, character => character.Id == id);
            if (position < 0)
                sorted = [];
            start = Math.Clamp(position - NearbySize / 2, 0, Math.Max(0, sorted.Length - NearbySize));
            pageSize = NearbySize;
        }

        var rows = sorted.Skip(start).Take(pageSize).Select((character, index) => new
        {
            ranking = start + index + 1,
            playerId = character.Id,
            playerName = character.Name,
            playerLevel = character.Level,
            occupation = character.Occupation,
            rankType = PlayerDisplayRank.Gold,
            rankLevel = PlayerDisplayRank.HighestMilitaryRank,
            vipLevel = 0,
            battleForce = character.BattleForce,
            ventureForce = character.VentureForce,
            battlePoint = 0,
            mvpNum = 0,
            rankPoint = 0,
            passPoint = 0,
            pAvatarId = character.AvatarId,
            pAvatarName = character.AvatarName,
            praiseNum = 0,
            defameNum = 0
        });
        var listKey = type == Guild ? "rankingGuildList" : "rankingList";
        return $"page = {page}\npageCount = {pageCount}\n{listKey} = {LuaSerializer.SerializeSequential(rows)}\n" +
               "thisDayPraiseNum = 0\nthisDayDefameNum = 0";
    }

    private static int Score(LeaderboardCharacter character, int type) => type switch
    {
        BattleStrength => character.BattleForce,
        ExpeditionStrength => character.VentureForce,
        _ => 0
    };
}
