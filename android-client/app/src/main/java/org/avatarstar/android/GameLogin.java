package org.avatarstar.android;

import java.io.Closeable;
import java.io.DataInputStream;
import java.io.IOException;
import java.math.BigInteger;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.charset.StandardCharsets;
import java.security.GeneralSecurityException;
import java.security.SecureRandom;
import java.util.Arrays;
import java.util.Map;
import javax.crypto.Cipher;
import javax.crypto.spec.SecretKeySpec;

/** The Windows launcher's account login followed by the game server's token login. */
final class GameLogin {
    static final String HOST = "wasted.de5.net";
    static final int LOGIN_PORT = 9531;
    static final int GAME_PORT = 9532;
    private static final int TIMEOUT = 10_000;
    private static final int RESUME_TIMEOUT = 2_500;
    private static final int LOGIN_PACKET = 3;
    private static final byte[] NONCE_KEY = {0, 1, 2, 3, 4, 5, 6, 7};
    private static final BigInteger GENERATOR = new BigInteger("CE0835F012503743", 16);
    private static final BigInteger MODULUS = new BigInteger("E09082D102CAC731", 16);
    private static final SecureRandom RANDOM = new SecureRandom();

    private final String host;
    private final int loginPort;
    private final int gamePort;

    GameLogin(String host, int loginPort, int gamePort) {
        this.host = host;
        this.loginPort = loginPort;
        this.gamePort = gamePort;
    }

    Session authenticate(String username, String password, String version) throws IOException {
        String token = requestToken(username, password);
        try {
            return loginGame(version, token);
        } catch (GeneralSecurityException error) {
            throw new IOException("无法建立游戏服加密会话", error);
        }
    }

    private String requestToken(String username, String password) throws IOException {
        byte[] name = utf8(username);
        byte[] secret = utf8(password);
        ByteBuffer packet = littleEndian(13 + name.length + secret.length);
        packet.putShort((short) packet.capacity()).put((byte) LOGIN_PACKET);
        putString(packet, name);
        putString(packet, secret);
        Arrays.fill(secret, (byte) 0);
        packet.put((byte) 0).put((byte) 0); // optional verification fields
        try (Socket socket = connect(loginPort)) {
            socket.getOutputStream().write(packet.array());
            DataInputStream input = new DataInputStream(socket.getInputStream());
            int length = Short.toUnsignedInt(Short.reverseBytes(input.readShort()));
            if (length < 7 || length > Short.MAX_VALUE) throw new IOException("登录服应答长度无效");
            ByteBuffer reply = readPayload(input, length - 2);
            if ((reply.get() & 255) != LOGIN_PACKET) throw new IOException("登录服应答类型无效");
            int code = reply.getInt();
            if (code != 0) {
                throw new IOException(switch (code) {
                    case 1001 -> "登录服内部错误";
                    case 1103 -> "账号或密码错误";
                    case 1105 -> "账号无效";
                    case 1107 -> "账号已锁定";
                    default -> "登录服错误 " + code;
                });
            }
            if (!reply.hasRemaining()) throw new IOException("登录服未返回会话凭证");
            reply.get(); // additional login flags
            String token = readString(reply);
            if (token.isEmpty()) throw new IOException("登录服未返回会话凭证");
            return token;
        } finally {
            Arrays.fill(packet.array(), (byte) 0);
        }
    }

    private Session loginGame(String version, String token) throws IOException, GeneralSecurityException {
        Socket socket = connect(gamePort);
        boolean authenticated = false;
        try {
            byte[] exponentBytes = new byte[8];
            for (int index = 0; index < exponentBytes.length; index++) {
                exponentBytes[index] = (byte) (RANDOM.nextInt(255) + 1);
            }
            BigInteger exponent = new BigInteger(1, exponentBytes);
            byte[] hello = new byte[9];
            hello[0] = (byte) RANDOM.nextInt(256);
            byte[] nonce = des(fixedWidth(GENERATOR.modPow(exponent, MODULUS)), NONCE_KEY, true);
            System.arraycopy(nonce, 0, hello, 1, nonce.length);
            writeGameFrame(socket, handshakeXor(hello, 0x54425749, true));

            DataInputStream input = new DataInputStream(socket.getInputStream());
            if (readFrameLength(input) != 9) throw new IOException("游戏服握手应答无效");
            byte[] response = handshakeXor(readPayload(input, 9).array(), 0x57495442, false);
            BigInteger remote = new BigInteger(1, des(Arrays.copyOfRange(response, 1, 9), NONCE_KEY, false));
            if (remote.signum() == 0 || remote.compareTo(MODULUS) >= 0) throw new IOException("游戏服握手参数无效");
            byte[] sessionKey = fixedWidth(remote.modPow(exponent, MODULUS));

            byte[] versionBytes = utf8(version);
            byte[] tokenBytes = utf8(token);
            ByteBuffer login = littleEndian(9 + versionBytes.length + tokenBytes.length);
            putString(login, versionBytes);
            login.put((byte) 1);
            putString(login, tokenBytes);
            writeGameFrame(socket, des(login.array(), sessionKey, true));

            byte[] encryptedReply = readPayload(input, readFrameLength(input)).array();
            ByteBuffer result = ByteBuffer.wrap(des(encryptedReply, sessionKey, false)).order(ByteOrder.LITTLE_ENDIAN);
            if (result.remaining() < 16) throw new IOException("游戏服登录应答无效");
            int accepted = result.getInt();
            long sessionId = result.getLong();
            readString(result); // Server status text is not shown verbatim.
            if (accepted == 0 || sessionId == 0) throw new IOException("游戏服拒绝了本次登录");
            Session session = new Session(socket, input, sessionKey);
            authenticated = true;
            return session;
        } finally {
            if (!authenticated) socket.close();
        }
    }

