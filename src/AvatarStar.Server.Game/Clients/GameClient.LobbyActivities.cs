using System.Globalization;
using System.Text.RegularExpressions;
using AvatarStar.Server.Game.Config;
using AvatarStar.Server.Game.Resources;

namespace AvatarStar.Server.Game;

internal partial class GameClient
{
    private static string RpcFailure(string key) => "ok=0 error=" + LuaEscape(key);

    private const string LobbyConditionError = "msgbox_common_conditionkey_010";
    private static readonly Regex QuestListEntries = new(@"\{\[""id""\]=""(?<id>\d+)"".*?\}", RegexOptions.Compiled);
    private static readonly Regex QuestLevel = new(@"\[""minLevel""\]=(?<level>\d+)", RegexOptions.Compiled);
    private static readonly Dictionary<string, (string Row, int Level)> QuestDefinitions = QuestListEntries
        .Matches(SysQuestData.SysQuestListPayload)
        .ToDictionary(m => m.Groups["id"].Value, m => (m.Value,
            int.Parse(QuestLevel.Match(m.Value).Groups["level"].Value, CultureInfo.InvariantCulture)));
    // These objectives are explicitly reported by the lobby UI. Combat objectives are handled by the match.
    private static readonly HashSet<string> ClientQuestObjectives = ["1019", "3147", "3194", "3212"];

