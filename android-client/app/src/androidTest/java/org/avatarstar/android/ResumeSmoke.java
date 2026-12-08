package org.avatarstar.android;

import android.app.Activity;
import android.app.AlertDialog;
import android.app.Instrumentation;
import android.content.Intent;
import android.os.Bundle;
import android.os.SystemClock;
import android.util.Log;
import android.widget.TextView;

import java.io.DataInputStream;
import java.io.EOFException;
import java.io.IOException;
import java.lang.reflect.Field;
import java.lang.reflect.Method;
import java.math.BigInteger;
import java.net.InetAddress;
import java.net.ServerSocket;
import java.net.Socket;
import java.net.SocketException;
import java.nio.ByteBuffer;
import java.nio.charset.StandardCharsets;
import java.util.Map;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.function.BooleanSupplier;

/** Run on a device with the PDE archives installed. A loopback peer expires the game sockets. */
public class ResumeSmoke extends Instrumentation {
    private static final String LOGIN_STORE = "resume-smoke-login";
    private Peer peer;
    protected boolean testResume;
    private MainActivity activity;

    @Override public void onCreate(Bundle arguments) {
        super.onCreate(arguments);
        testResume = "true".equals(arguments.getString("resume"));
        start();
    }

    @Override public Activity newActivity(ClassLoader loader, String name, Intent intent)
            throws InstantiationException, IllegalAccessException, ClassNotFoundException {
        if (peer != null && name.equals(MainActivity.class.getName())) {
            return new MainActivity(new GameLogin("127.0.0.1", peer.account.getLocalPort(), peer.game.getLocalPort()), LOGIN_STORE);
        }
        return super.newActivity(loader, name, intent);
    }

    @Override public void onStart() {
        var result = new Bundle();
        try (var server = new Peer()) {
            peer = server;
            var remember = new RememberedLogin(getTargetContext(), LOGIN_STORE);
            remember.clear();
            try {
                var intent = new Intent(Intent.ACTION_MAIN).addCategory(Intent.CATEGORY_LAUNCHER)
                        .setClass(getTargetContext(), MainActivity.class).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
                activity = (MainActivity) startActivitySync(intent);
                waitUntil(() -> phase("login") && idle(), "PDE loaded");
                if (!Boolean.TRUE.equals(read(activity, "resumed"))) foreground();
                waitUntil(this::idle, "initial foreground");
                dispatch("input", "player", "resume-fixture");
                dispatch("input", "password", "fixture-only");
                dispatch("click", "btn_login", null);
                waitUntil(() -> phase("state_select_character"), "initial roster");
                check(remember.load().isEmpty(), "transient login should not be saved");

                background();
                foreground();
                waitUntil(() -> peer.rosters.get() >= 2 && idle(), "foreground probe completed");
                check(phase("state_select_character") && peer.logins.get() == 1 && message().isEmpty(), "healthy socket reused");

                background();
                peer.disconnectGame();
                foreground();
                waitUntil(() -> peer.logins.get() == 2 && idle(), "selector reauthenticated");
                check(phase("state_select_character") && message().isEmpty(), "roster remains usable after reconnect");
                dispatch("click", "role_1", null);
                waitUntil(this::idle, "role selected");
                peer.dropEnter = true;
                dispatch("click", "btn_enter", null);
                waitUntil(() -> peer.logins.get() == 3 && idle(), "write lost its reply and reconnected");
                check(phase("state_select_character") && peer.lobbyEntries.get() == 1
                        && message().contains("游戏服连接已中断"), "the interrupted request is not replayed");
                dismissDialog();
                dispatch("click", "btn_enter", null);
                waitUntil(() -> phase("state_lobby") && idle(), "original enter lobby flow after resume");

                background();
                peer.disconnectGame();
                foreground();
                waitUntil(() -> peer.logins.get() == 4 && peer.lobbyEntries.get() == 3 && phase("state_lobby") && idle(),
                        "same selected role restored after background disconnect");
                check(peer.lastRole == 101 && !message().contains("Broken pipe"), "lobby role restored without raw socket error");

                background();
                peer.rejectLogin = true;
                peer.disconnectGame();
                foreground();
                waitUntil(() -> phase("login") && idle(), "failed reconnect returns to login");
                check(message().contains("请检查网络后重新登录") && remember.load().isEmpty(), "localized recovery and no saved password");
                check(peer.failure == null, "mock endpoint: " + peer.failure);
                result.putString("stream", "\nBackground resume passed: connected socket reused, closed socket recovered at roster and lobby, interrupted write not replayed, failed reconnect returned to login.\n");
            } finally {
                if (activity != null) runOnMainSync(activity::finish);
                remember.clear();
            }
            finish(Activity.RESULT_OK, result);
        } catch (Throwable error) {
            Log.e(ScriptUi.TAG, "Resume smoke failure", error);
            result.putString("stream", "\n" + error + "\n");
            finish(Activity.RESULT_CANCELED, result);
        }
    }

