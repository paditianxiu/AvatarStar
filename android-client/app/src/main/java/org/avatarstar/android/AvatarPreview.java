package org.avatarstar.android;

import android.graphics.Bitmap;
import android.graphics.Canvas;
import android.graphics.Color;
import android.graphics.Paint;
import android.graphics.Rect;
import android.os.SystemClock;
import android.util.Log;
import android.util.LruCache;

import java.io.Closeable;
import java.io.IOException;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.FloatBuffer;
import java.util.ArrayList;
import java.util.Collections;
import java.util.Comparator;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.Objects;
import java.util.function.Function;

/** Resolves the appearance slots set by the original lg/CharacterInfo Lua bindings. */
final class AvatarPreview implements Closeable {
    private static final String ROOT = "/mesh/character/thirdperson/avatar/";
    private static final String[] HEAD = {"beard", "hair", "helmet"};
    private static final String[] DRESS = {"underwear", "outerwear", "trousers", "glove", "shoes"};
    private static final String[] TRINKET = {"movable", "aboveneck", "upperbody", "lowerbody"};
    private static final float[] DEFAULT_QUATERNION = {0, 0, 0, 1};
    private final ScriptUi.Archives archives;
    private final Function<String, Bitmap> textures, weaponTextures;
    private final PreviewRenderer renderer;
    private final LruCache<String, List<PdeMesh.Primitive>> meshCache = new LruCache<>(8 * 1024 * 1024) {
        @Override protected int sizeOf(String key, List<PdeMesh.Primitive> value) {
            int bytes = 1;
            for (var part : value) {
                bytes += part.vertices().capacity() * Float.BYTES + part.indices().capacity() * Short.BYTES;
                if (part.lightUv() != null) bytes += part.lightUv().capacity() * Float.BYTES;
                if (part.skin() != null) bytes += part.skin().weights().length * (Float.BYTES + 1);
            }
            return bytes;
        }
    };
    record Weapon(String animationSet, String receiver, String muzzle, String socket, int revision) {}
    private String lastAppearance, lastAnimation, loadedAnimation;
    private Weapon lastWeapon;
    private BackDevice lastDevice;
    private boolean lastWorkshop;
    private PdePose equipPose;
    private byte[] skeleton;
    private List<PdePose.RigidTransform> attached = List.of();
    private Bitmap lastPreview;
    private List<PreviewRenderer.Draw> draws = List.of();
    private List<PdePose.Skinning> skinned = List.of();
    private PdePose pose;
    private long loopStart, renderedAt;
    private float lastRotation;

    AvatarPreview(ScriptUi.Archives archives, Function<String, Bitmap> textures,
                  Function<String, Bitmap> weaponTextures) {
        this(archives, textures, weaponTextures, new PreviewRenderer());
    }

    AvatarPreview(ScriptUi.Archives archives, Function<String, Bitmap> textures,
                  Function<String, Bitmap> weaponTextures, PreviewRenderer renderer) {
        this.archives = archives;
        this.textures = textures;
        this.weaponTextures = weaponTextures;
        this.renderer = renderer;
    }

    static AvatarPreview forBattle(ScriptUi.Archives archives, Function<String, Bitmap> textures,
                                   Function<String, Bitmap> weaponTextures) {
        return new AvatarPreview(archives, textures, weaponTextures, null);
    }

    private final Map<String, PdePose> battleClips = new HashMap<>();
    private Weapon battleWeapon;
    private PdePose lastBattlePose, lastBattleOverlay;
    private int lastBattleFrame = -1, lastOverlayFrame;

    private record WingPart(PdePose.Skinning skinning, PdePose.RigidTransform mount) {}
    private List<WingPart> wingParts = List.of();
    private final Map<String, PdePose> wingClips = new HashMap<>();
    private byte[] wingSkeleton;
    private String wingAnimationSet, wingAction;
    private PdePose lastWingPose;
    private int lastWingFrame = -1;
    private long wingActionAt;

    List<PreviewRenderer.Draw> battleMesh(String appearance, Weapon weapon, String wing, String wingSet) throws IOException {
        battleWeapon = weapon;
        battleClips.clear();
        draws = List.of();
        skinned = List.of();
        attached = List.of();
        lastBattlePose = null;
        wingParts = List.of();
        if (appearance.isEmpty()) return draws;
        if (skeleton == null) skeleton = archives.read("/skeleton/basemodel.skel");
        pose = battleClip("stdidle");
        if (pose == null) pose = battleClip("idlea");
        prepare(appearance, "idlea", weapon, true);
        loadBackDevice(wing, wingSet);
        battlePose(battleEquipDuration() > 0 ? "stdchange2" : "stdidle", 0, false);
        return draws;
    }

