package org.avatarstar.android;

import java.io.Closeable;
import java.io.DataInputStream;
import java.io.IOException;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.nio.BufferUnderflowException;
import java.nio.ByteBuffer;
import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Map;

/** TCP channel used by the PDE's practice-room state after the lobby resolves its endpoint. */
final class PracticeRoomChannel implements Closeable {
    private static final int TIMEOUT = 10_000;
    private final Socket socket;
    private final DataInputStream input;
    private final int roomUid;
    private int inbound;
    private int outbound;
    private int context;
    private Map<String, Object> room = Map.of();
    private Map<Integer, Object> slots = Map.of();
    private Map<String, Object> replies = new LinkedHashMap<>();
    private final Map<String, Object> battle = new LinkedHashMap<>();
    private int localUid;
    private final Map<Integer, Peer> peers = new LinkedHashMap<>();
    private List<RemotePlayer> peerSnapshot;
    private int peerSpawnRevision;
    private final LinkedHashSet<String> peerWeapons = new LinkedHashSet<>();
    private final LinkedHashSet<String> advertisedWeapons = new LinkedHashSet<>();

    record RemotePose(float x, float y, float z, float yaw) {}
    record RemotePlayer(int uid, String appearance, String weapon, BackDevice device, RemotePose pose,
                        int spawnRevision, int buttons, boolean flying) {}

    private static final class Peer {
        String appearance = EMPTY_APPEARANCE;
        BackDevice device;
        Map<Integer, Object> equipment = Map.of();
        RemotePose pose;
        int health = 1, spawnRevision, buttons = BattleMotion.ON_GROUND, selectedSlot;
        boolean active, flying;

        String weapon() {
            if (equipment.get(selectedSlot) instanceof Map<?, ?> item && Integer.valueOf(2).equals(item.get("type"))) {
                return (String) item.get("resource");
            }
            if (selectedSlot > 0) return "";
            for (int slot = 1; slot <= 12; slot++) {
                if (equipment.get(slot) instanceof Map<?, ?> item && Integer.valueOf(2).equals(item.get("type"))) {
                    return (String) item.get("resource");
                }
            }
            return "";
        }
    }

    private static final String EMPTY_APPEARANCE = String.join("\0", java.util.Collections.nCopies(18, "{}"));
    private Map<Long, Integer> loadoutSlots = Map.of();
    private final Map<Integer, Boolean> reloadRequests = new LinkedHashMap<>();
    private final Map<Integer, Object> reloadedClips = new LinkedHashMap<>();
    private int clipRevision;
    private int actionRevision;
    private final Map<Integer, Object> slotActivations = new LinkedHashMap<>();
    private final Map<Integer, Object> effects = new LinkedHashMap<>();
    private final Map<Integer, Object> placedSkills = new LinkedHashMap<>();
    private int effectRevision;
    private long pingSent;
    private boolean battleChanged;
    private boolean changed;
    private boolean closed;
    private String failure;

    private PracticeRoomChannel(Socket socket, int roomUid) throws IOException {
        this.socket = socket;
        this.input = new DataInputStream(socket.getInputStream());
        this.roomUid = roomUid;
    }

    record Join(int result, PracticeRoomChannel channel) {}

    static Join connect(String host, int port, int uid, String password, long role) throws IOException {
        Socket socket = new Socket();
        boolean attached = false;
        try {
            socket.connect(new InetSocketAddress(host, port), TIMEOUT);
            socket.setSoTimeout(TIMEOUT);
            socket.setTcpNoDelay(true);
            var channel = new PracticeRoomChannel(socket, uid);
            int seed = java.util.concurrent.ThreadLocalRandom.current().nextInt(256);
            GameLogin.writeGameFrame(socket, new byte[]{(byte) (seed ^ 0x49)});
            if (GameLogin.readFrameLength(channel.input) != 1) throw malformed();
            channel.inbound = crcEntry(channel.input.readUnsignedByte() ^ 0x42);
            channel.outbound = crcEntry(seed);
            channel.send(GameLogin.littleEndian(14).putShort((short) 0).putInt(0).putLong(role).array());
            if (channel.receive().getShort() != 15) throw malformed();
            byte[] secret = GameLogin.utf8(password);
            ByteBuffer enter = GameLogin.littleEndian(15 + secret.length).putShort((short) 2).putInt(uid & 0xffff);
            GameLogin.putString(enter, secret);
            enter.putInt(0).put((byte) 1);
            channel.send(enter.array());
            ByteBuffer response = channel.receive();
            if (response.getShort() != 16) throw malformed();
            int result = response.getInt();
            if (result != 0) return new Join(result, null);
            response.get(); // Subcode.
            channel.context = response.getInt();
            channel.room = channel.readRoom(response, false);
            for (int n = 0; n < 32 && channel.slots.isEmpty(); n++) channel.apply(channel.receive());
            if (channel.slots.isEmpty()) throw malformed();
            channel.changed = true;
            socket.setSoTimeout(0);
            Thread reader = new Thread(channel::readLoop, "practice-room-channel");
            reader.setDaemon(true);
            reader.start();
            attached = true;
            return new Join(0, channel);
        } catch (BufferUnderflowException error) {
            throw malformed();
        } finally {
            if (!attached) socket.close();
        }
    }