    private Socket connect(int port) throws IOException {
        Socket socket = new Socket();
        try {
            socket.connect(new InetSocketAddress(host, port), TIMEOUT);
            socket.setSoTimeout(TIMEOUT);
            return socket;
        } catch (IOException error) {
            socket.close();
            String service = port == loginPort ? "登录服" : "游戏服";
            throw new IOException("无法连接" + service + "（" + host + ":" + port + "）", error);
        }
    }

    static void writeGameFrame(Socket socket, byte[] data) throws IOException {
        byte[] frame = new byte[data.length + 3];
        int remaining = data.length;
        int offset = 0;
        do {
            int low = remaining & 127;
            remaining >>>= 7;
            frame[offset++] = (byte) (low | (remaining == 0 ? 0 : 128));
        } while (remaining != 0);
        System.arraycopy(data, 0, frame, offset, data.length);
        socket.getOutputStream().write(frame, 0, offset + data.length);
    }

    static int readFrameLength(DataInputStream input) throws IOException {
        int result = 0;
        for (int shift = 0; shift < 21; shift += 7) {
            int value = input.readUnsignedByte();
            result |= (value & 127) << shift;
            if ((value & 128) == 0) {
                if (result > 0) return result;
                break;
            }
        }
        throw new IOException("游戏服应答长度无效");
    }

    private static byte[] handshakeXor(byte[] data, int state, boolean encrypt) {
        for (int index = 0; index < data.length; index++) {
            byte xored = (byte) (data[index] ^ state);
            int crc = (encrypt ? data[index] : xored) & 255;
            for (int bit = 0; bit < 8; bit++) crc = (crc >>> 1) ^ ((crc & 1) == 0 ? 0 : 0xedb88320);
            data[index] = xored;
            state = crc ^ (state >>> 8);
        }
        return data;
    }

    private static byte[] des(byte[] data, byte[] key, boolean encrypt) throws GeneralSecurityException {
        Cipher cipher = Cipher.getInstance("DES/ECB/NoPadding");
        cipher.init(Cipher.ENCRYPT_MODE, new SecretKeySpec(key, "DES"));
        byte[] iv = new byte[8];
        byte[] result = new byte[data.length];
        for (int pos = 0; pos < data.length; pos += iv.length) {
            byte[] mask = cipher.doFinal(iv);
            int block = Math.min(iv.length, data.length - pos);
            for (int index = 0; index < block; index++) result[pos + index] = (byte) (data[pos + index] ^ mask[index]);
            if (block == iv.length) System.arraycopy(encrypt ? result : data, pos, iv, 0, iv.length);
        }
        return result;
    }

    private static byte[] fixedWidth(BigInteger number) {
        byte[] result = new byte[8];
        byte[] bytes = number.toByteArray();
        int count = Math.min(bytes.length, result.length);
        System.arraycopy(bytes, bytes.length - count, result, result.length - count, count);
        return result;
    }

    static byte[] utf8(String value) { return value.getBytes(StandardCharsets.UTF_8); }
    static ByteBuffer littleEndian(int size) { return ByteBuffer.allocate(size).order(ByteOrder.LITTLE_ENDIAN); }

    static ByteBuffer readPayload(DataInputStream input, int length) throws IOException {
        ByteBuffer payload = littleEndian(length);
        input.readFully(payload.array());
        return payload;
    }

    static void putString(ByteBuffer packet, byte[] text) {
        packet.putInt(text.length).put(text);
    }