    boolean hasBackDevice() { return !wingParts.isEmpty(); }

    private void loadBackDevice(String model, String set) {
        if (!model.matches("[a-z0-9_-]{1,54}") || !set.matches("[a-z0-9_-]{1,48}")) return;
        if (!set.equals(wingAnimationSet)) {
            wingAnimationSet = set;
            wingSkeleton = null;
            wingClips.clear();
        }
        lastWingPose = null;
        lastWingFrame = -1;
        wingAction = null;
        try {
            String path = ROOT + "indie/wing/mesh_" + model;
            var parts = mesh(path + "_lod0.mesh");
            if (parts.isEmpty()) parts = mesh(path + ".mesh");
            if (parts.isEmpty()) return;
            if (wingSkeleton == null) wingSkeleton = archives.read("/skeleton/" + set + ".skel");
            PdePose idle = wingClip("idle");
            var newDraws = new ArrayList<>(draws);
            var newParts = new ArrayList<WingPart>();
            for (var part : parts) {
                int size = part.vertices().capacity() * Float.BYTES;
                boolean skinned = idle != null && part.skin() != null;
                FloatBuffer local = skinned ? ByteBuffer.allocateDirect(size).order(ByteOrder.nativeOrder()).asFloatBuffer() : part.vertices();
                FloatBuffer mounted = ByteBuffer.allocateDirect(size).order(ByteOrder.nativeOrder()).asFloatBuffer();
                Bitmap texture = part.colorMap() == null ? null : textures.apply(part.colorMap());
                var skinning = skinned ? new PdePose.Skinning(part, idle.resolve(part.skin()), local) : null;
                newParts.add(new WingPart(skinning, new PdePose.RigidTransform(local, mounted, skinned)));
                newDraws.add(new PreviewRenderer.Draw(part, mounted, texture, false, null));
            }
            wingParts = newParts;
            draws = newDraws;
            animateBackDevice(false, true, false, 0);
        } catch (IOException error) {
            Log.w(ScriptUi.TAG, "Cannot load PDE wing " + model, error);
        }
    }

    private PdePose wingClip(String action) {
        if (wingSkeleton == null) return null;
        if (wingClips.containsKey(action)) return wingClips.get(action);
        PdePose result = null;
        try {
            String base = "/animation/character/indie/wing/" + wingAnimationSet + "/";
            byte[] track = archives.read(base + action + ".anim");
            if (track == null && action.equals("idle")) track = archives.read(base + "idle_an.anim");
            if (track == null && action.equals("fly")) track = archives.read(base + "jump.anim");
            if (track == null && action.equals("jumpup")) track = archives.read(base + "jump_up.anim");
            if (track == null && action.equals("jumpdown")) track = archives.read(base + "jump_down.anim");
            if (track != null || action.equals("idle")) result = new PdePose(wingSkeleton, track);
        } catch (IOException error) {
            Log.w(ScriptUi.TAG, "Cannot load PDE wing animation " + wingAnimationSet + "/" + action, error);
        }
        wingClips.put(action, result);
        return result;
    }

    boolean animateBackDevice(boolean flying, boolean grounded, boolean rising, long now) {
        if (wingParts.isEmpty()) return false;
        String action = flying ? "fly" : grounded ? "idle" : rising ? "jumpup" : "jumpdown";
        if (!action.equals(wingAction)) {
            wingAction = action;
            wingActionAt = now;
        }
        PdePose clip = wingClip(action);
        if (clip == null) clip = wingClip("idle");
        if (clip == null) return false;
        boolean loop = flying || grounded;
        int frame = clip.frameAt(now - wingActionAt, loop);
        if (clip == lastWingPose && frame == lastWingFrame) return false;
        clip.evaluateFrame(frame);
        for (var wing : wingParts) {
            if (wing.skinning() != null) wing.skinning().deform(clip);
            if (lastBattlePose != null) wing.mount().mountBack(lastBattlePose);
        }
        lastWingPose = clip;
        lastWingFrame = frame;
        return true;
    }

    long battleEquipDuration() {
        if (attached.isEmpty()) return 0;
        return battleActionDuration("stdchange2");
    }

    String battleAttackAction() {
        if (battleClip("stdshoot") != null) return "stdshoot";
        for (String action : List.of("stdshoot1", "stdshoot2", "stdshoot3")) {
            if (battleClip(action) != null) return action;
        }
        return null;
    }

    float[] weaponMuzzle(String path) {
        if (!path.matches("/?skeleton/[A-Za-z0-9_-]{1,80}\\.skel")) return null;
        try {
            byte[] bytes = archives.read(path);
            if (bytes != null) return new PdePose(bytes, null).jointPoint("Gun_Fire", 0, 0, 0);
        } catch (IOException error) {
            Log.w(ScriptUi.TAG, "Cannot read PDE muzzle joint " + path, error);
        }
        return null;
    }

