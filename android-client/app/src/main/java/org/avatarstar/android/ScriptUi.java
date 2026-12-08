package org.avatarstar.android;

import android.graphics.Bitmap;
import android.util.Log;
import android.util.LruCache;

import java.io.Closeable;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileNotFoundException;
import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;

/** Owns the four mounts, live Lua VM and decoded render resources on the game worker. */
final class ScriptUi implements Closeable {
    static final String TAG = "AvatarStarPDE";
    private static final String[] MOUNT_ORDER = {"AvatarStar.pde", "AvatarStar_actors.pde",
            "AvatarStar_costumes.pde", "AvatarStar_zh_cn.pde"};

    static { System.loadLibrary("avatarstar_lua"); }

    interface Host {
        Object request(String command, List<String> arguments) throws IOException;
    }

    record Glyph(int x, int y, int w, int h, int advance) {}
    record TextureFont(Bitmap atlas, Map<Integer, Glyph> glyphs) {}
    record Widget(String kind, String name, float x, float y, float w, float h, int background,
                  Bitmap bitmap, float[] border, String text, float fontSize, int textColor,
                  String alignment, boolean password, int maxLength, int id, boolean enabled,
                  boolean click, boolean enter, float[] padding, boolean wrap, boolean hasImage,
                  TextureFont font, String preview, int pointer, Bitmap icon, float iconTextSpace, Bitmap staticPreview) {}
    record Scene(List<Widget> widgets, float width, float height, Bitmap backdrop, Bitmap preview, Bitmap otherPreview, Bitmap rankPreview, Bitmap headPreview, Bitmap workshopRoom, String phase, boolean timers, Map<Integer, Integer> battleKeys, BattleScene.RenderFrame world) {}

    private final Archives packs = new Archives();
    private final LruCache<String, Bitmap> textures = new LruCache<>(32 * 1024 * 1024) {
        @Override protected int sizeOf(String key, Bitmap value) { return value.getAllocationByteCount(); }
    };
    private final java.util.Set<String> missingTextures = new java.util.HashSet<>();
    private final LruCache<String, TextureFont> fonts = new LruCache<>(24);
    interface MovementSender {
        void send(BattleMotion.Sample sample) throws IOException;
    }

    interface ShotSender {
        void send(BattleScene.Shot shot) throws IOException;
    }

    @FunctionalInterface
    interface PeerSource {
        List<PracticeRoomChannel.RemotePlayer> players();
    }

    private final Host host;
    private final PeerSource peerSource;
    private final Map<Integer, Integer> boundKeyByAction = new LinkedHashMap<>();
    private Map<Integer, Integer> battleKeys = Map.of();
    private final MovementSender movementSender;
    private final ShotSender shotSender;
    private final AvatarPreview otherPreview = new AvatarPreview(packs, this::texture, path -> texture(path, true));
    private final AvatarPreview preview = new AvatarPreview(packs, this::texture, path -> texture(path, true));
    private final AvatarPreview rankPreview = new AvatarPreview(packs, this::texture, path -> texture(path, true));
    private record CardKey(String appearance, int position) {}
    private final AvatarPreview cardPreview = new AvatarPreview(packs, this::texture, path -> texture(path, true),
            new PreviewRenderer(256, 256));
    private final LruCache<CardKey, Bitmap> cardImages = new LruCache<>(48);
    private final BattleScene battle = new BattleScene(packs, this::texture, path -> texture(path, true));
    private Bitmap headPreview;
    private Bitmap workshopRoom;
    private boolean workshopLoaded;
    private String headAppearance;
    private long handle;
    private String version;
    private String lastPhase;

    private final boolean renderWorldOnGpu;

    ScriptUi(Host host, MovementSender movementSender, ShotSender shotSender) {
        this(host, movementSender, shotSender, false);
    }

    ScriptUi(Host host, MovementSender movementSender, ShotSender shotSender, boolean renderWorldOnGpu) {
        this(host, movementSender, shotSender, renderWorldOnGpu, List::of);
    }