    private void readLoop() {
        try {
            while (!socket.isClosed()) apply(receive());
        } catch (IOException | BufferUnderflowException error) {
            synchronized (this) {
                if (!closed) failure = "练习赛房间连接已断开";
            }
        }
    }

    private synchronized void apply(ByteBuffer packet) throws IOException {
        int type = packet.getShort();
        switch (type) {
            case 2, 4, 19 -> {
                if (packet.getInt() != context) throw malformed();
                room = readRoom(packet, type != 19);
                changed = true;
            }
            case 18 -> {
                slots = LobbyPackets.readSlots(packet);
                changed = true;
            }
            case 17 -> failure = "已离开练习赛房间";
            case 20 -> replies.put("option", packet.getInt());
            case 21 -> replies.put("ready", packet.getInt());
            case 22 -> replies.put("start", packet.getInt());
            case 8 -> replies.put("starting", true);
            case 100 -> {
                int result = packet.getInt();
                if (result != 0) replies.put("enterGame", result);
            }
            case 102 -> {
                String level = LobbyPackets.string(packet, 64).toLowerCase(java.util.Locale.ROOT);
                if (!level.matches("level[0-9]{1,8}")) throw malformed();
                battle.clear();
                clearPeers();
                loadoutSlots = Map.of();
                slotActivations.clear();
                effects.clear();
                placedSkills.clear();
                resetReloads();
                pingSent = 0;
                battle.put("level", level);
                battle.put("mode", LobbyPackets.gameType(Byte.toUnsignedInt(packet.get())));
                localUid = Byte.toUnsignedInt(packet.get());
                packet.getInt(); // Map ID. The resource name comes from the level code.
                battleChanged = true;
            }
            case 103 -> {
                if (!battle.containsKey("level") || !packet.hasRemaining()) break;
                int uid = Byte.toUnsignedInt(packet.get());
                if (uid == 0) break;
                try {
                    var equipment = readBattleEquipment(packet);
                    if (uid == localUid) {
                        setBattle("equipment", equipment);
                        if (packet.hasRemaining()) setBattle("backDevice", readBackDevice(packet));
                    } else {
                        Peer peer = peers.computeIfAbsent(uid, unused -> new Peer());
                        peer.equipment = equipment;
                        try {
                            if (packet.hasRemaining()) {
                                peer.appearance = readAppearance(packet);
                                peer.device = readDeviceResource(packet);
                            }
                        } finally {
                            updatePeer(peer);
                        }
                    }
                } catch (IOException | BufferUnderflowException | IllegalArgumentException ignored) {
                    // The remaining players and local match can still use a partial character packet.
                }
            }
            case 105 -> setBattle("loadReady", true);
            case 106 -> {
                if (!battle.containsKey("level") || !packet.hasRemaining()
                        || Byte.toUnsignedInt(packet.get()) != localUid) break;
                try {
                    readPlayers(packet, this::initPeer);
                    loadoutSlots = readWeaponGroups(packet);
                } catch (IOException | BufferUnderflowException | IllegalArgumentException ignored) {
                    // Some game modes send only a minimal player initialization block.
                }
            }
            case 107 -> {
                if (!battle.containsKey("level") || packet.remaining() < 2) break;
                int uid = Byte.toUnsignedInt(packet.get()), team = Byte.toUnsignedInt(packet.get());
                if (uid == localUid || uid == 0) break;
                Peer peer = peers.computeIfAbsent(uid, unused -> new Peer());
                peer.active = team != 2;
                updatePeer(peer);
            }
            case 108 -> {
                if (packet.hasRemaining() && peers.remove(Byte.toUnsignedInt(packet.get())) != null) peerSnapshot = null;
            }
            case 109 -> {
                if (pingSent != 0) setBattle("ping", (System.nanoTime() - pingSent) / 1_000_000L);
                pingSent = 0;
            }
            case 110 -> {
                if (packet.remaining() < 3) break;
                Peer peer = peers.get(Byte.toUnsignedInt(packet.get()));
                if (peer != null && applyMovement(peer, packet)) peerSnapshot = null;
            }
            case 111 -> {
                if (!battle.containsKey("level") || packet.remaining() < 27) break;
                int uid = Byte.toUnsignedInt(packet.get());
                if (uid == 0) break;
                int health = packet.getInt();
                packet.getShort(); // Actor state.
                packet.getFloat(); // Spawn parameter.
                float x = readFinite(packet), y = readFinite(packet), z = readFinite(packet), yaw = readFinite(packet);
                if (uid != localUid) {
                    Peer peer = peers.computeIfAbsent(uid, unused -> new Peer());
                    peer.pose = new RemotePose(x, y, z, yaw);
                    peer.spawnRevision = ++peerSpawnRevision;
                    peer.health = health;
                    peer.buttons = BattleMotion.ON_GROUND;
                    peer.flying = false;
                    peer.active = true;
                    updatePeer(peer);
                    break;
                }
                battle.put("x", x);
                battle.put("y", y);
                battle.put("z", z);
                battle.put("yaw", yaw);
                battle.put("health", health);
                battle.put("spawnRevision", ((Number) battle.getOrDefault("spawnRevision", 0)).intValue() + 1);
                resetReloads();
                effects.clear();
                battle.remove("effects");
                battle.remove("shield");
                setBattle("spawned", true);
            }
            case 128 -> {
                if (packet.remaining() < 2) break;
                Peer peer = peers.get(Byte.toUnsignedInt(packet.get()));
                int slot = Byte.toUnsignedInt(packet.get()) + 1;
                if (peer != null && slot <= 12 && peer.selectedSlot != slot) {
                    peer.selectedSlot = slot;
                    updatePeer(peer);
                }
            }
            case 143 -> {
                try {
                    int[] clip = readReloadedClip(packet, loadoutSlots);
                    if (clip != null && Boolean.TRUE.equals(reloadRequests.get(clip[0]))) {
                        recordReload(clip[0], clip[1], false);
                    }
                } catch (IOException | BufferUnderflowException ignored) { }
            }
            case 175 -> {
                if (!packet.hasRemaining()) break;
                int slot = Byte.toUnsignedInt(packet.get());
                if (!reloadRequests.containsKey(slot)) break;
                reloadRequests.put(slot, true);
                // Minimal game init omits item IDs. SC175 confirms acceptance by slot;
                // use the SC103 capacity after the server cooldown in that mode.
                if (!loadoutSlots.containsValue(slot) && battle.get("equipment") instanceof Map<?, ?> equipment
                        && equipment.get(slot) instanceof Map<?, ?> item && item.get("ammo") instanceof Integer capacity
                        && capacity > 0) recordReload(slot, capacity, true);
            }
            case 158 -> {
                if (!battle.containsKey("level") || packet.remaining() < 10) break;
                int uid = Byte.toUnsignedInt(packet.get());
                if (packet.get() != 0) break;
                int maxHealth = Math.max(1, packet.getInt());
                int health = Math.max(0, Math.min(maxHealth, packet.getInt()));
                if (uid != localUid) {
                    Peer peer = peers.get(uid);
                    if (peer != null && peer.health != health) {
                        peer.health = health;
                        peerSnapshot = null;
                    }
                    break;
                }
                setBattle("health", health);
                if (packet.remaining() >= 4) {
                    packet.getShort(); // Shield capacity.
                    setBattle("shield", Short.toUnsignedInt(packet.getShort()));
                }
            }
            case 155 -> {
                if (!battle.containsKey("level") || packet.remaining() < 6 || Byte.toUnsignedInt(packet.get()) != localUid) break;
                packet.position(packet.position() + 3);
                if (effects.remove(Byte.toUnsignedInt(packet.get())) != null) setBattle("effects", new LinkedHashMap<>(effects));
            }
            case 162 -> {
                if (!battle.containsKey("level")) break;
                var effect = readBattleEffect(packet, localUid);
                if (effect != null) {
                    effects.put(effect.id(), Map.of("seconds", effect.seconds(), "speed", effect.speed(), "revision", ++effectRevision));
                    setBattle("effects", new LinkedHashMap<>(effects));
                }
            }
            case 185 -> {
                if (!battle.containsKey("level")) break;
                var device = readPlacedSkill(packet);
                if (device == null) break;
                placedSkills.put(++effectRevision, device);
                if (placedSkills.size() > 32) placedSkills.remove(placedSkills.keySet().iterator().next());
                setBattle("placedSkills", new LinkedHashMap<>(placedSkills));
            }
            case 160 -> {
                if (!battle.containsKey("level") || packet.remaining() < 4 || Byte.toUnsignedInt(packet.get()) != localUid) break;
                int slot = Byte.toUnsignedInt(packet.get());
                if (packet.get() == 1 && packet.get() == 1 && slot >= 1 && slot <= 36) {
                    consumeMedicine(slot);
                    slotActivations.put(slot, ++actionRevision);
                    setBattle("activations", new LinkedHashMap<>(slotActivations));
                }
            }
            case 165 -> {
                if (!battle.containsKey("level")) break;
                packet.getShort(); // Kill limit.
                battle.put("red", Short.toUnsignedInt(packet.getShort()));
                setBattle("blue", Short.toUnsignedInt(packet.getShort()));
            }
            case 231 -> setBattle("time", Math.max(0, readFinite(packet)));
            case 131 -> setBattle("ended", true);
            case 12 -> {
                battle.clear();
                clearPeers();
                resetReloads();
                pingSent = 0;
                battleChanged = false;
                replies.put("leftGame", true);
            }
            default -> { }
        }
    }