    float[] battleMuzzle(float[] point) {
        if (point == null || battleWeapon == null || lastBattlePose == null) return null;
        return lastBattlePose.jointPoint(battleWeapon.socket(), point[0], point[1], point[2]);
    }

    long battleActionDuration(String action) {
        PdePose clip = battleClip(action);
        return clip == null ? 0 : clip.durationMillis();
    }

    boolean battlePose(String action, long elapsed, boolean loop) {
        return battlePose(action, elapsed, loop, null, 0);
    }

    boolean battlePose(String action, long elapsed, boolean loop, String overlayAction, long overlayElapsed) {
        PdePose current = battleClip(action);
        if (current == null) current = pose;
        if (current == null) return false;
        int frame = current.frameAt(elapsed, loop);
        PdePose overlay = overlayAction == null ? null : battleClip(overlayAction);
        int overlayFrame = overlay == null ? 0 : overlay.frameAt(overlayElapsed, false);
        if (current == lastBattlePose && frame == lastBattleFrame
                && overlay == lastBattleOverlay && overlayFrame == lastOverlayFrame) return false;
        current.evaluateFrame(frame, overlay, overlayFrame);
        for (var part : skinned) part.deform(current);
        for (var wing : wingParts) wing.mount().mountBack(current);
        if (battleWeapon != null) {
            for (var part : attached) part.attach(current, battleWeapon.socket());
        }
        lastBattlePose = current;
        lastBattleFrame = frame;
        lastBattleOverlay = overlay;
        lastOverlayFrame = overlayFrame;
        return true;
    }

    private PdePose battleClip(String action) {
        if (battleClips.containsKey(action)) return battleClips.get(action);
        String set = battleWeapon == null ? "knives_01" : battleWeapon.animationSet();
        PdePose result = null;
        try {
            byte[] bytes = null;
            if (set.matches("[A-Za-z0-9_-]{1,80}")) {
                String base = "/animation/character/thirdperson/male/" + set + "/";
                bytes = archives.read(base + action + ".anim");
                if (bytes == null && action.equals("stdchange2")) bytes = archives.read(base + "stdchange.anim");
                if (bytes == null && action.equals("stdidle")) bytes = archives.read(base + "stdweaponidle.anim");
            }
            if (action.startsWith("fly") || action.equals("takeoff")) {
                bytes = archives.read("/animation/character/thirdperson/male/fly/" + action + ".anim");
            }
            if (bytes == null && action.equals("idlea")) bytes = archives.read("/animation/character/avatar/idlea.anim");
            if (bytes != null) result = new PdePose(skeleton, bytes);
        } catch (IOException error) {
            Log.w(ScriptUi.TAG, "Cannot read PDE battle animation " + set + "/" + action, error);
        }
        battleClips.put(action, result);
        return result;
    }

    Bitmap render(String appearance, String animation, float rotation) {
        return render(appearance, animation, rotation, null, false, null);
    }

    Bitmap render(String appearance, String animation, float rotation, Weapon weapon, boolean workshop) {
        return render(appearance, animation, rotation, weapon, workshop, null);
    }

    Bitmap render(String appearance, String animation, float rotation, Weapon weapon, boolean workshop, BackDevice device) {
        boolean changed = !appearance.equals(lastAppearance) || !animation.equals(lastAnimation)
                || !Objects.equals(weapon, lastWeapon) || workshop != lastWorkshop || !Objects.equals(device, lastDevice);
        long now = SystemClock.uptimeMillis();
        if (changed) {
            lastAppearance = appearance;
            lastAnimation = animation;
            lastWeapon = weapon;
            lastWorkshop = workshop;
            lastDevice = device;
            wingParts = List.of();
            attached = List.of();
            lastPreview = null;
            draws = List.of();
            skinned = List.of();
            if (appearance.isEmpty()) {
                renderer.resetTextures();
                return null;
            }
            loopStart = now;
            try {
                prepare(appearance, animation, weapon, false);
                if (device != null && pose != null) loadBackDevice(device.model(), device.animation());
            } catch (IOException | IllegalArgumentException error) {
                Log.w(ScriptUi.TAG, "Cannot load PDE character preview", error);
                return null;
            }
        }
        if (draws.isEmpty() || (!changed && (rotation == lastRotation && (!animating() || now - renderedAt < 84)))) return lastPreview;
        try {
            if (animating()) {
                long elapsed = now - loopStart;
                long intro = equipPose == null ? 0 : equipPose.durationMillis();
                PdePose current = elapsed < intro ? equipPose : pose;
                current.evaluate(elapsed < intro ? elapsed : elapsed - intro);
                for (var part : skinned) part.deform(current);
                for (var part : attached) part.attach(current, weapon.socket());
                animateBackDevice(false, true, false, now);
                for (var wing : wingParts) wing.mount().mountBack(current);
            }
            lastPreview = renderer.draw(draws, rotation, workshop);
            lastRotation = rotation;
            renderedAt = now;
            if (changed && lastPreview != null) {
                Log.i(ScriptUi.TAG, "Rendered " + draws.size() + " indexed PDE meshes in GLES, " + skinned.size() + " skinned");
            }
        } catch (IOException | IllegalArgumentException error) {
            Log.w(ScriptUi.TAG, "Cannot render PDE character preview", error);
            skinned = List.of();
            attached = List.of();
        }
        return lastPreview;
    }