    ScriptUi(Host host, MovementSender movementSender, ShotSender shotSender, boolean renderWorldOnGpu, PeerSource peerSource) {
        this.renderWorldOnGpu = renderWorldOnGpu;
        this.peerSource = peerSource;
        this.host = host;
        this.movementSender = movementSender;
        this.shotSender = shotSender;
    }

    Scene open(File directory, byte[] bridge) throws IOException {
        List<String> missing = new ArrayList<>();
        for (String name : MOUNT_ORDER) if (!new File(directory, name).isFile()) missing.add(name);
        if (!missing.isEmpty()) throw new FileNotFoundException("缺少资源包\n" + String.join("\n", missing));
        for (String name : MOUNT_ORDER) packs.mount(new File(directory, name));
        byte[] bytes = packs.read("version");
        version = bytes == null ? "" : utf8(bytes).trim();
        handle = nativeCreate(this);
        if (handle == 0) throw new IOException("无法启动 PDE Lua 虚拟机");
        return output(nativeStep(handle, bridge, "open", 0, version.getBytes(StandardCharsets.UTF_8)));
    }

    Scene step(String operation, int id, String text) throws IOException {
        if (handle == 0) throw new IOException("PDE Lua 虚拟机未启动");
        return output(nativeStep(handle, null, operation, id, text == null ? null : text.getBytes(StandardCharsets.UTF_8)));
    }

    void updateBattleInput(int buttons, String eventTime) throws IOException {
        if (handle == 0) throw new IOException("PDE Lua 虚拟机未启动");
        byte[] reply = nativeStep(handle, null, "battle_input_update", buttons,
                eventTime == null ? null : eventTime.getBytes(StandardCharsets.UTF_8));
        if (reply == null || reply.length == 0) throw new IOException("Lua 没有处理战斗输入");
        if (reply[0] != 0) throw new IOException(new String(reply, 1, reply.length - 1, StandardCharsets.UTF_8));
    }

    String version() { return version; }

    // Called by JNI on the game worker.
    boolean hasAttachedWeapon() { return preview.hasAttachedWeapon(); }

    boolean hasPreviewBackDevice() { return preview.hasBackDevice(); }

    boolean hasAttachedRankWeapon() { return rankPreview.hasAttachedWeapon(); }

    public byte[] readScript(String name) throws IOException {
        if (name.matches("\\.\\./weapon/[A-Za-z0-9_-]{1,80}\\.lua")) return packs.read(name.substring(3));
        if (name.matches("/mesh/scene/level[0-9]{1,8}/script[.]lua")) return packs.read(name.substring(1));
        return packs.read("scripts/" + name);
    }