    private void clearPeers() {
        peers.clear();
        peerSnapshot = null;
        peerSpawnRevision = 0;
        peerWeapons.clear();
        advertisedWeapons.clear();
    }

    private void updatePeer(Peer peer) {
        peerSnapshot = null;
        String resource = peer.weapon();
        if (!resource.isEmpty() && advertisedWeapons.add(resource)) peerWeapons.add(resource);
    }

    private void initPeer(int uid, int health, RemotePose pose, Map<Integer, Object> equipment, boolean active) {
        if (uid == localUid) {
            // SC106 repeats the equipped weapons when SC103 is absent or uses an older layout.
            if (!equipment.isEmpty()) {
                var merged = new LinkedHashMap<Integer, Object>(equipment);
                if (battle.get("equipment") instanceof Map<?, ?> current) {
                    current.forEach((slot, item) -> merged.put((Integer) slot, item));
                }
                setBattle("equipment", merged);
            }
            return;
        }
        Peer peer = peers.computeIfAbsent(uid, unused -> new Peer());
        if (peer.pose == null) {
            peer.pose = pose;
            peer.spawnRevision = ++peerSpawnRevision;
            peer.health = health;
            peer.active = active;
        }
        if (peer.equipment.isEmpty()) peer.equipment = equipment;
        updatePeer(peer);
    }