    Bitmap renderCard(String appearance, int position) {
        String animation = switch (position) {
            case 1, 2, 3, 4, 5, 6, 8, 9 -> "card_0" + position + "_pose";
            default -> "idlea";
        };
        draws = List.of();
        skinned = List.of();
        try {
            prepare(appearance, animation, null, false);
            if (draws.isEmpty()) return null;
            if (pose != null) {
                pose.evaluateFrame(0);
                for (var part : skinned) part.deform(pose);
            }
            Bitmap frame = renderer.draw(draws, 0, false);
            int width = frame.getWidth(), height = frame.getHeight();
            int[] pixels = new int[width * height];
            frame.getPixels(pixels, 0, width, 0, 0, width, height);
            int left = width, top = height, right = -1, bottom = -1;
            for (int y = 0; y < height; y++) {
                for (int x = 0; x < width; x++) {
                    if ((pixels[y * width + x] >>> 24) == 0) continue;
                    left = Math.min(left, x);
                    right = Math.max(right, x);
                    top = Math.min(top, y);
                    bottom = Math.max(bottom, y);
                }
            }
            Bitmap cropped = right < 0 ? null : Bitmap.createBitmap(frame, left, top, right - left + 1, bottom - top + 1);
            if (cropped != frame) frame.recycle();
            return cropped;
        } catch (IOException | IllegalArgumentException error) {
            Log.w(ScriptUi.TAG, "Cannot render PDE character card", error);
            return null;
        }
    }

    boolean hasAttachedWeapon() { return !attached.isEmpty(); }

    boolean animating() { return !skinned.isEmpty() || !attached.isEmpty() || !wingParts.isEmpty(); }

