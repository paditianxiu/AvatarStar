package org.avatarstar.android;

import android.Manifest;
import android.app.Activity;
import android.app.AlertDialog;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.net.Uri;
import android.os.Build;
import android.os.Bundle;
import android.os.Environment;
import android.os.SystemClock;
import android.provider.Settings;
import android.util.Log;
import android.view.Gravity;
import android.view.View;
import android.view.WindowInsets;
import android.view.WindowInsetsController;
import android.view.inputmethod.InputMethodManager;
import android.widget.Button;
import android.widget.LinearLayout;
import android.widget.ProgressBar;
import android.widget.TextView;

import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.InputStream;
import java.io.IOException;
import java.util.List;
import java.util.HashMap;
import java.util.Map;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

public final class MainActivity extends Activity {
    private static final File RESOURCE_DIRECTORY = new File("/storage/emulated/0/Download/AvatarStar-Android/");
    private static final int REQUEST_STORAGE = 100;
    private final ExecutorService worker = Executors.newSingleThreadExecutor();
    private final GameLogin gameLogin;
    private final String loginStoreName;
    // Network state and these transient credentials are owned by the game worker.
    private record Credentials(String account, String password, String version) {}
    private Credentials credentials;
    private boolean connectionInterrupted;
    private static final String INTERRUPTED = "游戏服连接已中断，请确认刚才的操作结果后再试。";
    private boolean waitingForPermission;
    private boolean loading;
    private GameLogin.Session session;
    private ScriptUi runtime;
    private PdeAudio audio;
    private RememberedLogin rememberedLogin;
    private SceneView surface;
    private final Map<Integer, AlertDialog> dialogs = new HashMap<>();
    private boolean busy;
    private boolean activeTimers;
    private boolean battleActive, timerPosted, timerInFlight;
    private volatile boolean resumed;
    private boolean resumeCheckNeeded, checkingConnection;
    private long lastSequence, lastTickStarted;
    private int cameraWidget;
    private String pendingCameraPoint;
    private final Runnable timer = this::tick;

    public MainActivity() {
        this(new GameLogin(GameLogin.HOST, GameLogin.LOGIN_PORT, GameLogin.GAME_PORT), "remembered-login");
    }

    MainActivity(GameLogin gameLogin, String loginStoreName) {
        this.gameLogin = gameLogin;
        this.loginStoreName = loginStoreName;
    }

    private void tick() {
        timerPosted = false;
        if (!resumed || busy || !activeTimers) return;
        lastTickStarted = SystemClock.uptimeMillis();
        String time = Long.toString(lastTickStarted);
        if (pendingCameraPoint != null && battleActive) {
            String point = pendingCameraPoint;
            pendingCameraPoint = null;
            dispatch("timer", cameraWidget, time + "|" + point);
        } else {
            dispatch("timer", 0, time);
        }
    }
    @Override public void onCreate(Bundle state) {
        super.onCreate(state);
        setVolumeControlStream(android.media.AudioManager.STREAM_MUSIC);
        rememberedLogin = new RememberedLogin(getApplicationContext(), loginStoreName);
        audio = new PdeAudio(getApplicationContext(), RESOURCE_DIRECTORY);
        if (Build.VERSION.SDK_INT >= 33) {
            getOnBackInvokedDispatcher().registerOnBackInvokedCallback(
                    android.window.OnBackInvokedDispatcher.PRIORITY_DEFAULT, this::handleBack);
        }
        openGame();
    }

    @Override protected void onResume() {
        super.onResume();
        resumed = true;
        audio.foreground(true);
        if (surface != null) surface.resumeRendering();
        scheduleTimer();
        if (waitingForPermission && hasStorageAccess()) {
            waitingForPermission = false;
            openGame();
        }
    }

    @Override protected void onPause() {
        resumed = false;
        resumeCheckNeeded = true;
        pendingCameraPoint = null;
        audio.foreground(false);
        if (surface != null) {
            surface.releaseBattleInput();
            surface.pauseRendering();
            cancelTimer();
        }
        super.onPause();
    }

    @Override public void onWindowFocusChanged(boolean focused) {
        super.onWindowFocusChanged(focused);
        if (focused) fullscreen();
        else if (surface != null) surface.releaseBattleInput();
    }