    public byte[] request(byte[][] values) {
        String reply;
        try {
            if (values.length == 0) throw new IOException("Missing host command");
            List<String> args = new ArrayList<>(values.length - 1);
            for (int i = 1; i < values.length; i++) args.add(utf8(values[i]));
            String command = utf8(values[0]);
            Object result = switch (command) {
                case "decode_lua_result" -> LuaData.read(args.get(0));
                case "bind_game_action" -> { bindGameAction(args.get(0), args.get(1)); yield true; }
                case "battle_has_image" -> texture(args.get(0)) != null;
                case "battle_prepare" -> { battle.load(args); yield true; }
                case "battle_spawn" -> {
                    var spawn = new BattleScene.View(BattleScene.number(args.get(1)), BattleScene.number(args.get(2)),
                            BattleScene.number(args.get(3)), BattleScene.number(args.get(4)),
                            BattleScene.number(args.get(5)), BattleScene.number(args.get(6)));
                    var weapon = args.get(8).isEmpty() ? null
                            : new AvatarPreview.Weapon(args.get(8), args.get(9), args.get(10), args.get(11), 0);
                    battle.spawn(args.get(0), spawn, weapon, Boolean.parseBoolean(args.get(12)),
                            Integer.parseInt(args.get(13)), args.get(16), Integer.parseInt(args.get(14)), BattleScene.number(args.get(15)),
                            BattleScene.number(args.get(17)), Integer.parseInt(args.get(18)), args.get(19), args.get(20));
                    var status = new LinkedHashMap<Object, Object>();
                    battle.weaponStatus(status);
                    status.put("backDevice", battle.hasBackDevice());
                    status.put("weaponSound", battle.weaponSound());
                    yield status;
                }
                case "battle_remote_weapon" -> {
                    var weapon = new AvatarPreview.Weapon(args.get(1), args.get(2), args.get(3), args.get(4), 0);
                    battle.registerRemoteWeapon(args.get(0), weapon);
                    yield true;
                }
                case "battle_device" -> {
                    if (args.isEmpty()) battle.configureDevice("", "", null);
                    else {
                        BackDevice device = BackDevice.parse(args.get(0));
                        if (device == null) battle.configureDevice("", "", null);
                        else {
                            BattleMotion.FlightProfile flight = null;
                            if (args.size() == 18) {
                                float[] profile = new float[17];
                                try {
                                    for (int i = 0; i < profile.length; i++) profile[i] = Float.parseFloat(args.get(1 + i));
                                    flight = BattleMotion.FlightProfile.from(profile);
                                } catch (NumberFormatException ignored) {
                                    // A known device can still fly when SC103 has no usable motion values.
                                }
                            }
                            battle.configureDevice(device.model(), device.animation(),
                                    flight != null ? flight : device.fallbackFlight());
                        }
                    }
                    yield true;
                }
                case "battle_fly" -> battle.toggleFlight();
                case "battle_effect" -> {
                    battle.applyEffect(Integer.parseInt(args.get(0)), BattleScene.number(args.get(1)), BattleScene.number(args.get(2)));
                    yield true;
                }
                case "battle_placed" -> {
                    battle.placeDevice(Integer.parseInt(args.get(0)), Integer.parseInt(args.get(1)), BattleScene.number(args.get(2)),
                            BattleScene.number(args.get(3)), BattleScene.number(args.get(4)), BattleScene.number(args.get(5)));
                    yield true;
                }
                case "battle_place" -> {
                    float[] target = battle.placement(BattleScene.number(args.get(1)));
                    if (target == null) yield false;
                    yield host.request("room_place_skill", List.of(args.get(0), Float.toString(target[0]),
                            Float.toString(target[1]), Float.toString(target[2])));
                }
                case "battle_view" -> { battle.look(BattleScene.number(args.get(0)), BattleScene.number(args.get(1))); yield true; }
                case "battle_input" -> {
                    battle.input(Integer.parseInt(args.get(0)));
                    yield true;
                }
                case "battle_reload" -> {
                    if (!battle.canReload()) yield false;
                    if (!Boolean.TRUE.equals(host.request("room_game", List.of("reload", Integer.toString(battle.weaponSlot()))))) {
                        yield false;
                    }
                    battle.startReload();
                    yield true;
                }
                case "battle_refill" -> {
                    battle.confirmReload(Integer.parseInt(args.get(0)), Integer.parseInt(args.get(1)), Boolean.parseBoolean(args.get(2)));
                    yield true;
                }
                case "battle_tick" -> {
                    var sample = battle.advance(Long.parseLong(args.get(0)));
                    var update = new LinkedHashMap<Object, Object>();
                    if (sample != null) {
                        movementSender.send(sample);
                        update.put(1, sample.x());
                        update.put(2, sample.z());
                    }
                    var shot = battle.pendingShot();
                    if (shot != null) {
                        shotSender.send(shot);
                        battle.fired(shot);
                        update.put("weaponSound", battle.weaponSound());
                    }
                    battle.weaponStatus(update);
                    update.put("flying", battle.flying());
                    yield update;
                }
                case "battle_clear" -> { battle.clear(); yield true; }
                default -> host.request(command, args);
            };
            reply = "return " + LuaData.literal(result);
        } catch (IOException error) {
            reply = "return nil," + LuaData.literal(error.getMessage());
        }
        return reply.getBytes(StandardCharsets.UTF_8);
    }