    private static String readString(ByteBuffer packet) throws IOException {
        if (packet.remaining() < 4) throw new IOException("登录应答字符串缺少长度");
        int length = packet.getInt();
        if (length < 0 || length > packet.remaining()) throw new IOException("登录应答字符串长度无效");
        byte[] bytes = new byte[length];
        packet.get(bytes);
        return new String(bytes, StandardCharsets.UTF_8);
    }

    static final class ConnectionLost extends IOException {
        ConnectionLost(IOException cause) {
            super("游戏服连接已中断，请确认刚才的操作结果后再试。", cause);
        }
    }

    static final class Session implements Closeable {
        private final Socket socket;
        private final DataInputStream input;
        private final byte[] key;
        private int rpcId;
        private int levelRevision;
        private long roleId;
        private PracticeRoomChannel practiceRoom;
        private Map<Integer, Object> lobbyLevels = Map.of();

        Session(Socket socket, DataInputStream input, byte[] key) {
            this.socket = socket;
            this.input = input;
            this.key = key;
        }

        long roleId() { return roleId; }
        boolean hasRoom() { return practiceRoom != null; }

        void checkConnection() throws IOException {
            int timeout = socket.getSoTimeout();
            socket.setSoTimeout(RESUME_TIMEOUT);
            try {
                // This read-only RPC works in both character selection and the lobby.
                rpc("player_list", Map.of());
            } finally {
                socket.setSoTimeout(timeout);
            }
        }

        boolean roomDisconnected() {
            return practiceRoom != null && practiceRoom.disconnected();
        }

        void closeRoom() throws IOException {
            var channel = practiceRoom;
            practiceRoom = null;
            if (channel != null) channel.close();
        }

        void enterLobby(long roleId) throws IOException {
            lobbyLevels = Map.of();
            levelRevision = 0;
            send(littleEndian(13).put((byte) 1).putLong(roleId).putInt(0).array());
            for (int packet = 0; packet < 128; packet++) {
                ByteBuffer reply = receive();
                switch (reply.get() & 255) {
                    case 1:
                        if (reply.remaining() < 8 || reply.getLong() != roleId) throw protocolError();
                        this.roleId = roleId;
                        return;
                    case 2:
                        throw new IOException("游戏服拒绝进入大厅，请重新选择角色");
                    case LobbyPackets.LEVELS:
                        receiveLobbyLevels(reply);
                        break;
                    default:
                        break;
                }
            }
            throw protocolError();
        }

        void logoutCharacter() throws IOException {
            try {
                leaveRoom();
            } catch (IOException ignored) {
                // leaveRoom detaches the room channel even when sending its leave request fails.
            }
            send(new byte[]{2});
            awaitLobbyPacket(2);
            roleId = 0;
            lobbyLevels = Map.of();
            levelRevision = 0;
        }

        String rpc(String name, Map<String, String> arguments) throws IOException {
            int id = ++rpcId;
            byte[] method = utf8(name);
            int size = 13 + method.length;
            for (var entry : arguments.entrySet()) size += 8 + utf8(entry.getKey()).length + utf8(entry.getValue()).length;
            ByteBuffer packet = littleEndian(size);
            packet.put((byte) 0).putInt(id);
            putString(packet, method);
            for (var entry : arguments.entrySet()) {
                putString(packet, utf8(entry.getKey()));
                putString(packet, utf8(entry.getValue()));
            }
            packet.putInt(0);
            send(packet.array());
            for (int received = 0; received < 128; received++) {
                ByteBuffer reply = receive();
                int type = reply.get() & 255;
                if (type == LobbyPackets.LEVELS) receiveLobbyLevels(reply);
                if (type != 0) continue;
                if (reply.remaining() < 4) throw protocolError();
                if (reply.getInt() == id) return readString(reply);
            }
            throw protocolError();
        }

        Map<String, Object> requestRoomList() throws IOException {
            send(new byte[]{LobbyPackets.ROOM_REFRESH});
            boolean acknowledged = false;
            for (int received = 0; received < 128; received++) {
                ByteBuffer reply = receive();
                switch (reply.get() & 255) {
                    case LobbyPackets.LEVELS -> receiveLobbyLevels(reply);
                    case LobbyPackets.ROOM_REFRESH -> {
                        if (!reply.hasRemaining()) throw protocolError();
                        int result = reply.get() & 255;
                        String detail = readString(reply);
                        if (result != 0) throw new IOException(detail.isBlank() ? "游戏服拒绝刷新房间列表" : detail);
                        acknowledged = true;
                    }
                    case LobbyPackets.ROOM_LIST -> {
                        // Lobby pushes can also be queued on the socket before the refresh reply.
                        if (acknowledged) {
                            return Map.of("levels", lobbyLevels, "levelRevision", levelRevision,
                                    "rooms", LobbyPackets.readRooms(reply));
                        }
                    }
                    default -> { }
                }
            }
            throw protocolError();
        }