    private void prepare(String appearance, String animation, Weapon weapon, boolean battle) throws IOException {
        String[] slots = appearance.split("\0", -1);
        if (slots.length != 18) throw new IOException("Invalid character preview slots");
        Map<?, ?> skin = parts(slots[0]);
        String skinKey = resource(skin);
        if (skinKey == null) skinKey = "onecolor_skin";
        String folder = skinKey.equals("onecolor_skin") ? "basemodel" : "skin";
        Bitmap skinMap = colorTexture(ROOT + folder + "/tex_" + skinKey, skin, 4);
        List<PreviewRenderer.Draw> draws = new ArrayList<>();
        // The costume pack uses tiny, entirely transparent skin textures to disable the base avatar.
        if (!isHiddenSkin(skinMap)) {
            List<Bitmap> dress = dressMaps(slots);
            Bitmap bodyMap = dress.isEmpty() ? skinMap : composite(skinMap, dress);
            addMesh(draws, "basemodel/body01.mesh", bodyMap, skin, 4, null);
            addMesh(draws, "basemodel/head01.mesh", skinMap, skin, 4, null);
            addDecals(draws, slots[13]);
            // The atlas faces the viewer's left. l_eye is on the model's left
            // (viewer right), so it uses the reflected frame.
            face(draws, slots[1], "eye", "l_eye", 13, 3, true);
            face(draws, slots[1], "eye", "r_eye", 13, 8, false);
            face(draws, slots[2], "mouth", "mouth", 8, 3, false);
            face(draws, slots[3], "nose", "nose", 8, 3, false);
        }
        Map<?, ?> ear = parts(slots[4]);
        String earResource = resource(ear);
        if (earResource != null && !Boolean.TRUE.equals(ear.get(4L))) {
            addAttachment(draws, "head/ear/mesh_" + earResource + "_left.mesh", ear, 31,
                    fields(ear, 9, 3), quaternion(ear, 12), field(ear, 16, 1));
            addAttachment(draws, "head/ear/mesh_" + earResource + "_right.mesh", ear, 31,
                    fields(ear, 20, 3), quaternion(ear, 23), field(ear, 27, 1));
        }
        for (int index = 0; index < HEAD.length; index++) {
            Map<?, ?> part = parts(slots[5 + index]);
            String resource = resource(part);
            if (resource != null) addMesh(draws, "head/" + HEAD[index] + "/mesh_" + resource + ".mesh", null, part, 4, null);
        }
        for (int index = 0; index < TRINKET.length; index++) {
            for (Object value : parts(slots[14 + index]).values()) {
                if (!(value instanceof Map<?, ?> part)) continue;
                String resource = resource(part);
                if (resource == null) continue;
                String path = "trinket/" + TRINKET[index] + "/mesh_" + resource + ".mesh";
                if (index == 0) addAttachment(draws, path, part, 19,
                        fields(part, 4, 3), quaternion(part, 7), field(part, 11, 1));
                else addMesh(draws, path, null, part, 4, null);
            }
        }
        if (!battle) {
            loadPose(animation, weapon);
            renderer.resetTextures();
        }
        if (pose == null) {
            this.draws = draws;
            return;
        }
        List<PreviewRenderer.Draw> posed = new ArrayList<>(draws.size());
        List<PdePose.Skinning> deform = new ArrayList<>();
        var deformedBuffers = new java.util.IdentityHashMap<PdeMesh.Primitive, FloatBuffer>();
        for (PreviewRenderer.Draw draw : draws) {
            PdeMesh.Primitive part = draw.primitive();
            if (part.skin() == null) {
                posed.add(draw);
                continue;
            }
            FloatBuffer output = deformedBuffers.get(part);
            if (output == null) {
                output = ByteBuffer.allocateDirect(part.vertices().limit() * Float.BYTES).order(ByteOrder.nativeOrder()).asFloatBuffer();
                deformedBuffers.put(part, output);
                deform.add(new PdePose.Skinning(part, pose.resolve(part.skin()), output));
            }
            posed.add(new PreviewRenderer.Draw(part, output, draw.texture(), draw.opaque(), draw.uv(), draw.lightMap(), draw.stamp()));
        }
        if (weapon != null && (battle || equipPose != null)) {
            List<PdePose.RigidTransform> held = new ArrayList<>();
            addWeaponMesh(posed, held, weapon.receiver());
            if (!weapon.muzzle().equals(weapon.receiver())) addWeaponMesh(posed, held, weapon.muzzle());
            attached = held;
            Log.i(ScriptUi.TAG, "PDE weapon animation " + weapon.animationSet() + ": " + held.size() + " meshes");
        }
        this.draws = posed;
        skinned = deform;
    }

    private static boolean isHiddenSkin(Bitmap skin) {
        if (skin == null || !skin.hasAlpha() || skin.getWidth() > 4 || skin.getHeight() > 4) return false;
        for (int y = 0; y < skin.getHeight(); y++) {
            for (int x = 0; x < skin.getWidth(); x++) {
                if (Color.alpha(skin.getPixel(x, y)) != 0) return false;
            }
        }
        return true;
    }

    private void addWeaponMesh(List<PreviewRenderer.Draw> draws, List<PdePose.RigidTransform> held, String path) {
        if (!path.matches("[A-Za-z0-9_-]+/[A-Za-z0-9_-]+\\.mesh")) return;
        try {
            for (var part : mesh("/mesh/weapon/" + path)) {
                FloatBuffer rest = part.vertices();
                FloatBuffer output = ByteBuffer.allocateDirect(rest.capacity() * Float.BYTES)
                        .order(ByteOrder.nativeOrder()).asFloatBuffer();
                Bitmap texture = part.colorMap() == null ? null : weaponTextures.apply(part.colorMap());
                held.add(new PdePose.RigidTransform(rest, output, false));
                draws.add(new PreviewRenderer.Draw(part, output, texture, true, null));
            }
        } catch (IOException error) {
            Log.w(ScriptUi.TAG, "Cannot load PDE weapon mesh " + path, error);
        }
    }

    private void loadPose(String animation, Weapon weapon) {
        String key = animation.matches("[A-Za-z0-9_-]{1,48}") ? animation : "idlea";
        String set = weapon == null ? "" : weapon.animationSet();
        if (!set.matches("[A-Za-z0-9_-]{1,80}")) set = "";
        String cacheKey = set + ":" + key;
        if (cacheKey.equals(loadedAnimation)) return;
        loadedAnimation = cacheKey;
        pose = null;
        equipPose = null;
        try {
            if (skeleton == null) skeleton = archives.read("/skeleton/basemodel.skel");
            if (!set.isEmpty()) {
                String path = "/animation/character/thirdperson/male/" + set + "/";
                byte[] equip = archives.read(path + "stdchange2.anim");
                if (equip == null) equip = archives.read(path + "stdchange.anim");
                byte[] idle = archives.read(path + "stdidlemenu.anim");
                if (idle == null) idle = archives.read(path + "stdidle.anim");
                if (equip != null && idle != null) {
                    var intro = new PdePose(skeleton, equip);
                    pose = new PdePose(skeleton, idle);
                    equipPose = intro;
                    return;
                }
            }
            String directory = key.startsWith("card_") ? "card" : "avatar";
            byte[] track = archives.read("/animation/character/" + directory + "/" + key + ".anim");
            if (track == null && !key.equals("idlea")) track = archives.read("/animation/character/avatar/idlea.anim");
            pose = new PdePose(skeleton, track);
        } catch (IOException error) {
            Log.w(ScriptUi.TAG, "Cannot load the original PDE animation " + cacheKey, error);
        }
    }