    synchronized List<RemotePlayer> remotePlayers() {
        if (peerSnapshot == null) {
            var players = new ArrayList<RemotePlayer>(peers.size());
            for (var entry : peers.entrySet()) {
                Peer peer = entry.getValue();
                if (peer.active && peer.pose != null && peer.health > 0) {
                    players.add(new RemotePlayer(entry.getKey(), peer.appearance, peer.weapon(), peer.device, peer.pose,
                            peer.spawnRevision, peer.buttons, peer.flying));
                }
            }
            peerSnapshot = List.copyOf(players);
        }
        return peerSnapshot;
    }

    private static boolean applyMovement(Peer peer, ByteBuffer packet) {
        packet.get(); // Server delta duration.
        int flags = Byte.toUnsignedInt(packet.get());
        int bytes = (flags & 1) + ((flags & 8) == 0 ? 0 : 2) + ((flags & 4) == 0 ? 0 : 6) + ((flags & 2) == 0 ? 0 : 4);
        if (packet.remaining() < bytes) return false;
        RemotePose previous = peer.pose;
        int buttons = (flags & 1) != 0 ? Byte.toUnsignedInt(packet.get()) : peer.buttons;
        float yaw = previous == null ? 0 : previous.yaw();
        if ((flags & 8) != 0) packet.getShort(); // Ping, before the position and facing fields.
        RemotePose next = previous;
        if ((flags & 4) != 0) {
            next = new RemotePose(packet.getShort() / 256f, packet.getShort() / 256f, packet.getShort() / 256f, yaw);
        }
        if ((flags & 2) != 0) {
            yaw = readYaw(packet);
            packet.getShort(); // Aim pitch.
        }
        if (next != null && yaw != next.yaw()) next = new RemotePose(next.x(), next.y(), next.z(), yaw);
        boolean flying = (flags & 0x10) != 0;
        if (java.util.Objects.equals(previous, next) && buttons == peer.buttons && flying == peer.flying) return false;
        peer.pose = next;
        peer.buttons = buttons;
        peer.flying = flying;
        return true;
    }

    private static float readYaw(ByteBuffer packet) { return Short.toUnsignedInt(packet.getShort()) / 8192f; }

    record BattleEffect(int id, float seconds, float speed) {}