    private void fullscreen() {
        if (Build.VERSION.SDK_INT >= 30) {
            WindowInsetsController control = getWindow().getInsetsController();
            if (control != null) {
                control.setSystemBarsBehavior(WindowInsetsController.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE);
                control.hide(WindowInsets.Type.systemBars());
            }
        } else {
            getWindow().getDecorView().setSystemUiVisibility(View.SYSTEM_UI_FLAG_FULLSCREEN
                    | View.SYSTEM_UI_FLAG_HIDE_NAVIGATION | View.SYSTEM_UI_FLAG_IMMERSIVE_STICKY
                    | View.SYSTEM_UI_FLAG_LAYOUT_FULLSCREEN | View.SYSTEM_UI_FLAG_LAYOUT_HIDE_NAVIGATION
                    | View.SYSTEM_UI_FLAG_LAYOUT_STABLE);
        }
    }

    private boolean hasStorageAccess() {
        return Build.VERSION.SDK_INT >= 30 ? Environment.isExternalStorageManager()
                : checkSelfPermission(Manifest.permission.READ_EXTERNAL_STORAGE) == PackageManager.PERMISSION_GRANTED;
    }

    private void requestStorageAccess() {
        waitingForPermission = true;
        if (Build.VERSION.SDK_INT >= 30) {
            try {
                startActivity(new Intent(Settings.ACTION_MANAGE_APP_ALL_FILES_ACCESS_PERMISSION,
                        Uri.parse("package:" + getPackageName())));
            } catch (android.content.ActivityNotFoundException unavailable) {
                startActivity(new Intent(Settings.ACTION_MANAGE_ALL_FILES_ACCESS_PERMISSION));
            }
        } else {
            requestPermissions(new String[]{Manifest.permission.READ_EXTERNAL_STORAGE}, REQUEST_STORAGE);
        }
    }

    @Override public void onRequestPermissionsResult(int requestCode, String[] permissions, int[] results) {
        super.onRequestPermissionsResult(requestCode, permissions, results);
        if (requestCode == REQUEST_STORAGE) {
            waitingForPermission = false;
            openGame();
        }
    }

    private void openGame() {
        if (loading) return;
        if (!hasStorageAccess()) {
            showAction("请授予文件访问权限以读取 PDE 资源\n" + RESOURCE_DIRECTORY,
                    "打开权限设置", this::requestStorageAccess);
            return;
        }
        loading = true;
        LinearLayout panel = panel("正在加载 PDE 资源…");
        panel.addView(new ProgressBar(this));
        setContentView(panel);
        worker.execute(() -> {
            try (var input = getAssets().open("ui_compat.lua")) {
                runtime = new ScriptUi(this::request, sample -> {
                    if (session != null) session.movement(sample);
                }, shot -> {
                    if (session != null) session.fire(shot);
                }, CocosSurface.available(), () -> session == null ? List.of() : session.remotePlayers());
                ScriptUi.Scene scene = runtime.open(RESOURCE_DIRECTORY, readAsset(input));
                runOnUiThread(() -> {
                    if (isDestroyed() || isFinishing()) return;
                    loading = false;
                    surface = new SceneView(this, this::dispatch, true);
                    setContentView(surface);
                    present(scene);
                    fullscreen();
                });
            } catch (Exception | LinkageError error) {
                closeRuntime();
                Log.e(ScriptUi.TAG, "Cannot open PDE runtime", error);
                runOnUiThread(() -> {
                    if (isDestroyed() || isFinishing()) return;
                    loading = false;
                    showAction("PDE 加载失败\n" + RESOURCE_DIRECTORY + "\n" + error.getMessage(), "重试", this::openGame);
                });
            }
        });
    }

    private void showAction(String message, String label, Runnable action) {
        LinearLayout panel = panel(message);
        Button button = new Button(this);
        button.setText(label);
        button.setOnClickListener(view -> action.run());
        panel.addView(button);
        setContentView(panel);
    }

    private LinearLayout panel(String message) {
        LinearLayout panel = new LinearLayout(this);
        panel.setOrientation(LinearLayout.VERTICAL);
        panel.setGravity(Gravity.CENTER);
        panel.setPadding(32, 24, 32, 24);
        TextView text = new TextView(this);
        text.setGravity(Gravity.CENTER);
        text.setText(message);
        text.setTextSize(16);
        panel.addView(text);
        return panel;
    }