    private void face(List<PreviewRenderer.Draw> draws, String slot, String folder, String mesh,
                      int channels, int transform, boolean mirror) throws IOException {
        Map<?, ?> part = parts(slot);
        String key = resource(part);
        if (key == null) return;
        Bitmap atlas = colorTexture(ROOT + "head/" + folder + "/tex_" + key, part, channels);
        if (atlas == null) return;
        // The neutral frame is the first frame of the original face animation.
        // Eye sheets use four columns, mouth sheets two; noses are a single decal.
        Bitmap neutral = atlas;
        if (folder.equals("eye") || folder.equals("mouth")) {
            int columns = folder.equals("eye") ? 4 : 2;
            if (atlas.getWidth() >= columns && atlas.getHeight() >= 4) {
                neutral = Bitmap.createBitmap(atlas, 0, 0, atlas.getWidth() / columns, atlas.getHeight() / 4);
            }
        }
        boolean eye = folder.equals("eye");
        float centerX = .5f - field(part, transform, 0);
        // Appearance Y is positive upwards, while the mesh/texture V axis runs down.
        float centerY = .5f - field(part, transform + 1, 0);
        float theta = field(part, transform + 2, 0);
        // This matrix maps surface UVs into atlas UVs. Increasing scale samples a
        // larger area of the sprite, producing a smaller feature on the model.
        float atlasScale = eye ? 3.2f : 2f;
        float scaleX = atlasScale * Math.max(0.05f, field(part, transform + 3, 1));
        float scaleY = atlasScale * Math.max(0.05f, field(part, transform + 4, 1));
        float c = (float) Math.cos(theta), s = (float) Math.sin(theta);
        float sign = mirror ? -1 : 1;
        float[] uv = {sign * c * scaleX, sign * s * scaleX, .5f - sign * (c * centerX + s * centerY) * scaleX,
                -s * scaleY, c * scaleY, (eye ? .64f : .5f) - (-s * centerX + c * centerY) * scaleY};
        addMesh(draws, "basemodel/" + mesh + ".mesh", neutral, part, channels, uv);
    }

    private record DressLayer(int order, Bitmap texture) {}

    private List<Bitmap> dressMaps(String[] slots) throws IOException {
        List<DressLayer> layers = new ArrayList<>();
        for (int index = 0; index < DRESS.length; index++) {
            for (Object value : parts(slots[8 + index]).values()) {
                if (!(value instanceof Map<?, ?> part)) continue;
                String key = resource(part);
                if (key == null) continue;
                Bitmap texture = colorTexture(ROOT + "dress/" + DRESS[index] + "/tex_" + key, part, 4);
                if (texture != null) layers.add(new DressLayer((int) field(part, 3, 0), texture));
            }
        }
        layers.sort(Comparator.comparingInt(DressLayer::order));
        List<Bitmap> result = new ArrayList<>(layers.size());
        for (DressLayer layer : layers) result.add(layer.texture());
        return result;
    }

    private static Bitmap composite(Bitmap base, List<Bitmap> layers) {
        Bitmap result = Bitmap.createBitmap(512, 512, Bitmap.Config.ARGB_8888);
        Canvas canvas = new Canvas(result);
        Paint paint = new Paint(Paint.FILTER_BITMAP_FLAG);
        Rect bounds = new Rect(0, 0, result.getWidth(), result.getHeight());
        if (base != null) canvas.drawBitmap(base, null, bounds, paint);
        for (Bitmap layer : layers) canvas.drawBitmap(layer, null, bounds, paint);
        return result;
    }

    private Bitmap colorTexture(String path, Map<?, ?> appearance, int channels) {
        Bitmap color = textures.apply(path + "_c.dds");
        if (color == null || field(appearance, channels, 0) == 0) return color;
        return colorize(color, textures.apply(path + "_m.dds"), appearance, channels,
                path.endsWith("/tex_avatar_skin"));
    }

    private static Bitmap colorize(Bitmap color, Bitmap mask, Map<?, ?> part, int channels) {
        return colorize(color, mask, part, channels, false);
    }