    static BattleEffect readBattleEffect(ByteBuffer packet, int localUid) {
        if (packet.remaining() < 8) return null;
        // Object delta flags are big-endian, while the parameters are little-endian.
        int flags = Integer.reverseBytes(packet.getInt());
        int caster = Byte.toUnsignedInt(packet.get()), target = Byte.toUnsignedInt(packet.get());
        if (target != localUid || caster != localUid) return null;
        int ability;
        float duration, speed = 0;
        switch (flags) {
            case 0x0101800B -> {
                if (packet.remaining() < 11) return null;
                packet.get(); // Equipped slot.
                ability = Byte.toUnsignedInt(packet.get());
                packet.get();
                duration = packet.getFloat();
                float parameter = packet.getFloat();
                if (ability == 9 && Float.isFinite(parameter)) speed = Math.max(0, Math.min(20, parameter));
            }
            case 0x01008003 -> {
                if (packet.remaining() < 6) return null;
                ability = Byte.toUnsignedInt(packet.get());
                packet.get();
                duration = packet.getFloat();
            }
            case 0x0100800B -> {
                if (packet.remaining() < 7) return null;
                packet.get();
                ability = Byte.toUnsignedInt(packet.get());
                packet.get();
                duration = packet.getFloat();
            }
            default -> { return null; }
        }
        return Float.isFinite(duration) && duration > 0 && duration <= 60 ? new BattleEffect(ability, duration, speed) : null;
    }

    static Map<String, Object> readPlacedSkill(ByteBuffer packet) {
        if (packet.remaining() < 17) return null;
        packet.get(); // Caster. The same relay also places devices cast by teammates or enemies.
        int kind = Byte.toUnsignedInt(packet.get());
        if ((kind != 1 && kind != 2) || packet.get() != 1) return null;
        packet.get(); // Equipped slot.
        float x = packet.getShort() / 256f, y = packet.getShort() / 256f, z = packet.getShort() / 256f;
        // The last seven bytes are the beacon's total healing budget and three reserved bytes.
        int parameter = packet.getInt(packet.limit() - 7);
        int seconds = kind == 1 ? 180 : 64; // Server caps trap life and beacon pulse count.
        return Map.of("kind", kind, "x", x, "y", y, "z", z, "seconds", seconds, "parameter", parameter);
    }

    static Map<Integer, Object> readBattleEquipment(ByteBuffer packet) throws IOException {
        packet.get(); // Team.
        packet.getLong(); // Character ID.
        LobbyPackets.string(packet, 63);
        packet.getInt(); // Character level.
        packet.getInt(); // Rank type.
        packet.get(); // Rank level.
        packet.getLong(); // Reserved ID.
        LobbyPackets.string(packet, 255);
        packet.get(); // Profession.
        packet.get(); // Reserved.
        packet.getInt(); // Max health.
        for (int i = 0; i < 4; i++) packet.getFloat(); // Movement scalars.
        return readEquipmentBlock(packet);
    }

    private static Map<Integer, Object> readEquipmentBlock(ByteBuffer packet) throws IOException {
        int count = packet.getInt();
        if (count < 0 || count > 36) throw malformed();
        var equipment = new LinkedHashMap<Integer, Object>();
        for (int i = 0; i < count; i++) {
            int slot = Byte.toUnsignedInt(packet.get());
            int type = Byte.toUnsignedInt(packet.get());
            int subtype = Byte.toUnsignedInt(packet.get());
            String resource = LobbyPackets.string(packet, 63);
            String display = LobbyPackets.string(packet, 255);
            float cooldown = readFinite(packet);
            float range = readFinite(packet);
            int ammo = -1;
            float fireTime = .18f;
            boolean usable = true;
            if (type == 1) {
                usable = packet.get() != 0;
            } else if (type == 3) {
                ammo = Short.toUnsignedInt(packet.getShort());
            } else if (type == 2) {
                fireTime = readFinite(packet);
                int clip = packet.getInt();
                if (subtype != 6 && subtype != 13) {
                    ammo = Math.max(0, clip);
                    packet.getFloat(); // Spread.
                    packet.get(); // Flags.
                    packet.getInt();
                    packet.getInt();
                    packet.getInt();
                }
                packet.get(); // Refit level.
                packet.get(); // Grade.
                int extraValues = switch (subtype) {
                    case 1, 3, 5, 6, 13, 15 -> 0;
                    case 4 -> 1;
                    case 2 -> 2;
                    case 11, 12 -> 4;
                    case 10, 16 -> 6;
                    case 14 -> 7;
                    default -> throw malformed();
                };
                for (int j = 0; j < extraValues; j++) packet.getInt();
            } else {
                throw malformed();
            }
            if (slot >= 1 && slot <= 36 && resource.matches("[A-Za-z0-9_-]{1,63}")) {
                equipment.put(slot, Map.of("resource", resource, "name", display, "type", type, "ammo", ammo,
                        "cooldown", cooldown, "fireTime", fireTime, "subtype", subtype, "range", range, "usable", usable));
            }
        }
        return equipment;
    }