    private void bindGameAction(String action, String keyName) {
        int mask = switch (action) {
            case "kActionMoveForward" -> BattleMotion.FORWARD;
            case "kActionMoveBackward" -> BattleMotion.BACK;
            case "kActionMoveLeft" -> BattleMotion.LEFT;
            case "kActionMoveRight" -> BattleMotion.RIGHT;
            case "kActionJump" -> BattleMotion.JUMP;
            default -> 0;
        };
        if (mask == 0) return;
        int key = SceneView.androidKeyCode(keyName);
        if (key == android.view.KeyEvent.KEYCODE_UNKNOWN) boundKeyByAction.remove(mask);
        else boundKeyByAction.put(mask, key);
        var next = new LinkedHashMap<Integer, Integer>();
        boundKeyByAction.forEach((movement, keyCode) -> next.put(keyCode, movement));
        battleKeys = Map.copyOf(next);
    }

    static Map<String, String> rpcArguments(List<String> args) throws IOException {
        if (args.size() % 2 != 1) throw new IOException("无效的游戏服请求参数");
        Map<String, String> values = new LinkedHashMap<>();
        for (int i = 1; i < args.size(); i += 2) values.put(args.get(i), args.get(i + 1));
        return values;
    }

    private Scene output(byte[] result) throws IOException {
        if (result == null || result.length <= 1) throw new IOException("Lua 没有返回画面");
        String output = new String(result, 1, result.length - 1, StandardCharsets.UTF_8);
        if (result[0] != 0) throw new IOException(output);
        try {
            return decodeFrame(output);
        } catch (IllegalArgumentException error) {
            throw new IOException("无效的 Lua 渲染数据", error);
        }
    }

    private Scene decodeFrame(String output) throws IOException {
        String[] lines = output.split("\n");
        String[] header = lines[0].split("\t", -1);
        if (header.length != 23 || lines.length > 5000) throw new IOException("无效的 Lua 画面");
        float width = number(header[0]), height = number(header[1]);
        if (width <= 0 || height <= 0) throw new IOException("无效的 Lua 视口");
        List<Widget> widgets = new ArrayList<>(lines.length - 1);
        int textureCount = 0;
        for (int row = 1; row < lines.length; row++) {
            String[] f = lines[row].split("\t", -1);
            if (f.length != 35) throw new IOException("无效的 Lua 控件");
            String imagePath = unescape(f[7]);
            Bitmap bitmap = texture(imagePath);
            if (bitmap != null) textureCount++;
            widgets.add(new Widget(f[0], unescape(f[1]), number(f[2]), number(f[3]), number(f[4]), number(f[5]),
                    (int) Long.parseLong(f[6]), bitmap, vector(f, 8), unescape(f[12]), number(f[13]),
                    (int) Long.parseLong(f[14]), unescape(f[15]), f[16].equals("1"), Integer.parseInt(f[17]),
                    Integer.parseInt(f[18]), f[19].equals("1"), f[20].equals("1"), f[21].equals("1"),
                    vector(f, 22), f[26].equals("1"), !imagePath.isEmpty(), font(unescape(f[27]), f[28]), f[29], Integer.parseInt(f[30]),
                    texture(unescape(f[31])), number(f[32]), f[34].isEmpty() ? null : staticCard(f[33], f[34])));
        }
        String phase = header[3];
        if (!phase.equals(lastPhase)) {
            Log.i(TAG, "Rendered " + phase + ": " + widgets.size() + " widgets, " + textureCount + " textured");
            lastPhase = phase;
        }
        Bitmap otherModel = otherPreview.render(unescape(header[8]), "idlea", number(header[7]), null, false,
                BackDevice.parse(unescape(header[21])));
        var weapon = previewWeapon(header, 9);
        boolean showRank = widgets.stream().anyMatch(widget -> widget.preview().equals("rank"));
        Bitmap rankModel = rankPreview.render(showRank ? unescape(header[14]) : "", "idlea", 0,
                showRank ? previewWeapon(header, 15) : null, false, BackDevice.parse(unescape(header[22])));
        String appearance = unescape(header[5]);
        boolean workshop = phase.equals("state_avatar");
        if (workshop && !workshopLoaded) loadWorkshop();
        Bitmap model = preview.render(appearance, unescape(header[6]), number(header[7]) + (workshop ? 14f : 0f), weapon, workshop, BackDevice.parse(unescape(header[20])));
        if (weapon == null && !phase.equals("state_avatar") && !appearance.equals(headAppearance)) {
            headAppearance = appearance;
            headPreview = model;
        }
        boolean inBattle = phase.equals("state_game_main");
        if (inBattle) battle.syncRemotePlayers(peerSource.players());
        var world = inBattle && renderWorldOnGpu ? battle.renderOnGpu(width / height) : null;
        Bitmap background = !inBattle ? texture(unescape(header[2]))
                : renderWorldOnGpu ? null : battle.render(width / height);
        return new Scene(java.util.Collections.unmodifiableList(widgets), width, height, background,
                model, otherModel, rankModel, headPreview, workshop ? workshopRoom : null, phase,
                header[4].equals("1") || preview.animating() || rankPreview.animating(), battleKeys, world);
    }