    private static Bitmap colorize(Bitmap color, Bitmap mask, Map<?, ?> part, int channels, boolean stripedBase) {
        int count = Math.min(3, (int) field(part, channels, 0));
        if (color == null || mask == null || count <= 0) return color;
        float[][] palette = new float[3][3];
        // Single-channel avatar cards expose only the skin tone. The remaining mask channels are fixed stripes.
        float unlisted = stripedBase && count == 1 ? .025f : .5f;
        for (int zone = 0; zone < 3; zone++) {
            for (int rgb = 0; rgb < 3; rgb++) {
                palette[zone][rgb] = zone < count ? field(part, channels + 1 + zone * 3 + rgb, 127.5f) / 255f : unlisted;
            }
        }
        int colorWidth = color.getWidth(), colorHeight = color.getHeight();
        int maskWidth = mask.getWidth(), maskHeight = mask.getHeight();
        // Some skins use a tiny constant diffuse texture and put all detail in a full-resolution mask.
        int width = Math.max(colorWidth, maskWidth), height = Math.max(colorHeight, maskHeight);
        int[] colors = new int[colorWidth * colorHeight];
        int[] masks = new int[maskWidth * maskHeight];
        int[] pixels = width == colorWidth && height == colorHeight ? colors : new int[width * height];
        color.getPixels(colors, 0, colorWidth, 0, 0, colorWidth, colorHeight);
        mask.getPixels(masks, 0, maskWidth, 0, 0, maskWidth, maskHeight);
        for (int y = 0; y < height; y++) {
            int colorRow = y * colorHeight / height * colorWidth;
            int maskRow = y * maskHeight / height * maskWidth;
            for (int x = 0; x < width; x++) {
                int pixel = colors[colorRow + x * colorWidth / width];
                if (Color.alpha(pixel) == 0) continue;
                int zone = masks[maskRow + x * maskWidth / width];
                float r = Color.red(zone) / 255f, g = Color.green(zone) / 255f, b = Color.blue(zone) / 255f;
                pixels[y * width + x] = Color.argb(Color.alpha(pixel),
                        channel(Color.red(pixel), r, g, b, palette, 0),
                        channel(Color.green(pixel), r, g, b, palette, 1),
                        channel(Color.blue(pixel), r, g, b, palette, 2));
            }
        }
        return Bitmap.createBitmap(pixels, width, height, Bitmap.Config.ARGB_8888);
    }

    private static int channel(int base, float r, float g, float b, float[][] palette, int rgb) {
        // c_cartoon_channel_lod_0 and faceanim_ps use neutral gray for the unmasked region.
        float adjustment = r * (palette[0][rgb] - .5f) + g * (palette[1][rgb] - .5f) + b * (palette[2][rgb] - .5f);
        return Math.max(0, Math.min(255, Math.round(base + adjustment * (255 - Math.abs(2 * base - 255)))));
    }

    private void addDecals(List<PreviewRenderer.Draw> draws, String slot) throws IOException {
        var surfaceDraws = List.copyOf(draws);
        for (Object value : parts(slot).values()) {
            if (!(value instanceof Map<?, ?> part)) continue;
            String key = resource(part);
            if (key == null) continue;
            Bitmap texture = colorTexture(ROOT + "decal/tex_" + key, part, 20);
            if (texture == null) continue;
            float[] center = fields(part, 3, 3);
            for (int i = 0; i < 3; i++) center[i] -= field(part, 11 + i, 0);
            float[] rotation = quaternion(part, 14);
            for (int i = 0; i < 3; i++) rotation[i] = -rotation[i];
            center = rotate(center, rotation);
            float[] normal = unit(rotate(fields(part, 7, 3), rotation), new float[]{0, 0, 1});
            float[] right = unit(new float[]{normal[2], 0, -normal[0]}, new float[]{1, 0, 0});
            float[] up = cross(normal, right);
            float angle = field(part, 10, 0), c = (float) Math.cos(angle), s = (float) Math.sin(angle);
            float[] u = new float[3], v = new float[3];
            float scale = Math.max(0.2f, Math.min(100, Math.abs(field(part, 6, 10)))) * 0.39f;
            for (int i = 0; i < 3; i++) {
                u[i] = scale * (right[i] * c + up[i] * s);
                v[i] = -scale * (up[i] * c - right[i] * s);
            }
            var stamp = new PreviewRenderer.Stamp(center, u, v, normal);
            for (var draw : surfaceDraws) {
                draws.add(new PreviewRenderer.Draw(draw.primitive(), draw.vertices(), texture, false, null, null, stamp));
            }
        }
    }