    void dispatch(String operation, int id, String value) {
        boolean viewportChange = operation.equals("viewport");
        boolean input = operation.equals("input") || operation.equals("battle_click") || operation.startsWith("pointer_");
        if (surface == null || isDestroyed() || isFinishing()) return;
        if (operation.equals("battle_input")) {
            // Keep every press and release in worker order without exporting a frame per edge.
            worker.execute(() -> {
                try {
                    runtime.updateBattleInput(id, value);
                } catch (IOException error) {
                    Log.e(ScriptUi.TAG, "PDE battle input failed", error);
                }
            });
            return;
        }
        if (operation.equals("battle_camera_move")) {
            if (resumed && !busy && battleActive) {
                // A touch stream can arrive faster than GLES finishes a frame. Keep one latest point.
                boolean firstPendingMove = pendingCameraPoint == null;
                cameraWidget = id;
                pendingCameraPoint = value;
                if (firstPendingMove) {
                    cancelTimer();
                    scheduleTimer();
                }
            }
            return;
        }
        boolean resumeCheck = operation.equals("resume_connection");
        if ((checkingConnection || resumeCheckNeeded) && !viewportChange && !resumeCheck) return;
        if (operation.startsWith("pointer_") && id == cameraWidget) pendingCameraPoint = null;
        if (busy && !input && !viewportChange) return;
        boolean ticking = operation.equals("timer");
        boolean blocksInput = !ticking && !input && !viewportChange;
        if (blocksInput || viewportChange) pendingCameraPoint = null;
        if (blocksInput) {
            busy = true;
            surface.setInputBlocked(true);
        }
        long sequence = ++lastSequence;
        if (!battleActive || blocksInput) cancelTimer();
        if (ticking) timerInFlight = true;
        worker.execute(() -> {
            try {
                ScriptUi.Scene next = step(operation, id, value);
                runOnUiThread(() -> {
                    if (isDestroyed() || isFinishing()) return;
                    if (resumeCheck) checkingConnection = false;
                    if (blocksInput) {
                        busy = false;
                        surface.setInputBlocked(false);
                    }
                    if (ticking) timerInFlight = false;
                    if (sequence == lastSequence) present(next);
                    else scheduleTimer();
                });
            } catch (Exception error) {
                Log.e(ScriptUi.TAG, "PDE Lua event failed", error);
                runOnUiThread(() -> {
                    if (isDestroyed() || isFinishing()) return;
                    if (resumeCheck) checkingConnection = false;
                    if (blocksInput) {
                        busy = false;
                        surface.setInputBlocked(false);
                    }
                    if (ticking) timerInFlight = false;
                    scheduleTimer();
                    // A failed PDE handler may have changed the widget tree before raising an error.
                    // Present that state so the next touch uses current hit targets.
                    if (!operation.equals("frame")) dispatch("frame", 0, null);
                    new AlertDialog.Builder(this).setTitle("PDE 脚本执行失败").setMessage(error.getMessage())
                            .setPositiveButton(android.R.string.ok, null).show();
                });
            }
        });
    }

    private void present(ScriptUi.Scene scene) {
        surface.present(scene);
        activeTimers = scene.timers();
        battleActive = scene.phase().equals("state_game_main");
        if (!battleActive) pendingCameraPoint = null;
        scheduleTimer();
    }

    private void cancelTimer() {
        if (timerPosted && surface != null) surface.removeCallbacks(timer);
        timerPosted = false;
    }

    private void scheduleTimer() {
        if (!resumed) {
            cancelTimer();
        } else if (surface != null && !timerInFlight && !busy && resumeCheckNeeded) {
            resumeCheckNeeded = false;
            checkingConnection = true;
            dispatch("resume_connection", 0, null);
        } else if (surface != null && activeTimers && !timerPosted && !timerInFlight && !busy) {
            // Schedule against the last frame start so GPU rendering doesn't add a fixed delay.
            long delay = battleActive ? Math.max(0, lastTickStarted + 16 - SystemClock.uptimeMillis()) : 42;
            timerPosted = surface.postDelayed(timer, delay);
        } else if (!activeTimers) {
            cancelTimer();
        }
    }

    private ScriptUi.Scene step(String operation, int id, String value) throws IOException {
        if (operation.equals("resume_connection")) return resumeConnection();
        try {
            ScriptUi.Scene next = runtime.step(operation, id, value);
            if (!resumed || !connectionInterrupted) return next;
        } catch (IOException scriptError) {
            if (!resumed || !connectionInterrupted) throw scriptError;
            Log.w(ScriptUi.TAG, "PDE handler interrupted by a lost connection", scriptError);
        }
        return resumeConnection();
    }