    private async Task<string> HandleLobbyActivityRpcAsync(string name, IReadOnlyDictionary<string, string> args)
    {
        var player = GetActivePlayerStateOrDefault();
        var now = DateTimeOffset.UtcNow;
        switch (name)
        {
            case "battlefield_queue_join":
                var mode = GetIntArg(args, "mode", 0);
                return mode is >= 0 and <= byte.MaxValue &&
                    _practiceRoomManager.JoinBattlefieldQueue(player.Character, (byte)mode, now)
                    ? "ok=1" : RpcFailure(LobbyConditionError);
            case "battlefield_queue_poll":
                var match = _practiceRoomManager.PollBattlefieldQueue(player.Character.Id, now, _sysAvatarPayloadMonitor.CurrentValue);
                return $"ok=1 roomUid={match.RoomUid} players={match.Players} queued={(match.Queued ? 1 : 0)}";
            case "battlefield_queue_cancel":
                _practiceRoomManager.CancelBattlefieldQueue(player.Character.Id);
                return "ok=1";
            case "park_list":
            case "park_refresh":
            case "park_auto":
                var park = player.GetParkStatus(now);
                return $"enabled=\"Y\" parks={{}} needMin={(int)PlayerStore.PlayerState.ParkRewardTime.TotalMinutes} " +
                       $"todayMin={park.Minutes} today={park.Minutes} claimed=\"{(park.Claimed ? "Y" : "N")}\" " +
                       $"gold={PlayerStore.PlayerState.ParkRewardGold} bpXp=0 inPark={(park.InPark ? "true" : "false")} auto=\"Y\"";
            case "park_enter":
                return "gameType=15";
            case "park_claim":
                if (!player.TryClaimParkReward(now)) return RpcFailure(LobbyConditionError);
                await SaveActiveAccountAsync();
                await SendPlayerWalletUpdateAsync(player);
                return $"ok=1 claimed=\"Y\" gold={PlayerStore.PlayerState.ParkRewardGold} bpXp=0 gp={player.Gp}";
            case "player_venture_detail":
                return BuildVentureDetail(player);
            case "player_venture_info":
                if (!VentureMapCatalog.TryGet(GetIntArg(args, "mid", 0), out var map)) return RpcFailure(LobbyConditionError);
                return $"ok=1 mapInfoKey={LuaEscape(map.MapInfoKey)} level={map.Level} minCount={map.MinCount} " +
                    $"maxCount={map.MaxCount} venturePower={map.VenturePower} fitnessConsumer={map.FitnessConsumer}";
            case "use_venture_property":
                if (!player.TryRefillVentureFitness()) return RpcFailure("msgbox_lobby_explore_stamina_lack");
                await SaveActiveAccountAsync();
                return BuildVentureDetail(player);
        }

        var journal = player.GetLobbyQuests();
        var id = (args.GetValueOrDefault("qid") ?? args.GetValueOrDefault("questId") ?? args.GetValueOrDefault("id") ?? "").Trim();
        if (name == "sys_quest_list")
        {
            var rows = QuestDefinitions.Where(pair => journal.GetValueOrDefault(pair.Key) != PlayerStore.PlayerState.QuestClaimed)
                .Select(pair =>
                {
                    var accepted = journal.ContainsKey(pair.Key);
                    var canAccept = !accepted && player.Character.Level >= pair.Value.Level;
                    return pair.Value.Row.Replace("[\"isAccepted\"]=\"N\"", $"[\"isAccepted\"]=\"{(accepted ? "Y" : "N")}\"")
                        .Replace("[\"canAccept\"]=\"Y\"", $"[\"canAccept\"]=\"{(canAccept ? "Y" : "N")}\"");
                });
            return "quests={" + string.Join(',', rows) + "}";
        }

        if (name == "player_quest_list")
        {
            var rows = journal.Where(pair => pair.Value != PlayerStore.PlayerState.QuestClaimed && QuestDefinitions.ContainsKey(pair.Key))
                .Select(pair => $"{{id={LuaEscape(pair.Key)},qid={LuaEscape(pair.Key)},name={LuaEscape(SysQuestData.Names[pair.Key])}," +
                                $"difficulty=1,type=1,minLevel={QuestDefinitions[pair.Key].Level},state={pair.Value}}}");
            return "quests={" + string.Join(',', rows) + "}";
        }

        if (!QuestDefinitions.TryGetValue(id, out var definition)) return RpcFailure("msgbox_common_conditionkey_005");
        var state = journal.GetValueOrDefault(id);
        switch (name)
        {
            case "sys_quest_info":
                return BuildQuestInfo(id, state, acceptedView: false);
            case "player_quest_info":
                return state is PlayerStore.PlayerState.QuestAccepted or PlayerStore.PlayerState.QuestComplete
                    ? BuildQuestInfo(id, state, acceptedView: true) : RpcFailure("msgbox_common_conditionkey_005");
            case "sys_quest_accept":
                if (player.Character.Level < definition.Level) return RpcFailure("msgbox_common_conditionkey_009");
                if (!player.TryAcceptLobbyQuest(id)) return RpcFailure(LobbyConditionError);
                await SaveActiveAccountAsync();
                return "ok=1 qid=" + LuaEscape(id);
            case "player_quest_accompish_client":
                if (ClientQuestObjectives.Contains(id) && player.CompleteLobbyQuest(id)) await SaveActiveAccountAsync();
                return "ok=1";
            case "player_quest_giveup":
                if (!player.TryGiveUpLobbyQuest(id)) return RpcFailure(LobbyConditionError);
                await SaveActiveAccountAsync();
                return "ok=1";
            case "player_quest_deliver":
                var reward = SelectQuestRewards(ExtractQuestReward(id), args.GetValueOrDefault("electId"), player.Character.Occupation);
                if (!player.TryClaimLobbyQuest(id, () => TryGrantQuestReward(player, reward)))
                    return RpcFailure(LobbyConditionError);
                await SaveActiveAccountAsync();
                await SendPlayerWalletUpdateAsync(player);
                return "ok=1 reward=" + reward;
            default:
                return RpcFailure(LobbyConditionError);
        }
    }

    private static string BuildVentureDetail(PlayerStore.PlayerState player) =>
        $"ok=1 fitnessValue={player.VentureFitness} fitnessMaxValue={PlayerStore.PlayerState.VentureFitnessMax} " +
        "detailKey=\"UI_lobby_explore_introduction\" itemId=\"637\" " +
        $"ownNum={player.GetStorageResourceCount(3, PlayerStore.PlayerState.VentureTicket)} needNum=1 " +
        "type=3 subType=110 category=3 grade=3 resource=\"ticket_complementarity\" displayName=\"\"";