    private void addAttachment(List<PreviewRenderer.Draw> draws, String path, Map<?, ?> appearance, int channels,
                               float[] center, float[] rotation, float scale) throws IOException {
        for (var part : mesh(ROOT + path)) {
            FloatBuffer source = part.vertices();
            FloatBuffer transformed = ByteBuffer.allocateDirect(source.limit() * Float.BYTES)
                    .order(ByteOrder.nativeOrder()).asFloatBuffer();
            for (int vertex = 0; vertex < source.limit(); vertex += PdeMesh.FLOATS_PER_VERTEX) {
                float[] position = rotate(new float[]{source.get(vertex), source.get(vertex + 1), source.get(vertex + 2)}, rotation);
                float[] normal = rotate(new float[]{source.get(vertex + 3), source.get(vertex + 4), source.get(vertex + 5)}, rotation);
                for (int axis = 0; axis < 3; axis++) transformed.put(position[axis] * scale + center[axis]);
                transformed.put(normal);
                transformed.put(source.get(vertex + 6)).put(source.get(vertex + 7));
            }
            transformed.flip();
            var attached = new PdeMesh.Primitive(transformed, part.indices(), part.colorMap(), part.maskMap(),
                    part.skin(), part.lightUv(), part.lightMap(), part.blend());
            draws.add(new PreviewRenderer.Draw(attached, material(part, appearance, channels), false, null));
        }
    }

    private static float[] fields(Map<?, ?> part, int start, int count) {
        float[] values = new float[count];
        for (int i = 0; i < count; i++) values[i] = field(part, start + i, 0);
        return values;
    }

    private static float[] quaternion(Map<?, ?> part, int index) {
        return unit(fields(part, index, 4), DEFAULT_QUATERNION.clone());
    }

    private static float[] rotate(float[] value, float[] quaternion) {
        float[] twiceCross = cross(quaternion, value);
        for (int i = 0; i < 3; i++) twiceCross[i] *= 2;
        float[] crossAgain = cross(quaternion, twiceCross);
        for (int i = 0; i < 3; i++) value[i] += quaternion[3] * twiceCross[i] + crossAgain[i];
        return value;
    }

    private static float[] cross(float[] a, float[] b) {
        return new float[]{a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]};
    }

    private static float[] unit(float[] values, float[] fallback) {
        float lengthSquared = 0;
        for (float value : values) lengthSquared += value * value;
        if (lengthSquared < 1e-8f || !Float.isFinite(lengthSquared)) return fallback;
        float factor = 1f / (float) Math.sqrt(lengthSquared);
        for (int i = 0; i < values.length; i++) values[i] *= factor;
        return values;
    }

    private Bitmap material(PdeMesh.Primitive part, Map<?, ?> appearance, int channels) {
        if (part.colorMap() == null) return null;
        Bitmap texture = textures.apply(part.colorMap());
        if (part.maskMap() != null && field(appearance, channels, 0) > 0) {
            texture = colorize(texture, textures.apply(part.maskMap()), appearance, channels);
        }
        return texture;
    }

    private void addMesh(List<PreviewRenderer.Draw> draws, String path, Bitmap override,
                         Map<?, ?> appearance, int channels, float[] uv) throws IOException {
        for (PdeMesh.Primitive part : mesh(ROOT + path)) {
            Bitmap texture = override != null ? override : material(part, appearance, channels);
            boolean opaque = path.equals("basemodel/body01.mesh") || path.equals("basemodel/head01.mesh");
            draws.add(new PreviewRenderer.Draw(part, texture, opaque, uv));
        }
    }

    private List<PdeMesh.Primitive> mesh(String path) throws IOException {
        List<PdeMesh.Primitive> parts = meshCache.get(path);
        if (parts == null) {
            byte[] bytes = archives.read(path);
            parts = bytes == null ? Collections.emptyList() : PdeMesh.decode(bytes);
            meshCache.put(path, parts);
        }
        return parts;
    }

    private static Map<?, ?> parts(String slot) throws IOException {
        if (slot.isEmpty()) return Collections.emptyMap();
        Object value = LuaData.read("item=" + slot).get("item");
        return value instanceof Map<?, ?> parts ? parts : Collections.emptyMap();
    }

    private static String resource(Map<?, ?> part) {
        Object value = part.get(1L);
        return value instanceof String key && key.matches("[A-Za-z0-9_-]{1,96}") ? key : null;
    }

    private static float field(Map<?, ?> part, long index, float fallback) {
        if (!(part.get(index) instanceof Number value)) return fallback;
        float number = value.floatValue();
        return Float.isFinite(number) ? number : fallback;
    }

    @Override public void close() {
        if (renderer != null) renderer.close();
        meshCache.evictAll();
        lastPreview = null;
    }
}