    static Map<String, Object> readBackDevice(ByteBuffer packet) throws IOException {
        readAppearance(packet);
        BackDevice device = readDeviceResource(packet);
        var result = new LinkedHashMap<String, Object>();
        if (device != null) {
            result.put("model", device.model());
            result.put("animation", device.animation());
        }
        try {
            for (int i = 0; i < 6; i++) LobbyPackets.string(packet, 255); // Gestures.
            for (int i = 0; i < 4; i++) packet.getInt();
            int count = packet.getInt();
            if (count >= 17 && count <= 64 && packet.remaining() >= count * Float.BYTES) {
                var motion = new LinkedHashMap<Integer, Object>();
                boolean valid = true;
                for (int i = 1; i <= count; i++) {
                    float value = packet.getFloat();
                    if (i <= 17) {
                        valid &= Float.isFinite(value);
                        motion.put(i, value);
                    }
                }
                if (valid) result.put("motion", motion);
            }
        } catch (IOException | BufferUnderflowException ignored) {
            // Keep the decoded model if the optional motion block is incomplete.
        }
        return result;
    }

    private static BackDevice readDeviceResource(ByteBuffer packet) throws IOException {
        BackDevice device = null;
        for (int i = 0; i < 5; i++) {
            BackDevice candidate = BackDevice.parse(LobbyPackets.string(packet, 255));
            if (device == null) device = candidate;
        }
        return device;
    }

    private static String readAppearance(ByteBuffer packet) throws IOException {
        var parts = new String[18];
        for (int i = 0; i < parts.length; i++) {
            int start = packet.position();
            // The server writes UTF-8 blobs with int32 lengths. Older captures inline Lua tables.
            if (packet.remaining() >= 4 && packet.get(start + 2) == 0 && packet.get(start + 3) == 0) {
                parts[i] = LobbyPackets.string(packet, 65535);
            } else {
                skipAvatarPart(packet);
                byte[] data = new byte[packet.position() - start];
                packet.position(start);
                packet.get(data);
                parts[i] = new String(data, java.nio.charset.StandardCharsets.UTF_8);
            }
            parts[i] = parts[i].replace("\0", "");
        }
        return String.join("\0", parts);
    }

    private static void skipAvatarPart(ByteBuffer packet) throws IOException {
        int depth = 0, quote = 0;
        boolean escaped = false;
        for (int i = 0; i < 65536; i++) {
            int ch = Byte.toUnsignedInt(packet.get());
            if (quote != 0) {
                if (escaped) escaped = false;
                else if (ch == '\\') escaped = true;
                else if (ch == quote) quote = 0;
            } else if (ch == '{') {
                depth++;
            } else if (ch == '}') {
                if (--depth == 0) return;
                if (depth < 0) break;
            } else if (depth == 0) {
                if (ch != ' ' && ch != 9 && ch != 10 && ch != 13) break;
            } else if (ch == '\'' || ch == '"') {
                quote = ch;
            }
        }
        throw malformed();
    }

    private void consumeMedicine(int slot) {
        if (!(battle.get("equipment") instanceof Map<?, ?> equipment)
                || !(equipment.get(slot) instanceof Map<?, ?> item)
                || !Integer.valueOf(3).equals(item.get("type"))
                || !(item.get("ammo") instanceof Integer count)) return;
        var updated = new LinkedHashMap<Object, Object>(equipment);
        var medicine = new LinkedHashMap<Object, Object>(item);
        medicine.put("ammo", Math.max(0, count - 1));
        updated.put(slot, medicine);
        setBattle("equipment", updated);
    }

    @FunctionalInterface
    private interface PlayerReceiver {
        void accept(int uid, int health, RemotePose pose, Map<Integer, Object> equipment, boolean active);
    }

    static Map<Long, Integer> readLoadoutSlots(ByteBuffer packet) throws IOException {
        readPlayers(packet, null);
        return readWeaponGroups(packet);
    }

    private static void readPlayers(ByteBuffer packet, PlayerReceiver receiver) throws IOException {
        packet.position(packet.position() + 3); // Header after local UID.
        int entries = 0;
        for (int uid; (uid = Byte.toUnsignedInt(packet.get())) != 0; ) {
            if (++entries > 64) throw malformed();
            LobbyPackets.string(packet, 63);
            packet.get();
            int team = Byte.toUnsignedInt(packet.get());
            packet.get();
            packet.getShort();
            int health = packet.getInt();
            packet.getShort(); // Actor state.
            packet.getInt(); // Kills and deaths.
            float x = readFinite(packet), y = readFinite(packet), z = readFinite(packet);
            float qx = readFinite(packet), qy = readFinite(packet), qz = readFinite(packet), qw = readFinite(packet);
            float yaw = (float) -Math.atan2(2f * (qw * qy + qx * qz), 1f - 2f * (qy * qy + qx * qx));
            var equipment = readEquipmentBlock(packet);
            boolean active = packet.get() != 0;
            packet.get(); // Entering flag.
            boolean transformReady = packet.get() != 0;
            if (receiver != null) receiver.accept(uid, health, new RemotePose(x, y, z, yaw), equipment,
                    active && transformReady && team != 2);
        }
    }