    private static string BuildQuestInfo(string id, int state, bool acceptedView)
    {
        var accepted = state != 0 ? "Y" : "N";
        if (SysQuestData.CapturedInfo.TryGetValue(id, out var captured))
        {
            return captured.Replace("isAccepted=\"N\"", "isAccepted=\"" + accepted + "\"", StringComparison.Ordinal) +
                (acceptedView ? " qid=" + LuaEscape(id) + " state=" + state : "");
        }

        var description = "UI_mission_Quest_Desc_" + id;
        var objective = "UI_mission_Quest_Objec_" + id;
        return $"id={LuaEscape(id)} qid={LuaEscape(id)} name={LuaEscape(SysQuestData.Names[id])} resource=\"null\" type=1 " +
            $"isAccepted=\"{accepted}\" state={state} repeatDuration=0 objective={{}} " +
            $"info={{{{id={LuaEscape(id)},difficulty=1,description={LuaEscape(description)},objectiveDesc={LuaEscape(objective)},reward={{}}}}}}";
    }

    private static string ExtractQuestReward(string id)
    {
        if (!SysQuestData.CapturedInfo.TryGetValue(id, out var body)) return "{}";
        const string marker = "[\"reward\"]=";
        var index = body.IndexOf(marker, StringComparison.Ordinal);
        if (index < 0) return "{}";
        var start = index + marker.Length;
        var depth = 0;
        for (var i = start; i < body.Length; i++)
        {
            if (body[i] == '{') depth++;
            if (body[i] == '}' && --depth == 0) return body[start..(i + 1)];
        }
        return "{}";
    }

    private static readonly Regex RewardRow = new(@"\{([^{}]+)\}", RegexOptions.Compiled);

    private static string ReadQuestRewardField(string row, string name)
    {
        var match = Regex.Match(row, @"\[""" + name + @"""\]=(?:""([^""]*)""|(\d+))");
        return match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
    }

    private static string SelectQuestRewards(string reward, string? selectedId, int occupation)
    {
        var rows = RewardRow.Matches(reward).Select(match => match.Value).ToArray();
        var eligible = rows.Where(row => ReadQuestRewardField(row, "isElect") == "Y" &&
            ReadQuestRewardField(row, "occupation") == occupation.ToString(CultureInfo.InvariantCulture)).ToArray();
        var selected = eligible.FirstOrDefault(row => ReadQuestRewardField(row, "id") == selectedId)
            ?? eligible.FirstOrDefault();
        return "{" + string.Join(',', rows.Where(row => ReadQuestRewardField(row, "isElect") != "Y" || row == selected)) + "}";
    }

    private static bool TryGrantQuestReward(PlayerStore.PlayerState player, string reward)
    {
        var snapshot = player.CaptureRewardGrantSnapshot();
        foreach (Match item in RewardRow.Matches(reward))
        {
            string Field(string name) => ReadQuestRewardField(item.Value, name);
            if (!int.TryParse(Field("unit"), out var unit) || unit <= 0) continue;
            var sid = int.TryParse(Field("itemId"), out var itemId) ? itemId : 0;
            if (Field("type") == "7")
            {
                switch (sid)
                {
                    case 1: player.Gp = (int)Math.Min(int.MaxValue, (long)player.Gp + unit); break;
                    case 2: player.Mb = (int)Math.Min(int.MaxValue, (long)player.Mb + unit); break;
                    case 3: player.Tb = (int)Math.Min(int.MaxValue, (long)player.Tb + unit); break;
                }
                continue;
            }

            if (!ShopItemDatabase.TryGetShopItemByResource(Field("resource"), out var definition))
                definition = ShopItemDatabase.GetShopItem(sid);
            var unitType = int.TryParse(Field("unitType"), out var parsedType) ? parsedType : 1;
            if (definition is null || !player.TryPurchaseToInventory(definition, 1,
                    new ShopItemDatabase.ShopPrice { UnitType = unitType, Unit = unit }))
            {
                player.RestoreRewardGrantSnapshot(snapshot);
                return false;
            }
        }
        return true;
    }
}
