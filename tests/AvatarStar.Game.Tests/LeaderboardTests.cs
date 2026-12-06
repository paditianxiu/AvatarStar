using System.Text.RegularExpressions;
using AvatarStar.Server.Game;

internal static class LeaderboardTests
{
    public static void Run(Action<bool, string> check)
    {
        var players = Enumerable.Range(1, 22)
            .Select(id => new LeaderboardCharacter(id, id == 22 ? "离线玩家" : $"Player{id}", 30, id % 4, id, 23 - id))
            .ToArray();

        var first = PlayerLeaderboard.BuildPayload(players, PlayerLeaderboard.BattleStrength, 1, 10);
        var second = PlayerLeaderboard.BuildPayload(players, PlayerLeaderboard.BattleStrength, 2, 10);
        var last = PlayerLeaderboard.BuildPayload(players, PlayerLeaderboard.BattleStrength, int.MaxValue, int.MaxValue);
        check(first.Contains("page = 1\npageCount = 3") && first.Contains("离线玩家"), "leaderboard shows saved characters");
        check(Matches(first, "playerId").SequenceEqual(Enumerable.Range(13, 10).Reverse()), "leaderboard battle force order");
        check(Matches(second, "ranking").SequenceEqual(Enumerable.Range(11, 10)), "leaderboard ranks continue across pages");
        check(Matches(last, "playerId").SequenceEqual(new[] { 2, 1 }), "leaderboard clamps to final page");

        var expedition = PlayerLeaderboard.BuildPayload(players, PlayerLeaderboard.ExpeditionStrength, 1, 10);
        check(Matches(expedition, "playerId").SequenceEqual(Enumerable.Range(1, 10)), "expedition orders by venture force");
        var nearby = PlayerLeaderboard.BuildPayload(players, PlayerLeaderboard.BattleStrength, 1, 10, nearbyCharacterId: 13);
        check(Matches(nearby, "ranking").SequenceEqual(Enumerable.Range(5, 11)), "nearby ranking keeps global rank numbers");
        var missing = PlayerLeaderboard.BuildPayload(players, 0, 1, 10, nearbyCharacterId: -1);
        check(missing.Contains("rankingList = {}"), "nearby ranking handles a missing player");
        var emptyGuild = PlayerLeaderboard.BuildPayload([], PlayerLeaderboard.Guild, 1, 10);
        check(emptyGuild.Contains("pageCount = 1\nrankingGuildList = {}"), "guild ranking supplies the client table when empty");
    }

    private static IEnumerable<int> Matches(string text, string field) =>
        Regex.Matches(text, $@"\b{field}\s*=\s*(\d+)").Select(match => int.Parse(match.Groups[1].Value));
}
