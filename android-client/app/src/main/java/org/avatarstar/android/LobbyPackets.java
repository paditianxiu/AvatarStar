package org.avatarstar.android;

import java.io.IOException;
import java.nio.BufferUnderflowException;
import java.nio.ByteBuffer;
import java.nio.charset.StandardCharsets;
import java.util.LinkedHashMap;
import java.util.Map;

/** The lobby refresh reply and list formats shared with the game server. */
final class LobbyPackets {
    static final byte LEVELS = 30;
    static final byte ROOM_REFRESH = 36;
    static final byte ROOM_LIST = 51;
    private static final String[] GAME_TYPES = {
            "kNone", "kContention", "kOccupy", "kSnatch", "kTeamDead", "kHero", "kRound", "kNovice",
            "kGameTypeBlast", "kBoss", "kGameTypeBioche", "kGameTypeKillAll", "kGameTypeWerewolf", "kGameTypeBiocheHunter"
    };

    private LobbyPackets() {}

    static Map<Integer, Object> readLevels(ByteBuffer data) throws IOException {
        try {
            int count = data.getInt();
            if (count < 0 || count > 4096) throw malformed();
            Map<Integer, Object> levels = new LinkedHashMap<>();
            for (int index = 1; index <= count; index++) {
                levels.put(index, Map.of("id", data.getLong(), "name", string(data, 1024),
                        "game_type", gameType(u8(data)), "show_name", string(data, 4096),
                        "description", string(data, 16384), "difficulty", data.getInt(), "group", data.getInt()));
            }
            return levels;
        } catch (BufferUnderflowException error) {
            throw malformed();
        }
    }

    static Map<Integer, Object> readRooms(ByteBuffer data) throws IOException {
        try {
            Map<Integer, Object> rooms = new LinkedHashMap<>();
            for (int id; (id = data.getInt()) != 0;) {
                if (rooms.size() >= 128) throw malformed();
                rooms.put(rooms.size() + 1, readRoom(data, id, false));
            }
            return rooms;
        } catch (BufferUnderflowException error) {
            throw malformed();
        }
    }

    static Map<String, Object> readRoom(ByteBuffer data, int id, boolean inRoom) throws IOException {
        Map<String, Object> room = new LinkedHashMap<>();
        room.put("RoomUid", Integer.toUnsignedLong(id));
        room.put("RoomState", u8(data));
        room.put("RoomName", string(data, 64));
        room.put("MapName", string(data, 256));
        room.put("GameType", gameType(u8(data)));
        room.put("HostName", string(data, 64));
        room.put("UsePassword", u8(data) != 0);
        room.put("MaxClientNum", u8(data));
        room.put("CurrentClientNum", u8(data));
        room.put("LevelId", data.getLong());
        room.put("JoinHalfWay", u8(data) != 0);
        room.put("CheckBalance", u8(data) != 0);
        room.put("Matching", u8(data) != 0);
        room.put("CanBeWatched", u8(data));
        data.get(); // Reserved byte.
        String password = string(data, 128);
        if (inRoom) room.put("Password", password);
        room.put("EnterLimit", u8(data));
        return room;
    }

    static Map<Integer, Object> readSlots(ByteBuffer data) throws IOException {
        Map<Integer, Object> slots = new LinkedHashMap<>();
        for (int n = 0; n < 24; n++) {
            int index = u8(data);
            if (index < 1 || index > 24 || slots.containsKey(index)) throw malformed();
            data.getShort(); // Reserved slot flags.
            long id = data.getLong();
            if (id == 0) {
                slots.put(index, Map.of());
                continue;
            }
            var client = Map.ofEntries(
                    Map.entry("character_id", id), Map.entry("slot_id", index), Map.entry("career", u8(data)),
                    Map.entry("character_name", string(data, 64)), Map.entry("ready", u8(data) != 0),
                    Map.entry("in_game", u8(data) != 0), Map.entry("host", u8(data) != 0),
                    Map.entry("level", data.getInt()), Map.entry("rank_type", u8(data)),
                    Map.entry("rank_level", data.getInt()), Map.entry("vip_level", u8(data)));
            data.getLong(); // Additional values unused by this view.
            slots.put(index, Map.of("client", client));
        }
        return slots;
    }

    record RoomOptions(String name, String password, long level, String mode, int capacity, int spawn,
                       boolean join, boolean balance, int watch, int limit) {
        ByteBuffer packet(boolean update) throws IOException {
            byte[] nameBytes = GameLogin.utf8(name), secret = GameLogin.utf8(password);
            int modeId = java.util.Arrays.asList(GAME_TYPES).indexOf(mode);
            if (nameBytes.length == 0 || nameBytes.length > 64 || secret.length > 128 || modeId <= 0
                    || capacity < 1 || capacity > 24 || spawn < 0 || spawn > Short.MAX_VALUE) {
                throw new IOException("房间名称、密码或选项无效");
            }
            ByteBuffer data = GameLogin.littleEndian((update ? 32 : 31) + nameBytes.length + secret.length);
            if (update) data.putShort((short) 6); else data.put((byte) 38);
            GameLogin.putString(data, nameBytes);
            data.put((byte) (secret.length == 0 ? 0 : 1));
            GameLogin.putString(data, secret);
            data.putLong(level).put((byte) modeId).put((byte) capacity).putShort((short) spawn);
            data.put((byte) (join ? 1 : 0)).put((byte) (balance ? 1 : 0)).put((byte) watch);
            data.put((byte) 0).putInt(0).put((byte) limit); // No matching flag or map-name override.
            return data;
        }
    }

    private static int u8(ByteBuffer data) { return Byte.toUnsignedInt(data.get()); }

    static String gameType(int value) {
        return value < GAME_TYPES.length ? GAME_TYPES[value] : "kNone";
    }

    static String string(ByteBuffer data, int maxBytes) throws IOException {
        int count = data.getInt();
        if (count < 0 || count > maxBytes || count > data.remaining()) throw malformed();
        byte[] bytes = new byte[count];
        data.get(bytes);
        return new String(bytes, StandardCharsets.UTF_8);
    }

    private static IOException malformed() { return new IOException("游戏服房间或地图列表格式无效"); }
}
