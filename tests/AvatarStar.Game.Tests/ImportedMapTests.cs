using System.Numerics;
using System.Text.Json;
using System.Reflection;
using AvatarStar.Server.Game;

internal static class ImportedMapTests
{
    internal static void Run(string root, Action<bool, string> check)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(root,
            "src/AvatarStar.Server.Game/Config/finalcombat_maps.json")));
        var maps = document.RootElement.GetProperty("maps").EnumerateArray().ToArray();
        check(maps.Length == 50, "all 50 source scenes registered");
        check(LobbyLevelCatalog.Levels.Select(m => m.Id).Distinct().Count() == LobbyLevelCatalog.Levels.Count,
            "lobby map IDs remain unique");
        check(!LobbyLevelCatalog.Levels.Any(m => m.Imported && m.Name == "LEVEL99"), "reserved map code preserved");
        var lobbyList = ((System.Collections.IEnumerable)typeof(GameClient)
            .GetMethod("GetConfiguredLobbyLevelsOrDefault", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, null)!).Cast<object>().ToArray();
        check(lobbyList.Length == LobbyLevelCatalog.Levels.Count, "packet 30 uses the complete expanded lobby list");
        var manager = new PracticeRoomManager();
        const long canyonId = 400073;
        check(lobbyList.Any(entry => (long)entry.GetType().GetProperty("Id")!.GetValue(entry)! == canyonId),
            "King Canyon is sent in the lobby map list");
        check(LobbyLevelCatalog.Levels.Any(level => level.Id == canyonId && level.Name == "LEVEL105" &&
            level.GameType == 4 && level.ShowName == "id_custom_level105" && level.Imported),
            "King Canyon uses the native team deathmatch protocol and imported map spawns");
        var canyon = AiNavigation.ForLevel(canyonId)!;
        var redBase = new Vector3(-66, 0, -69);
        var blueBase = new Vector3(79, 0, 75);
        check(canyon is not null && canyon.Path(canyon.Spawn(0, 0), canyon.Spawn(1, 0)).Count > 1,
            "King Canyon has a continuous route between the bases");
        for (byte team = 0; team < 2; team++)
        {
            var slots = Enumerable.Range(0, 8).Select(i => canyon!.Points[canyon.Spawn(team, i)]).ToArray();
            check(slots.Distinct().Count() == 8 && slots.All(p => Vector3.Distance(p, team == 0 ? redBase : blueBase) < 16),
                $"King Canyon team {team} spawns in its own base");
        }
        var canyonRoom = manager.CreateOrReplaceRoom(new(987653, "canyon-test", "canyon-test", "King Canyon", false, "",
            canyonId, 4, 16, 3, true, false, 0, false, 0, 30, 0, 0, 0, 0));
        var canyonSpawn = manager.GetBattleRoomSpawn(canyonRoom.RoomId, 987653);
        check(canyonSpawn is not null && Vector3.Distance(new Vector3(canyonSpawn.Value.XRaw / 256f,
            canyonSpawn.Value.YRaw / 256f, canyonSpawn.Value.ZRaw / 256f), canyon!.Points[canyon!.Spawn(0, 0)]) < .01f,
            "King Canyon spawns a human without bots at the red base");
        const long halloweenId = 400075;
        check(lobbyList.Any(entry => (long)entry.GetType().GetProperty("Id")!.GetValue(entry)! == halloweenId),
            "Halloween Invasion is sent in the lobby map list");
        check(LobbyLevelCatalog.Levels.Any(level => level.Id == halloweenId && level.Name == "LEVEL107" &&
            level.GameType == 4 && level.Imported) &&
            LobbyLevelCatalog.ResolveMapShowName(halloweenId) == "id_custom_level107",
            "Halloween Invasion uses its localized name and imported team deathmatch configuration");
        var halloween = AiNavigation.ForLevel(halloweenId)!;
        check(halloween is not null && halloween.Path(halloween.Spawn(0, 0), halloween.Spawn(1, 0)).Count > 1,
            "Halloween Invasion has a walkable route between the teams");
        var halloweenAnchors = new[] { new Vector3(-39, 1.9f, 8), new Vector3(53, 3.4f, -22) };
        for (byte team = 0; team < 2; team++)
        {
            var slots = Enumerable.Range(0, 8).Select(i => halloween!.Points[halloween.Spawn(team, i)]).ToArray();
            check(slots.Distinct().Count() == 8 && slots.All(p => Vector3.Distance(p, halloweenAnchors[team]) < 9),
                $"Halloween Invasion team {team} has eight spawn positions near its anchor");
        }
        var halloweenRoom = manager.CreateOrReplaceRoom(new(987655, "halloween-test", "halloween-test", "Halloween Invasion",
            false, "", halloweenId, 4, 16, 3, true, false, 0, false, 0, 30, 0, 0, 0, 0));
        var halloweenSpawn = manager.GetBattleRoomSpawn(halloweenRoom.RoomId, 987655);
        check(halloweenSpawn is not null && Vector3.Distance(new Vector3(halloweenSpawn.Value.XRaw / 256f,
            halloweenSpawn.Value.YRaw / 256f, halloweenSpawn.Value.ZRaw / 256f), halloween!.Points[halloween.Spawn(0, 0)]) < .01f,
            "Halloween Invasion spawns a human without bots on the map collision floor");
        foreach (var map in maps)
        {
            var id = map.GetProperty("id").GetInt64();
            var code = map.GetProperty("code").GetString()!;
            check(LobbyLevelCatalog.ResolveLevelCode(id) == code && LobbyLevelCatalog.IsImported(id),
                $"{code}: lobby and battle map codes agree");
            check(LobbyLevelCatalog.ResolveMapShowName(id) == "id_fc_" + code.ToLowerInvariant(),
                $"{code}: room name uses registered Chinese text");
            check(lobbyList.Any(entry => (long)entry.GetType().GetProperty("Id")!.GetValue(entry)! == id &&
                (string)entry.GetType().GetProperty("Name")!.GetValue(entry)! == code), $"{code}: included in packet 30 list");
            var navigation = AiNavigation.ForLevel(id)!;
            check(navigation is not null && navigation.Points.Length >= 30, $"{code}: collision navigation loads");
            var red = navigation!.Spawn(0, 0);
            var blue = navigation.Spawn(1, 0);
            check(navigation.Path(red, blue).Count > 1, $"{code}: opposing spawns are reachable");
            var region = map.GetProperty("playableBounds").EnumerateArray().Select(v => v.GetSingle()).ToArray();
            var deadVolumes = map.GetProperty("deadVolumes").EnumerateArray()
                .Select(v => v.EnumerateArray().Select(n => n.GetSingle()).ToArray()).ToArray();
            foreach (byte team in new byte[] { 0, 1 })
            {
                var points = Enumerable.Range(0, 8).Select(i => navigation.Points[navigation.Spawn(team, i)]).ToArray();
                check(points.Distinct().Count() == 8, $"{code}: team {team} has eight separate spawn positions");
                foreach (var point in points)
                {
                    check(point.X >= region[0] && point.Z >= region[1] && point.X <= region[2] && point.Z <= region[3],
                        $"{code}: spawn stays inside playable map");
                    check(!deadVolumes.Any(v => point.X >= v[0] && point.X <= v[3] && point.Y + .16f >= v[1] &&
                        point.Y + .16f <= v[4] && point.Z >= v[2] && point.Z <= v[5]), $"{code}: spawn avoids death volumes");
                }
            }
            var room = manager.CreateOrReplaceRoom(new(987654, "import-test", "import-test", code, false, "", id, 4, 16, 3,
                true, false, 0, false, 0, 30, 0, 0, 0, 0));
            var spawn = manager.GetBattleRoomSpawn(room.RoomId, 987654);
            check(spawn is not null, $"{code}: human player gets map spawn without any bots");
            var position = new Vector3(spawn!.Value.XRaw / 256f, spawn.Value.YRaw / 256f, spawn.Value.ZRaw / 256f);
            check(Vector3.Distance(position, navigation.Points[red]) < .01f, $"{code}: human spawn uses collision floor");
        }
    }
}