    private Bitmap staticCard(String position, String appearance) throws IOException {
        var key = new CardKey(unescape(appearance), (int) number(position));
        Bitmap image = cardImages.get(key);
        if (image != null) return image;
        image = cardPreview.renderCard(key.appearance(), key.position());
        if (image != null) cardImages.put(key, image);
        return image;
    }

    private static AvatarPreview.Weapon previewWeapon(String[] fields, int offset) {
        if (fields[offset].isEmpty()) return null;
        return new AvatarPreview.Weapon(unescape(fields[offset]), unescape(fields[offset + 1]),
                unescape(fields[offset + 2]), unescape(fields[offset + 3]), Integer.parseInt(fields[offset + 4]));
    }

    private void loadWorkshop() {
        workshopLoaded = true;
        try (PreviewRenderer renderer = new PreviewRenderer()) {
            byte[] bytes = packs.read("mesh/scene/avatarroom/scene.mesh");
            if (bytes == null) throw new IOException("Missing avatar room scene");
            List<PreviewRenderer.Draw> draws = new ArrayList<>();
            for (PdeMesh.Primitive part : PdeMesh.decode(bytes)) {
                // Additive sun rays need a separate effect pass.
                if (part.blend() == 4 || part.colorMap() == null) continue;
                Bitmap color = texture(part.colorMap());
                if (color == null) continue;
                Bitmap light = part.lightMap() == null ? null : texture(part.lightMap(), true);
                draws.add(new PreviewRenderer.Draw(part, part.vertices(), color, false, null, light, null));
            }
            workshopRoom = renderer.drawWorkshop(draws);
        } catch (IOException | IllegalArgumentException error) {
            Log.w(TAG, "Cannot render the PDE avatar room", error);
        }
    }

    private TextureFont font(String path, String definitions) throws IOException {
        if (path.isEmpty() || definitions.isEmpty()) return null;
        String key = path + "\n" + definitions;
        TextureFont cached = fonts.get(key);
        if (cached != null) return cached;
        Bitmap atlas = texture(path);
        if (atlas == null) return null;
        Map<Integer, Glyph> glyphs = new LinkedHashMap<>();
        for (String definition : definitions.split(";")) {
            String[] parts = definition.split(",", -1);
            if (parts.length != 6) throw new IOException("Invalid PDE glyph metrics");
            int code = Integer.parseInt(parts[0]);
            int x = Integer.parseInt(parts[1]), y = Integer.parseInt(parts[2]);
            int w = Integer.parseInt(parts[3]), h = Integer.parseInt(parts[4]);
            int advance = Integer.parseInt(parts[5]);
            if (w > 0 && h > 0 && x >= 0 && y >= 0 && x <= atlas.getWidth() - w && y <= atlas.getHeight() - h) {
                glyphs.put(code, new Glyph(x, y, w, h, advance));
            }
        }
        TextureFont font = new TextureFont(atlas, glyphs);
        fonts.put(key, font);
        return font;
    }