    private void background() { runOnMainSync(() -> callActivityOnPause(activity)); }

    private void foreground() { runOnMainSync(() -> callActivityOnResume(activity)); }

    private boolean idle() { return !Boolean.TRUE.equals(read(activity, "busy")); }

    private boolean phase(String expected) {
        var surface = read(activity, "surface");
        ScriptUi.Scene scene = surface == null ? null : (ScriptUi.Scene) read(surface, "scene");
        return scene != null && scene.phase().equals(expected);
    }

    private void dispatch(String operation, String name, String value) {
        runOnMainSync(() -> {
            var scene = (ScriptUi.Scene) read(read(activity, "surface"), "scene");
            var widget = scene.widgets().stream().filter(w -> name.equals(w.name())).findFirst().orElseThrow();
            activity.dispatch(operation, widget.id(), value);
        });
    }

    private void dismissDialog() {
        runOnMainSync(() -> {
            var dialogs = (Map<?, ?>) read(activity, "dialogs");
            var dialog = (AlertDialog) dialogs.values().iterator().next();
            dialog.getButton(AlertDialog.BUTTON_POSITIVE).performClick();
        });
        waitUntil(this::idle, "interrupted request dialog dismissed");
    }

    private String message() {
        var text = new StringBuilder();
        runOnMainSync(() -> {
            for (Object value : ((Map<?, ?>) read(activity, "dialogs")).values()) {
                TextView message = ((AlertDialog) value).findViewById(android.R.id.message);
                if (message != null) text.append(message.getText());
            }
        });
        return text.toString();
    }

    private void waitUntil(BooleanSupplier condition, String name) {
        boolean[] ready = {false};
        long deadline = SystemClock.uptimeMillis() + 18_000;
        do {
            runOnMainSync(() -> ready[0] = condition.getAsBoolean());
            if (ready[0]) return;
            SystemClock.sleep(80);
        } while (SystemClock.uptimeMillis() < deadline);
        throw new AssertionError(name + " timed out, login attempts=" + peer.logins + ", roster requests=" + peer.rosters
                + ", lobby entries=" + peer.lobbyEntries + ", dialog=" + message() + ", mock error=" + peer.failure);
    }

    private static Object read(Object target, String name) {
        try {
            Field field = target.getClass().getDeclaredField(name);
            field.setAccessible(true);
            return field.get(target);
        } catch (ReflectiveOperationException error) { throw new AssertionError(error); }
    }

    private static void check(boolean condition, String description) {
        if (!condition) throw new AssertionError(description);
    }

    private static final class Peer implements AutoCloseable {
        private static final byte[] TOKEN = GameLogin.utf8("resume-test-token");
        private static final byte[] NONCE_KEY = {0, 1, 2, 3, 4, 5, 6, 7};
        private static final BigInteger GENERATOR = new BigInteger("CE0835F012503743", 16);
        private static final BigInteger MODULUS = new BigInteger("E09082D102CAC731", 16);
        final ServerSocket account = new ServerSocket(0, 1, InetAddress.getByName("127.0.0.1"));
        final ServerSocket game = new ServerSocket(0, 1, InetAddress.getByName("127.0.0.1"));
        final AtomicInteger logins = new AtomicInteger(), rosters = new AtomicInteger(), lobbyEntries = new AtomicInteger();
        volatile long lastRole;
        volatile boolean rejectLogin, dropEnter;
        volatile Throwable failure;
        private volatile Socket connection;

        Peer() throws IOException {
            start("mock-account", () -> {
                try (Socket socket = account.accept()) {
                    var input = new DataInputStream(socket.getInputStream());
                    int len = Short.toUnsignedInt(Short.reverseBytes(input.readShort()));
                    var login = GameLogin.readPayload(input, len - 2);
                    check(login.get() == 3 && string(login).equals("resume-fixture") && string(login).equals("fixture-only"), "reconnect credentials");
                    logins.incrementAndGet();
                    var reply = GameLogin.littleEndian(rejectLogin ? 7 : 12 + TOKEN.length);
                    reply.putShort((short) reply.capacity()).put((byte) 3).putInt(rejectLogin ? 1103 : 0);
                    if (!rejectLogin) GameLogin.putString(reply.put((byte) 0), TOKEN);
                    socket.getOutputStream().write(reply.array());
                }
            });
            start("mock-game", () -> {
                try (Socket socket = game.accept()) {
                    connection = socket;
                    serve(socket);
                } catch (EOFException | SocketException closed) {
                    // Forced background disconnect and normal logout both end the stream.
                }
            });
        }