    private static Map<Long, Integer> readWeaponGroups(ByteBuffer packet) throws IOException {
        packet.position(packet.position() + 12); // Initialization fields before the weapon groups.
        var result = new LinkedHashMap<Long, Integer>();
        for (int group = 0; group < 3; group++) {
            int count = packet.getInt();
            if (count < 0 || count > 12) throw malformed();
            for (int i = 0; i < count; i++) {
                int slot = Byte.toUnsignedInt(packet.get());
                packet.get(); // Item type.
                long itemId = packet.getLong();
                LobbyPackets.string(packet, 63); // Resource.
                packet.get(); // Grade.
                LobbyPackets.string(packet, 255); // Display name.
                packet.get(); // Subtype.
                int properties = packet.getInt();
                if (properties < 0 || properties > 64) throw malformed();
                for (int j = 0; j < properties; j++) {
                    LobbyPackets.string(packet, 31);
                    packet.getLong(); // Value and max, both int32.
                }
                if (slot >= 1 && slot <= 12) result.put(itemId, slot);
            }
        }
        return result;
    }

    static int[] readReloadedClip(ByteBuffer packet, Map<Long, Integer> loadout) throws IOException {
        Integer slot = loadout.get(packet.getLong());
        String property = LobbyPackets.string(packet, 31);
        int rounds = packet.getInt();
        int state = Byte.toUnsignedInt(packet.get());
        if (slot == null || !property.equals("ammo_in_clip") || rounds < 0 || state != 1 || packet.hasRemaining()) return null;
        return new int[]{slot, rounds};
    }

    private void recordReload(int slot, int rounds, boolean waitForCooldown) {
        reloadRequests.remove(slot);
        reloadedClips.put(slot, Map.of("ammo", rounds, "revision", ++clipRevision, "waitForCooldown", waitForCooldown));
        setBattle("reloadedClips", new LinkedHashMap<>(reloadedClips));
    }

    private void resetReloads() {
        reloadRequests.clear();
        reloadedClips.clear();
        battle.remove("reloadedClips");
    }

    private static float readFinite(ByteBuffer packet) throws IOException {
        float value = packet.getFloat();
        if (!Float.isFinite(value)) throw malformed();
        return value;
    }

    private void setBattle(String key, Object value) {
        if (!battle.containsKey("level")) return;
        battle.put(key, value);
        battleChanged = true;
    }

    synchronized void movement(BattleMotion.Sample sample) throws IOException {
        if (Boolean.TRUE.equals(battle.get("spawned")) && !Boolean.TRUE.equals(battle.get("ended"))) {
            send(movementPacket(sample));
        }
    }

    synchronized void fire(BattleScene.Shot shot) throws IOException {
        if (Boolean.TRUE.equals(battle.get("spawned")) && !Boolean.TRUE.equals(battle.get("ended"))) send(shotPacket(shot));
    }

    static byte[] shotPacket(BattleScene.Shot shot) {
        float horizontal = (float) Math.cos(shot.pitch());
        return GameLogin.littleEndian(27).putShort((short) 106).put((byte) 1)
                .putShort(rawPosition(shot.x())).putShort(rawPosition(shot.y())).putShort(rawPosition(shot.z()))
                .putShort(rawAngle(shot.yaw())).putShort(rawAngle(shot.pitch())).put((byte) shot.slot())
                .putFloat((float) Math.sin(shot.yaw()) * horizontal).putFloat((float) Math.sin(shot.pitch()))
                .putFloat(-(float) Math.cos(shot.yaw()) * horizontal).put((byte) 0).array();
    }

    synchronized void placeSkill(int slot, float x, float y, float z) throws IOException {
        if (slot < 1 || slot > 36) throw malformed();
        send(placementPacket(slot, x, y, z));
    }

    static byte[] placementPacket(int slot, float x, float y, float z) {
        return GameLogin.littleEndian(10).putShort((short) 152).put((byte) 1).put((byte) slot)
                .putShort(rawPosition(x)).putShort(rawPosition(y)).putShort(rawPosition(z)).array();
    }

    static byte[] movementPacket(BattleMotion.Sample sample) {
        // CS105 has input (01), quantized position (04), and facing (02), in that order.
        return GameLogin.littleEndian(15).putShort((short) 105).put((byte) sample.duration()).put((byte) (sample.backDevice() ? 0x17 : 0x07))
                .put((byte) sample.buttons()).putShort(rawPosition(sample.x())).putShort(rawPosition(sample.y()))
                .putShort(rawPosition(sample.z())).putShort(rawAngle(sample.yaw())).putShort(rawAngle(-sample.pitch())).array();
    }