    private ScriptUi.Scene resumeConnection() throws IOException {
        if (session == null || !resumed) return runtime.step("frame", 0, null);
        boolean interrupted = connectionInterrupted;
        long role = session.roleId();
        boolean wasInRoom = session.hasRoom();
        if (!interrupted) {
            try {
                session.checkConnection();
            } catch (IOException error) {
                connectionInterrupted = true;
                Log.i(ScriptUi.TAG, "Game connection expired while paused", error);
            }
        }
        if (!connectionInterrupted) {
            if (!session.roomDisconnected()) return runtime.step("frame", 0, null);
            try { session.closeRoom(); }
            catch (IOException error) { Log.w(ScriptUi.TAG, "Cannot close expired room", error); }
            return runtime.step("network_room_lost", 0, Long.toString(role));
        }

        closeConnection();
        try {
            session = gameLogin.authenticate(credentials.account(), credentials.password(), credentials.version());
            if (role != 0) session.enterLobby(role);
            connectionInterrupted = false;
        } catch (IOException error) {
            Log.i(ScriptUi.TAG, "Cannot restore game connection", error);
            closeSession();
            return runtime.step("network_login", 0, null);
        }
        if (role == 0) return runtime.step("frame", 0, null);
        return runtime.step(wasInRoom ? "network_room_lost" : "network_lobby", interrupted ? 1 : 0,
                Long.toString(role));
    }

    private GameLogin.Session requireSession() throws IOException {
        if (connectionInterrupted) throw new IOException(INTERRUPTED);
        if (session == null) throw new IOException("游戏会话未连接，请重新登录。");
        return session;
    }

    private Object request(String command, List<String> args) throws IOException {
        try {
            return requestGame(command, args);
        } catch (GameLogin.ConnectionLost error) {
            connectionInterrupted = true;
            Log.i(ScriptUi.TAG, "Game request lost its connection: " + command, error);
            throw error;
        }
    }

    private Object requestGame(String command, List<String> args) throws IOException {
        return switch (command) {
            case "load_action_profile" -> getSharedPreferences("pde-settings", MODE_PRIVATE).getString("action-profile", "");
            case "save_action_profile" -> {
                getSharedPreferences("pde-settings", MODE_PRIVATE).edit().putString("action-profile", args.get(0)).apply();
                yield true;
            }
            case "audio_music" -> { audio.music(args.get(0)); yield true; }
            case "audio_weapon" -> { audio.weapon(args.get(0), Boolean.parseBoolean(args.get(1))); yield true; }
            case "audio_effect" -> { audio.effect(args.get(0)); yield true; }
            case "audio_stop_effect" -> { audio.stopEffect(args.get(0)); yield true; }
            case "audio_get_volume" -> audio.volume(args.get(0));
            case "audio_get_mute" -> audio.muted(args.get(0));
            case "audio_volume" -> { audio.volume(args.get(0), (int) Double.parseDouble(args.get(1))); yield true; }
            case "audio_mute" -> { audio.muted(args.get(0), Boolean.parseBoolean(args.get(1))); yield true; }
            case "login_saved" -> rememberedLogin.load();
            case "login_forget" -> { rememberedLogin.clear(); yield true; }
            case "login" -> {
                if (args.get(0).trim().isEmpty() || args.get(1).isEmpty()) throw new IOException("请输入账号和密码");
                closeSession();
                var login = new Credentials(args.get(0).trim(), args.get(1), runtime.version());
                session = gameLogin.authenticate(login.account(), login.password(), login.version());
                credentials = login;
                if (args.size() > 2 && Boolean.parseBoolean(args.get(2))) {
                    rememberedLogin.save(args.get(0).trim(), args.get(1));
                } else {
                    rememberedLogin.clear();
                }
                runOnUiThread(() -> {
                    if (surface == null) return;
                    InputMethodManager keyboard = getSystemService(InputMethodManager.class);
                    if (keyboard != null) keyboard.hideSoftInputFromWindow(surface.getWindowToken(), 0);
                });
                yield true;
            }
            case "rpc" -> LuaData.read(requireSession().rpc(args.get(0), ScriptUi.rpcArguments(args)));
            case "room_list" -> requireSession().requestRoomList();
            case "room_place_skill" -> {
                requireSession().placeSkill(Integer.parseInt(args.get(0)), Float.parseFloat(args.get(1)),
                        Float.parseFloat(args.get(2)), Float.parseFloat(args.get(3)));
                yield true;
            }
            case "room_create", "room_enter", "room_leave", "room_poll", "room_option", "room_ready", "room_slot", "room_game" -> {
                var session = requireSession();
                yield switch (command) {
                    case "room_create" -> session.createRoom(roomOptions(args));
                    case "room_enter" -> session.enterRoom(Integer.parseUnsignedInt(args.get(0)), args.get(1));
                    case "room_poll" -> session.pollRoom();
                    case "room_leave" -> { session.leaveRoom(); yield true; }
                    case "room_option" -> { session.roomOptions(roomOptions(args)); yield true; }
                    case "room_ready" -> { session.roomReady(Boolean.parseBoolean(args.get(0))); yield true; }
                    case "room_game" -> {
                        session.gameCommand(args.get(0), args.size() > 1 ? Integer.parseInt(args.get(1)) : 0);
                        yield true;
                    }
                    case "room_slot" -> { session.roomSlot(Integer.parseInt(args.get(0))); yield true; }
                    default -> throw new IllegalStateException(command);
                };
            }
            case "enter_lobby" -> {
                requireSession().enterLobby(Long.parseLong(args.get(0)));
                yield true;
            }
            case "logout_character" -> {
                requireSession().logoutCharacter();
                yield true;
            }
            case "logout" -> { closeSession(); yield true; }
            case "quit" -> { runOnUiThread(this::finish); yield true; }
            case "dialog" -> {
                int id = Integer.parseInt(args.get(0));
                runOnUiThread(() -> showDialog(id, args.get(1), args.get(2), args.get(3)));
                yield true;
            }
            case "close_dialog" -> {
                int id = Integer.parseInt(args.get(0));
                runOnUiThread(() -> {
                    AlertDialog dialog = dialogs.remove(id);
                    if (dialog != null) dialog.dismiss();
                });
                yield true;
            }
            default -> throw new IOException("未实现的客户端绑定 " + command);
        };
    }