        Map<String, Object> createRoom(LobbyPackets.RoomOptions options) throws IOException {
            send(options.packet(false).array());
            ByteBuffer reply = awaitLobbyPacket(54);
            int result = reply.getInt();
            if (result != 0) return Map.of("result", result, "message", "游戏服拒绝创建练习赛房间。");
            return enterRoom(reply.getInt(), options.password());
        }

        Map<String, Object> enterRoom(int uid, String password) throws IOException {
            closeRoom();
            if (uid == 0 || roleId == 0) throw protocolError();
            send(littleEndian(5).put((byte) 3).putInt(uid >>> 16).array());
            ByteBuffer reply = awaitLobbyPacket(3);
            int result = reply.getInt();
            if (result != 0) return Map.of("result", result, "message", "练习赛房间已关闭或频道暂时不可用。");
            reply.getInt(); // Reserved.
            int port = Short.toUnsignedInt(reply.getShort());
            String host = readString(reply);
            var joined = PracticeRoomChannel.connect(host, port, uid, password, roleId);
            if (joined.result() != 0) return Map.of("result", joined.result());
            practiceRoom = joined.channel();
            try {
                return practiceRoom.poll();
            } catch (IOException error) {
                closeRoom();
                throw error;
            }
        }

        Map<String, Object> pollRoom() throws IOException { return room().poll(); }
        java.util.List<PracticeRoomChannel.RemotePlayer> remotePlayers() {
            var channel = practiceRoom;
            return channel == null ? java.util.List.of() : channel.remotePlayers();
        }
        void roomOptions(LobbyPackets.RoomOptions options) throws IOException {
            room().options(options.packet(true), options.spawn());
        }
        void gameCommand(String action, int slot) throws IOException { room().gameCommand(action, slot); }
        void placeSkill(int slot, float x, float y, float z) throws IOException { room().placeSkill(slot, x, y, z); }
        void movement(BattleMotion.Sample sample) throws IOException { room().movement(sample); }
        void fire(BattleScene.Shot shot) throws IOException { room().fire(shot); }
        void roomReady(boolean ready) throws IOException { room().command(8, ready ? 1 : 0); }
        void roomSlot(int slot) throws IOException {
            if (slot < 1 || slot > 24) throw protocolError();
            room().command(12, slot);
        }
        void leaveRoom() throws IOException {
            try {
                if (practiceRoom != null) practiceRoom.command(3, -1);
            } finally {
                closeRoom();
            }
        }

        private PracticeRoomChannel room() throws IOException {
            if (practiceRoom == null) throw new IOException("当前没有加入练习赛房间");
            return practiceRoom;
        }

        private ByteBuffer awaitLobbyPacket(int wanted) throws IOException {
            for (int n = 0; n < 128; n++) {
                ByteBuffer reply = receive();
                int type = reply.get() & 255;
                if (type == wanted) {
                    int min = switch (wanted) {
                        case 2 -> 0;
                        case 54 -> 9;
                        default -> 4;
                    };
                    if (reply.remaining() < min || (wanted == 3 && reply.getInt(reply.position()) == 0
                            && reply.remaining() < 14)) throw protocolError();
                    return reply;
                }
                if (type == LobbyPackets.LEVELS) receiveLobbyLevels(reply);
            }
            throw protocolError();
        }

        private void receiveLobbyLevels(ByteBuffer reply) throws IOException {
            lobbyLevels = LobbyPackets.readLevels(reply);
            levelRevision++;
        }

        private void send(byte[] data) throws IOException {
            try {
                writeGameFrame(socket, des(data, key, true));
            } catch (IOException error) {
                throw new ConnectionLost(error);
            } catch (GeneralSecurityException error) {
                throw new IOException("无法加密游戏服数据", error);
            }
        }

        private ByteBuffer receive() throws IOException {
            byte[] payload;
            try {
                payload = readPayload(input, readFrameLength(input)).array();
            } catch (IOException error) {
                throw new ConnectionLost(error);
            }
            try {
                return ByteBuffer.wrap(des(payload, key, false)).order(ByteOrder.LITTLE_ENDIAN);
            } catch (GeneralSecurityException error) {
                throw new IOException("无法解密游戏服数据", error);
            }
        }

        private static IOException protocolError() { return new IOException("游戏服返回的数据格式无效"); }

        @Override public void close() throws IOException {
            try { closeRoom(); } finally { socket.close(); }
        }
    }
}