        private void serve(Socket socket) throws Exception {
            var input = new DataInputStream(socket.getInputStream());
            byte[] hello = crypt("handshakeXor", readFrame(input), 0x54425749, false);
            byte[] publicKey = crypt("des", java.util.Arrays.copyOfRange(hello, 1, 9), NONCE_KEY, false);
            var exponent = BigInteger.valueOf(72623859790382856L);
            byte[] answer = new byte[9];
            System.arraycopy(crypt("des", width(GENERATOR.modPow(exponent, MODULUS)), NONCE_KEY, true), 0, answer, 1, 8);
            GameLogin.writeGameFrame(socket, crypt("handshakeXor", answer, 0x57495442, true));
            byte[] key = width(new BigInteger(1, publicKey).modPow(exponent, MODULUS));
            var login = decode(readFrame(input), key);
            check(!string(login).isEmpty() && login.get() == 1 && string(login).equals(new String(TOKEN, StandardCharsets.UTF_8)), "game token");
            send(socket, key, GameLogin.littleEndian(16).putInt(1).putLong(1).putInt(0));
            while (true) {
                var request = decode(readFrame(input), key);
                switch (request.get()) {
                    case 0 -> {
                        int id = request.getInt();
                        String rpc = string(request);
                        String reply = switch (rpc) {
                            case "player_list" -> {
                                rosters.incrementAndGet();
                                yield "lastPid=101;characters={{id=101,name='恢复测试',occupation=1,level=8,freezeTime=-1,equipAvatar=" + PdeSmoke.PILOT + "}}";
                            }
                            case "player_detail", "player_info" -> "player={id=101,name='恢复测试',occupation=1,level=8,gp=1,exp=0,expNextLevel=100,equips={},buffs={}}";
                            default -> "ok=1";
                        };
                        byte[] lua = GameLogin.utf8(reply);
                        var response = GameLogin.littleEndian(9 + lua.length).put((byte) 0).putInt(id);
                        GameLogin.putString(response, lua);
                        send(socket, key, response);
                    }
                    case 1 -> {
                        lastRole = request.getLong();
                        lobbyEntries.incrementAndGet();
                        if (dropEnter) {
                            dropEnter = false;
                            disconnectGame();
                            return;
                        }
                        send(socket, key, GameLogin.littleEndian(9).put((byte) 1).putLong(lastRole));
                    }
                    default -> throw new AssertionError("unexpected mock lobby request");
                }
            }
        }

        private interface Request { void handle() throws Exception; }

        private void start(String name, Request request) {
            var thread = new Thread(() -> {
                try {
                    while (!account.isClosed() && !game.isClosed()) request.handle();
                } catch (Throwable error) {
                    if (!account.isClosed() && !game.isClosed()) failure = error;
                }
            }, name);
            thread.setDaemon(true);
            thread.start();
        }

        void disconnectGame() throws IOException {
            var old = connection;
            if (old != null && !old.isClosed()) {
                old.setSoLinger(true, 0);
                old.close();
            }
        }

        @Override public void close() throws IOException {
            try { account.close(); }
            finally {
                try { game.close(); }
                finally { disconnectGame(); }
            }
        }

        private static String string(ByteBuffer bytes) {
            byte[] data = new byte[bytes.getInt()];
            bytes.get(data);
            return new String(data, StandardCharsets.UTF_8);
        }

        private static byte[] readFrame(DataInputStream input) throws IOException {
            return GameLogin.readPayload(input, GameLogin.readFrameLength(input)).array();
        }

        private static ByteBuffer decode(byte[] bytes, byte[] key) throws Exception {
            return ByteBuffer.wrap(crypt("des", bytes, key, false)).order(java.nio.ByteOrder.LITTLE_ENDIAN);
        }

        private static void send(Socket socket, byte[] key, ByteBuffer bytes) throws Exception {
            GameLogin.writeGameFrame(socket, crypt("des", bytes.array(), key, true));
        }

        private static byte[] crypt(String name, byte[] bytes, Object parameter, boolean encode) throws Exception {
            Method method = GameLogin.class.getDeclaredMethod(name, byte[].class,
                    parameter instanceof Integer ? int.class : byte[].class, boolean.class);
            method.setAccessible(true);
            return (byte[]) method.invoke(null, bytes, parameter, encode);
        }

        private static byte[] width(BigInteger number) {
            byte[] result = new byte[8], bytes = number.toByteArray();
            int length = Math.min(result.length, bytes.length);
            System.arraycopy(bytes, bytes.length - length, result, result.length - length, length);
            return result;
        }
    }
}