    private static LobbyPackets.RoomOptions roomOptions(List<String> args) {
        return new LobbyPackets.RoomOptions(args.get(0), args.get(1), Long.parseLong(args.get(2)), args.get(3),
                Integer.parseInt(args.get(4)), Integer.parseInt(args.get(5)), Boolean.parseBoolean(args.get(6)),
                Boolean.parseBoolean(args.get(7)), Integer.parseInt(args.get(8)), Integer.parseInt(args.get(9)));
    }

    private void showDialog(int id, String message, String accept, String cancel) {
        if (isDestroyed() || isFinishing()) return;
        var builder = new AlertDialog.Builder(this).setMessage(message)
                .setPositiveButton(accept.isEmpty() ? getString(android.R.string.ok) : accept,
                        (dialog, button) -> dispatch("dialog", id, "1"));
        if (!cancel.isEmpty()) builder.setNegativeButton(cancel, (dialog, button) -> dispatch("dialog", id, "2"));
        builder.setOnCancelListener(dialog -> dispatch("dialog", id, "2"));
        AlertDialog dialog = builder.create();
        dialog.setOnDismissListener(ignored -> dialogs.remove(id));
        dialogs.put(id, dialog);
        dialog.show();
    }

    static byte[] readAsset(InputStream input) throws IOException {
        var output = new ByteArrayOutputStream();
        byte[] buffer = new byte[8192];
        for (int size; (size = input.read(buffer)) != -1;) output.write(buffer, 0, size);
        return output.toByteArray();
    }

    private void handleBack() {
        if (surface == null || surface.isLogin()) finish();
        else dispatch("back", 0, null);
    }

    @Override public boolean dispatchKeyEvent(android.view.KeyEvent event) {
        if (surface != null && surface.dispatchBattleKey(event)) return true;
        return super.dispatchKeyEvent(event);
    }

    @Override public boolean onKeyUp(int keyCode, android.view.KeyEvent event) {
        if (Build.VERSION.SDK_INT < 33 && keyCode == android.view.KeyEvent.KEYCODE_BACK && event.isTracking()) {
            handleBack();
            return true;
        }
        return super.onKeyUp(keyCode, event);
    }

    private void closeSession() {
        credentials = null;
        connectionInterrupted = false;
        closeConnection();
    }

    private void closeConnection() {
        if (session == null) return;
        try { session.close(); }
        catch (IOException error) { Log.w(ScriptUi.TAG, "Cannot close game connection", error); }
        session = null;
    }

    private void closeRuntime() {
        closeSession();
        if (runtime == null) return;
        try { runtime.close(); }
        catch (IOException error) { Log.w(ScriptUi.TAG, "Cannot close PDE archives", error); }
        runtime = null;
    }

    @Override protected void onDestroy() {
        cancelTimer();
        for (AlertDialog dialog : new java.util.ArrayList<>(dialogs.values())) dialog.dismiss();
        worker.execute(() -> {
            closeRuntime();
            audio.close();
        });
        worker.shutdown();
        super.onDestroy();
    }
}
