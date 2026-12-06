using System.Globalization;
using System.Text.Json;
using AvatarStar.Server.Database;
using MySqlConnector;

namespace AvatarStar.Server.Game;

internal sealed partial class GameDataRepository
{
    public async Task<IReadOnlyList<LeaderboardCharacter>> ListLeaderboardCharactersAsync(
        int type,
        int? characterId = null,
        CancellationToken cancellationToken = default)
    {
        await using var connection = MySqlDatabase.CreateConnection();
        await connection.OpenAsync(cancellationToken);

        var sql = "SELECT character_id, name, level, occupation, battle_force FROM game_characters";
        if (characterId.HasValue)
            sql += " WHERE character_id = @character_id";

        var characters = new List<LeaderboardCharacter>();
        await using (var command = new MySqlCommand(sql, connection))
        {
            if (characterId.HasValue)
                command.Parameters.AddWithValue("@character_id", characterId.Value);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                _ = int.TryParse(reader.GetString(4), NumberStyles.Integer, CultureInfo.InvariantCulture, out var battleForce);
                characters.Add(new LeaderboardCharacter(reader.GetInt32(0), reader.GetString(1),
                    reader.GetInt32(2), reader.GetInt32(3), Math.Max(0, battleForce)));
            }
        }

        var useEquipment = type is PlayerLeaderboard.BattleStrength or PlayerLeaderboard.ExpeditionStrength;
        var useAvatar = type is PlayerLeaderboard.FashionPraise or PlayerLeaderboard.FashionDefame;
        if (characters.Count == 0 || (!useEquipment && !useAvatar))
            return characters;

        // Each account snapshot covers all the characters owned by that account.
        var profileSql = "SELECT snapshot_json FROM game_player_profiles";
        if (characterId.HasValue)
            profileSql += " WHERE account_id IN (SELECT account_id FROM game_characters WHERE character_id = @character_id)";

        await using var profiles = new MySqlCommand(profileSql, connection);
        if (characterId.HasValue)
            profiles.Parameters.AddWithValue("@character_id", characterId.Value);
        await using var profileReader = await profiles.ExecuteReaderAsync(cancellationToken);
        var positions = new Dictionary<int, int>();
        for (var i = 0; i < characters.Count; i++)
            positions.TryAdd(characters[i].Id, i);
        while (await profileReader.ReadAsync(cancellationToken))
        {
            var snapshot = JsonSerializer.Deserialize<PlayerStoreSnapshot>(profileReader.GetString(0), JsonOptions);
            if (snapshot is null)
                continue;

            foreach (var player in snapshot.Players)
            {
                if (!positions.TryGetValue(player.Character.Id, out var index))
                    continue;

                var state = PlayerStore.PlayerState.FromSnapshot(player);
                var character = characters[index];
                if (useEquipment)
                {
                    characters[index] = character with
                    {
                        BattleForce = character.BattleForce > 0 ? character.BattleForce : state.GetEquippedBattleForce(),
                        VentureForce = state.GetVentureForce()
                    };
                }
                else if (state.GetEquippedAvatarItem() is { } avatar)
                {
                    _ = int.TryParse(avatar.Pid, NumberStyles.Integer, CultureInfo.InvariantCulture, out var avatarId);
                    characters[index] = character with { AvatarId = avatarId, AvatarName = avatar.Display };
                }
            }
        }

        return characters;
    }

    public async Task<PlayerStore.PlayerState?> LoadPublicPlayerAsync(
        int characterId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = MySqlDatabase.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand(
            """
            SELECT profiles.snapshot_json, characters.character_json
            FROM game_characters AS characters
            LEFT JOIN game_player_profiles AS profiles ON profiles.account_id = characters.account_id
            WHERE characters.character_id = @character_id
            LIMIT 1;
            """, connection);
        command.Parameters.AddWithValue("@character_id", characterId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;

        if (!reader.IsDBNull(0))
        {
            var snapshot = JsonSerializer.Deserialize<PlayerStoreSnapshot>(reader.GetString(0), JsonOptions);
            var player = snapshot?.Players.FirstOrDefault(entry => entry.Character.Id == characterId);
            if (player is not null)
                return PlayerStore.PlayerState.FromSnapshot(player);
        }

        var character = JsonSerializer.Deserialize<CharacterInfo>(reader.GetString(1), JsonOptions);
        return character is null ? null : new PlayerStore.PlayerState(character);
    }
}