    private Bitmap texture(String path) { return texture(path, false); }

    private Bitmap texture(String path, boolean opaque) {
        if (path.isEmpty()) return null;
        String key = opaque ? "opaque:" + path : path;
        if (missingTextures.contains(key)) return null;
        Bitmap cached = textures.get(key);
        if (cached != null) return cached;
        try {
            byte[] bytes = packs.read(path);
            if (bytes != null) {
                Bitmap decoded = GameTexture.decode(bytes, opaque);
                textures.put(key, decoded);
                return decoded;
            }
            Log.w(TAG, "Missing PDE texture: " + path);
        } catch (IOException | IllegalArgumentException error) {
            Log.w(TAG, "Cannot decode PDE texture: " + path, error);
        }
        missingTextures.add(key);
        return null;
    }

    private static float[] vector(String[] fields, int start) throws IOException {
        return new float[]{number(fields[start]), number(fields[start + 1]), number(fields[start + 2]), number(fields[start + 3])};
    }

    private static float number(String field) throws IOException {
        float value = Float.parseFloat(field);
        if (!Float.isFinite(value) || Math.abs(value) > 100_000) throw new IOException("无效的 Lua 界面坐标");
        return value;
    }

    private static String utf8(byte[] value) { return new String(value, StandardCharsets.UTF_8); }

    private static String unescape(String value) {
        if (value.indexOf('\\') == -1) return value;
        StringBuilder text = new StringBuilder(value.length());
        for (int i = 0; i < value.length(); i++) {
            char c = value.charAt(i);
            if (c == '\\' && i + 1 < value.length()) {
                c = switch (value.charAt(++i)) {
                    case 'n' -> '\n';
                    case 'r' -> '\r';
                    case 't' -> '\t';
                    default -> value.charAt(i);
                };
            }
            text.append(c);
        }
        return text.toString();
    }

    @Override public void close() throws IOException {
        if (handle != 0) {
            nativeClose(handle);
            handle = 0;
        }
        battle.close();
        otherPreview.close();
        rankPreview.close();
        preview.close();
        cardPreview.close();
        cardImages.evictAll();
        workshopRoom = null;
        workshopLoaded = false;
        fonts.evictAll();
        textures.evictAll();
        packs.close();
    }

    static final class Archives implements Closeable {
        private final List<PdeArchive> mounts = new ArrayList<>();

        void mount(File file) throws IOException {
            var stream = new FileInputStream(file);
            boolean mounted = false;
            try {
                mounts.add(new PdeArchive(stream.getChannel()));
                mounted = true;
                Log.i(TAG, "Mounted " + file.getName() + " (" + file.length() + " bytes)");
            } catch (IOException error) {
                throw new IOException(file.getName() + "\n" + error.getMessage(), error);
            } finally {
                if (!mounted) stream.close();
            }
        }

        byte[] read(String path) throws IOException {
            // Localized resources and later-mounted packs override the base archive.
            for (int index = mounts.size() - 1; index >= 0; index--) {
                PdeArchive pack = mounts.get(index);
                byte[] cached = pack.read(path + ".cache");
                if (cached != null) return PdeCache.decode(cached, path.endsWith(".mesh") || path.endsWith(".skel") || path.endsWith(".anim"));
                byte[] raw = pack.read(path);
                if (raw != null) return raw;
            }
            return null;
        }

        @Override public void close() throws IOException {
            IOException failure = null;
            for (var pack : mounts) {
                try { pack.close(); }
                catch (IOException error) {
                    if (failure == null) failure = error;
                    else failure.addSuppressed(error);
                }
            }
            if (failure != null) throw failure;
        }
    }

    private static native long nativeCreate(ScriptUi host);
    private static native byte[] nativeStep(long handle, byte[] bridge, String operation, int id, byte[] text);
    private static native void nativeClose(long handle);
}