    private static short rawPosition(float value) {
        return (short) Math.max(Short.MIN_VALUE + 1, Math.min(Short.MAX_VALUE, Math.round(value * 256f)));
    }

    private static short rawAngle(float angle) {
        double turn = 2 * Math.PI;
        return (short) Math.round(((angle % turn + turn) % turn) * 8192);
    }

    synchronized void gameCommand(String action, int slot) throws IOException {
        switch (action) {
            case "start" -> command(10, -1);
            case "enter" -> command(100, -1);
            case "loaded" -> command(103, -1);
            case "spawned" -> {
                command(137, -1);
                command(141, -1);
            }
            case "ping" -> {
                pingSent = System.nanoTime();
                command(104, -1);
            }
            case "weapon" -> {
                if (slot < 1 || slot > 12) throw malformed();
                command(120, slot - 1);
            }
            case "quick_slot" -> {
                if (slot < 1 || slot > 36) throw malformed();
                command(136, slot);
            }
            case "reload" -> {
                if (slot < 1 || slot > 12) throw malformed();
                command(117, -1);
                reloadRequests.put(slot, false);
            }
            case "leave" -> command(121, -1);
            default -> throw new IOException("无效的对局操作");
        }
    }

    private Map<String, Object> readRoom(ByteBuffer packet, boolean delta) throws IOException {
        long host = packet.getLong();
        if (delta && packet.getInt() != 0x1fffe) throw malformed();
        var info = LobbyPackets.readRoom(packet, roomUid, true);
        info.put("HostId", host);
        info.put("SpawnTime", room.getOrDefault("SpawnTime", 3)); // The room descriptor omits this option.
        return info;
    }

    synchronized void options(ByteBuffer packet, int spawnTime) throws IOException {
        send(packet.array());
        room = new LinkedHashMap<>(room);
        room.put("SpawnTime", spawnTime);
    }

    synchronized boolean disconnected() { return closed || failure != null; }

    private void checkConnection() throws IOException {
        if (failure != null) throw new IOException(failure);
        if (closed) throw new IOException("练习赛房间连接已断开");
    }

    synchronized Map<String, Object> poll() throws IOException {
        checkConnection();
        if (!changed && !battleChanged && replies.isEmpty() && peerWeapons.isEmpty()) return Map.of();
        var snapshot = new LinkedHashMap<String, Object>();
        if (changed) {
            snapshot.put("room", room);
            snapshot.put("slots", slots);
            changed = false;
        }
        if (battleChanged) {
            snapshot.put("battle", new LinkedHashMap<>(battle));
            battleChanged = false;
        }
        if (!peerWeapons.isEmpty()) {
            var weapons = new LinkedHashMap<Integer, String>();
            for (String resource : peerWeapons) weapons.put(weapons.size() + 1, resource);
            snapshot.put("peerWeapons", weapons);
            peerWeapons.clear();
        }
        if (!replies.isEmpty()) {
            snapshot.put("replies", replies);
            replies = new LinkedHashMap<>();
        }
        return snapshot;
    }

    synchronized void command(int type, int value) throws IOException {
        ByteBuffer data = GameLogin.littleEndian(value < 0 ? 2 : 3).putShort((short) type);
        if (value >= 0) data.put((byte) value);
        send(data.array());
    }

    private synchronized void send(byte[] data) throws IOException {
        checkConnection();
        for (int i = 0; i < data.length; i++) {
            int plain = data[i] & 255;
            data[i] = (byte) (plain ^ outbound);
            outbound = crcEntry(plain) ^ (outbound >>> 8);
        }
        try {
            GameLogin.writeGameFrame(socket, data);
        } catch (IOException error) {
            failure = "练习赛房间连接已断开";
            throw new IOException(failure, error);
        }
    }

    private ByteBuffer receive() throws IOException {
        int length = GameLogin.readFrameLength(input);
        if (length < 2 || length > 65536) throw malformed();
        ByteBuffer data = GameLogin.readPayload(input, length);
        for (int i = 0; i < length; i++) {
            int plain = (data.get(i) ^ inbound) & 255;
            data.put(i, (byte) plain);
            inbound = crcEntry(plain) ^ (inbound >>> 8);
        }
        return data;
    }

    private static final int[] CRC = buildCrcTable();

    private static int[] buildCrcTable() {
        int[] table = new int[256];
        for (int i = 0; i < table.length; i++) {
            int value = i;
            for (int bit = 0; bit < 8; bit++) {
                value = (value >>> 1) ^ ((value & 1) != 0 ? 0xedb88320 : 0);
            }
            table[i] = value;
        }
        return table;
    }

    private static int crcEntry(int value) { return CRC[value]; }
    private static IOException malformed() { return new IOException("练习赛房间数据格式无效"); }

    @Override public synchronized void close() throws IOException {
        closed = true;
        socket.close();
    }
}