package org.avatarstar.android;

import android.graphics.Bitmap;
import android.opengl.Matrix;
import java.io.Closeable;
import java.io.IOException;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.FloatBuffer;
import java.nio.ShortBuffer;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.HashSet;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.function.Function;

/** Draws the mesh instances declared by the original level script at the server spawn. */
final class BattleScene implements Closeable {
    private static final int RENDER_LONG_EDGE = 960;
    private final ScriptUi.Archives archives;
    private final Function<String, Bitmap> textures, opaqueTextures;
    private final AvatarPreview avatar;
    private PreviewRenderer renderer;
    private RenderFrame lastGpuFrame;
    private List<PreviewRenderer.Draw> snapshotSource, actorSnapshot;
    private long mapRevision;
    private final Map<Integer, RemoteActor> remoteActors = new LinkedHashMap<>();
    private final Map<String, AvatarPreview.Weapon> remoteWeapons = new HashMap<>();
    private List<PracticeRoomChannel.RemotePlayer> remoteSnapshot;

    record ActorPass(int uid, List<PreviewRenderer.Draw> draws, float[] camera) {}
    record RenderFrame(long mapRevision, int width, int height, List<PreviewRenderer.Draw> world,
                       List<PreviewRenderer.Draw> actor, float[] camera, float[] actorCamera, float[] sky,
                       float actorOpacity, List<ActorPass> peers, List<PreviewRenderer.Draw> shotEffects) {}
    private List<PreviewRenderer.Draw> map = List.of();
    private List<PreviewRenderer.Draw> actor = List.of();
    private List<CameraSurface> cameraSurfaces = List.of();
    private List<PdeCollision> collision = List.of();
    private String animation = "stdidle";
    private static final float AIM_DISTANCE = 16f;
    private static final float CAMERA_SHOULDER = .9f;
    private long clock, equippedAt = -1, animationAt, nextShotAt, attackAt = -1;
    private String attackAction;
    private long attackDuration, recoilLead;
    private float[] muzzlePoint;
    private int weaponSlot, shotInterval, reloadCooldown;
    private WeaponFire.Style fireStyle;
    private Bitmap tracerTexture, flashTexture;
    private final List<WeaponFire.Visual> shotEffects = new ArrayList<>();
    private final Map<Integer, Magazine> magazines = new HashMap<>();
    private final Map<Integer, ActiveEffect> effects = new HashMap<>();
    private final Map<Integer, PlacedSkill> placedSkills = new HashMap<>();
    private List<PreviewRenderer.Draw> world = List.of();
    private boolean previousStealth;
    private record ActiveEffect(long expiresAt, float speed) {}
    private record PlacedSkill(long expiresAt, List<PreviewRenderer.Draw> draws) {}

    private static final class Magazine {
        final String resource;
        final int capacity;
        int rounds;
        long reloadAt = -1, animationEnd, replyDeadline, refillReadyAt;
        int serverCooldown;
        Integer confirmedRounds;

        Magazine(String resource, int capacity) {
            this.resource = resource;
            this.capacity = this.rounds = capacity;
        }

        boolean reloading() { return reloadAt >= 0; }

        void advance(long now) {
            if (!reloading() || now < animationEnd) return;
            if (confirmedRounds != null) {
                if (now < refillReadyAt) return;
                rounds = confirmedRounds;
            } else if (now < replyDeadline) return;
            reloadAt = -1;
            confirmedRounds = null;
        }
    }
    private boolean fireHeld, fireQueued;
    private float far;
    private float near;
    private float[] sky;
    private View view;
    private String wingModel = "", wingAnimation = "";
    private BattleMotion.FlightProfile flight;
    private boolean wingLoaded;
    private BattleMotion motion;
    private float renderedFacing;
    private Bitmap image;
    private float aspect;

    record View(float x, float y, float z, float yaw, float orbit, float pitch) {}
    record Shot(int slot, float x, float y, float z, float yaw, float pitch) {}

    BattleScene(ScriptUi.Archives archives, Function<String, Bitmap> textures,
                Function<String, Bitmap> opaqueTextures) {
        this.archives = archives;
        this.textures = textures;
        this.opaqueTextures = opaqueTextures;
        this.avatar = AvatarPreview.forBattle(archives, textures, opaqueTextures);
    }

    void load(List<String> args) throws IOException {
        clear();
        if (args.size() != 8 || args.get(6).length() > 1_000_000 || args.get(7).length() > 1_000_000) throw new IOException("PDE 地图没有可加载的场景模型");
        near = Math.max(.02f, number(args.get(1)));
        far = Math.max(near + 1, Math.min(10000, number(args.get(2))));
        sky = new float[]{number(args.get(3)), number(args.get(4)), number(args.get(5))};
        var decoded = new HashMap<String, List<PdeMesh.Primitive>>();
        var material = new HashMap<String, Bitmap>();
        var draws = new ArrayList<PreviewRenderer.Draw>();
        var obstacles = new ArrayList<CameraSurface>();
        IOException missing = null;
        for (String object : args.get(6).split("\n")) {
            String[] fields = object.split("\\|", -1);
            if (fields.length != 8 || !fields[0].matches("[a-zA-Z0-9_.-]+(/[a-zA-Z0-9_.-]+)*\\.mesh")
                    || fields[0].contains("..")) throw new IOException("无效的 PDE 场景模型路径");
            String path = "mesh/scene/" + fields[0];
            List<PdeMesh.Primitive> parts = decoded.get(path);
            if (parts == null) {
                byte[] data = archives.read(path);
                if (data == null) {
                    missing = new IOException("缺少 PDE 场景模型 " + fields[0]);
                    continue;
                }
                parts = PdeMesh.decode(data);
                decoded.put(path, parts);
            }
            float x = number(fields[1]), y = number(fields[2]), z = number(fields[3]);
            float[] rotation = rotation(number(fields[4]), number(fields[5]), number(fields[6]), number(fields[7]));
            for (PdeMesh.Primitive part : parts) {
                if (part.blend() == 4 || part.colorMap() == null) continue;
                Bitmap color = material.get(part.colorMap());
                if (color == null && !material.containsKey(part.colorMap())) {
                    color = textures.apply(part.colorMap());
                    material.put(part.colorMap(), color);
                }
                if (color == null) continue;
                Bitmap light = null;
                if (part.lightMap() != null) {
                    light = material.get(part.lightMap());
                    if (light == null && !material.containsKey(part.lightMap())) {
                        light = textures.apply(part.lightMap());
                        material.put(part.lightMap(), light);
                    }
                }
                FloatBuffer vertices = part.vertices();
                if (x != 0 || y != 0 || z != 0 || rotation != null) vertices = transform(vertices, rotation, x, y, z);
                draws.add(new PreviewRenderer.Draw(part, vertices, color, false, null, light, null));
                if (part.blend() == 0) obstacles.add(new CameraSurface(vertices, part.indices()));
            }
        }
        if (draws.isEmpty()) throw missing != null ? missing : new IOException("PDE 地图没有可渲染的场景材质");
        map = world = draws;
        cameraSurfaces = obstacles;
        var physics = new ArrayList<PdeCollision>();
        for (String object : args.get(7).split("\n")) {
            if (object.isEmpty()) continue;
            String[] fields = object.split("\\|", -1);
            if (fields.length != 8 || !fields[0].matches("[A-Za-z0-9_.-]+(/[A-Za-z0-9_.-]+)*\\.(mesh|physx)")
                    || fields[0].contains("..")) continue;
            String path = "mesh/scene/" + fields[0].substring(0, fields[0].lastIndexOf('.')) + ".physx";
            try {
                byte[] data = archives.read(path);
                if (data == null) continue;
                physics.add(new PdeCollision(data, number(fields[1]), number(fields[2]), number(fields[3]),
                        rotation(number(fields[4]), number(fields[5]), number(fields[6]), number(fields[7]))));
            } catch (IOException error) {
                android.util.Log.w(ScriptUi.TAG, "Cannot load collision mesh " + path, error);
            }
        }
        collision = physics;
        android.util.Log.i(ScriptUi.TAG, "Loaded " + args.get(0) + " from PDE: " + draws.size()
                + " map surfaces, " + collision.size() + " collision meshes");
    }

    void spawn(String appearance, View spawn, AvatarPreview.Weapon weapon, boolean reposition,
               int slot, String resource, int ammo, float cooldown, float fireTime,
               int subtype, String soundGroup, String weaponSkeleton) throws IOException {
        actor = avatar.battleMesh(appearance, weapon, wingModel, wingAnimation);
        wingLoaded = avatar.hasBackDevice();
        if (reposition || motion == null) {
            motion = new BattleMotion(spawn, this::traceMovement);
            magazines.clear();
            effects.clear();
            shotEffects.clear();
            fireHeld = false;
        }
        motion.configureFlight(wingLoaded ? flight : null);
        equippedAt = reposition ? -1 : clock;
        attackAt = -1;
        nextShotAt = 0;
        animation = "stdidle";
        animationAt = 0;
        weaponSlot = slot;
        if (slot != 0) {
            Magazine previous = magazines.get(slot);
            if (previous == null || !previous.resource.equals(resource) || previous.capacity != ammo) {
                magazines.put(slot, new Magazine(resource, ammo));
            }
        }
        shotInterval = Math.round(1000 * Math.max(.04f, Math.min(5f, fireTime > 0 ? fireTime : .18f)));
        fireStyle = slot == 0 ? null : WeaponFire.style(subtype, soundGroup);
        tracerTexture = fireStyle == null ? null : WeaponFire.texture(textures, fireStyle.tracer());
        flashTexture = fireStyle == null ? null : WeaponFire.texture(textures, fireStyle.flash());
        reloadCooldown = (int) Math.ceil(1000 * Math.max(.1f, Math.min(10f, cooldown)));
        attackAction = slot == 0 ? null : avatar.battleAttackAction();
        attackDuration = attackAction == null ? 0 : avatar.battleActionDuration(attackAction);
        // A low frame rate can submit a fresh shot every frame. Sample the visible recoil
        // immediately so automatic fire never keeps resetting to the clip's idle frame.
        recoilLead = ammo < 0 ? 0 : Math.min(42, attackDuration / 4);
        muzzlePoint = tracerTexture != null || flashTexture != null ? avatar.weaponMuzzle(weaponSkeleton) : null;
        fireQueued = false;
        view = null;
        lastGpuFrame = null;
        snapshotSource = actorSnapshot = null;
    }

    void configureDevice(String model, String animation, BattleMotion.FlightProfile profile) {
        wingModel = model;
        wingAnimation = animation;
        flight = profile;
        if (!model.isEmpty()) android.util.Log.i(ScriptUi.TAG,
                "Battle back device " + model + ": flight profile " + (profile == null ? "unavailable" : "ready"));
    }

    boolean hasBackDevice() { return wingLoaded && flight != null; }
    boolean toggleFlight() { return hasBackDevice() && motion != null && motion.toggleFlight(); }
    boolean flying() { return motion != null && motion.flying(); }

    float[] placement(float range) {
        if (motion == null) return null;
        View origin = motion.view();
        float yaw = origin.yaw() + origin.orbit();
        float distance = range > 0 ? Math.min(range, 5f) : 2.5f;
        float dx = (float) Math.sin(yaw) * distance, dz = -(float) Math.cos(yaw) * distance;
        float traceY = origin.y() + .45f;
        float hit = Math.min(traceMovement(origin.x(), traceY, origin.z(), dx, 0, dz),
                trace(origin.x(), traceY, origin.z(), dx, 0, dz));
        // Keep the prop's base clear of the wall, even when the ray ends right on it.
        float clear = hit < 1 ? Math.max(0, hit - .45f / distance) : 1;
        float x = origin.x() + clear * dx, z = origin.z() + clear * dz, top = origin.y() + 1.5f;
        float floor = traceMovement(x, top, z, 0, -8f, 0);
        if (floor >= 1) {
            x = origin.x(); z = origin.z();
            floor = traceMovement(x, top, z, 0, -8f, 0);
        }
        return new float[]{x, floor < 1 ? top - 8 * floor : origin.y(), z};
    }

    void look(float orbit, float pitch) {
        if (motion != null) motion.look(orbit, pitch);
    }

    void input(int buttons) {
        if (motion == null) return;
        if (buttons < 0) {
            motion.release();
            fireHeld = fireQueued = false;
        } else {
            motion.input(buttons);
            boolean pressed = (buttons & BattleMotion.FIRE) != 0;
            if (pressed && !fireHeld) fireQueued = true;
            fireHeld = pressed;
        }
    }

    BattleMotion.Sample advance(long now) {
        if (motion == null) return null;
        clock = now;
        if (equippedAt < 0) equippedAt = now;
        for (Magazine magazine : magazines.values()) magazine.advance(now);
        effects.values().removeIf(effect -> effect.expiresAt() <= now);
        if (!shotEffects.isEmpty() && shotEffects.removeIf(effect -> effect.expired(now))) {
            view = null;
            lastGpuFrame = null;
        }
        if (placedSkills.values().removeIf(device -> device.expiresAt() <= now)) refreshWorld();
        var haste = effects.get(9);
        return motion.advance(now, effects.containsKey(6), haste == null ? 0 : haste.speed());
    }

    void applyEffect(int id, float seconds, float speed) {
        if (seconds <= 0) effects.remove(id);
        else effects.put(id, new ActiveEffect(clock + Math.round(seconds * 1000), speed));
    }

    void placeDevice(int revision, int kind, float x, float y, float z, float seconds) throws IOException {
        String path = switch (kind) {
            case 1 -> "/mesh/prop/snare/snare.mesh";
            case 2 -> "/mesh/prop/energy/energy.mesh";
            default -> null;
        };
        if (path == null || placedSkills.containsKey(revision)) return;
        byte[] data = archives.read(path);
        if (data == null) return;
        var draws = new ArrayList<PreviewRenderer.Draw>();
        for (var part : PdeMesh.decode(data)) {
            if (part.colorMap() == null || part.blend() == 4) continue;
            var vertices = transform(part.vertices(), null, x, y, z);
            draws.add(new PreviewRenderer.Draw(part, vertices, textures.apply(part.colorMap()), false, null));
        }
        placedSkills.put(revision, new PlacedSkill(clock + Math.round(seconds * 1000), draws));
        refreshWorld();
    }

    private void refreshWorld() {
        var draws = new ArrayList<>(map);
        for (var device : placedSkills.values()) draws.addAll(device.draws());
        world = draws;
        image = null;
    }

    Shot pendingShot() {
        if (!fireHeld && !fireQueued) return null;
        Magazine magazine = magazines.get(weaponSlot);
        if (motion == null || motion.flying() || magazine == null || magazine.rounds == 0 || magazine.reloading()) {
            fireQueued = false;
            return null;
        }
        if (clock < nextShotAt || clock - equippedAt < avatar.battleEquipDuration()) return null;
        View position = motion.view();
        float pitch = (float) Math.atan2(-.53f - 2 * position.pitch(), 7.3f);
        return new Shot(weaponSlot, position.x(), position.y() + 1.18f, position.z(),
                position.yaw() + position.orbit(), pitch);
    }

    String weaponSound() { return fireStyle == null ? "" : fireStyle.sound(); }

    void fired(Shot shot) {
        fireQueued = false;
        // Let the PDE clip progress even if two shots land in consecutive rendered frames.
        if (attackAt < 0 || clock - attackAt >= attackDuration - recoilLead) attackAt = clock;
        nextShotAt = clock + shotInterval;
        motion.faceView();
        Magazine magazine = magazines.get(weaponSlot);
        // SC103 compact weapons (melee and shields) attack without a magazine.
        if (magazine.rounds > 0) magazine.rounds--;
        if (flashTexture != null || tracerTexture != null) {
            if (animate()) snapshotSource = actorSnapshot = null;
            float[] muzzle = avatar.battleMuzzle(muzzlePoint);
            float sin = (float) Math.sin(shot.yaw()), cos = (float) Math.cos(shot.yaw());
            float x = shot.x() + .26f * cos + .69f * sin;
            float y = shot.y() + .12f;
            float z = shot.z() + .26f * sin - .69f * cos;
            if (muzzle != null) {
                // Same local-to-world transform as the character's render pass.
                x = shot.x() - muzzle[0] * cos + muzzle[2] * sin;
                y = motion.view().y() + muzzle[1];
                z = shot.z() - muzzle[0] * sin - muzzle[2] * cos;
            }
            float range = Math.min(far, 55);
            float horizontal = (float) Math.cos(shot.pitch());
            float dx = sin * horizontal, dy = (float) Math.sin(shot.pitch()), dz = -cos * horizontal;
            // Keep a muzzle socket poking through nearby cover from spawning an effect past it.
            float cover = trace(shot.x(), shot.y(), shot.z(), x - shot.x(), y - shot.y(), z - shot.z());
            if (cover >= .98f) {
                float distance = range * trace(x, y, z, dx * range, dy * range, dz * range);
                shotEffects.add(new WeaponFire.Visual(clock, x, y, z, dx, dy, dz, distance, tracerTexture, flashTexture));
            }
        }
        view = null;
        lastGpuFrame = null;
    }

    boolean canReload() {
        Magazine magazine = magazines.get(weaponSlot);
        return motion != null && magazine != null && magazine.rounds >= 0 && magazine.rounds < magazine.capacity
                && !magazine.reloading() && equippedAt >= 0 && clock - equippedAt >= avatar.battleEquipDuration();
    }

    int weaponSlot() { return weaponSlot; }

    void startReload() {
        Magazine magazine = magazines.get(weaponSlot);
        magazine.reloadAt = clock;
        magazine.animationEnd = clock + avatar.battleActionDuration("stdreload");
        magazine.replyDeadline = Math.max(magazine.animationEnd, clock + reloadCooldown) + 5000;
        magazine.serverCooldown = reloadCooldown;
        fireQueued = false;
        attackAt = -1;
    }

    void confirmReload(int slot, int rounds, boolean waitForCooldown) {
        Magazine magazine = magazines.get(slot);
        if (magazine == null || !magazine.reloading()) return;
        magazine.confirmedRounds = rounds;
        magazine.refillReadyAt = waitForCooldown ? clock + magazine.serverCooldown : clock;
    }

    void weaponStatus(Map<Object, Object> update) {
        Magazine magazine = magazines.get(weaponSlot);
        if (magazine == null || magazine.rounds < 0) return;
        update.put("ammo", magazine.rounds);
        update.put("reloading", magazine.reloading());
    }

    void registerRemoteWeapon(String resource, AvatarPreview.Weapon weapon) {
        remoteWeapons.put(resource, weapon);
    }

    void syncRemotePlayers(List<PracticeRoomChannel.RemotePlayer> players) {
        if (remoteSnapshot == players) return;
        remoteSnapshot = players;
        var present = new HashSet<Integer>(players.size());
        for (var player : players) {
            present.add(player.uid());
            remoteActors.computeIfAbsent(player.uid(), uid -> new RemoteActor()).update(player);
        }
        var removed = remoteActors.entrySet().iterator();
        while (removed.hasNext()) {
            var entry = removed.next();
            if (!present.contains(entry.getKey())) {
                entry.getValue().model.close();
                removed.remove();
                view = null;
                lastGpuFrame = null;
            }
        }
    }

    private final class RemoteActor {
        final AvatarPreview model = AvatarPreview.forBattle(archives, textures, opaqueTextures);
        PracticeRoomChannel.RemotePlayer player;
        PracticeRoomChannel.RemotePose from;
        long updatedAt, animationAt;
        String animation = "";
        String appearance;
        AvatarPreview.Weapon weapon;
        BackDevice device;
        List<PreviewRenderer.Draw> draws = List.of(), snapshot;

        void update(PracticeRoomChannel.RemotePlayer next) {
            if (player == null || player.spawnRevision() != next.spawnRevision()) {
                from = next.pose();
                updatedAt = clock;
                animation = "";
            } else if (!player.pose().equals(next.pose())) {
                from = pose(clock);
                updatedAt = clock;
            }
            player = next;
        }

        PracticeRoomChannel.RemotePose pose(long now) {
            var goal = player.pose();
            float step = Math.max(0, Math.min(1, (now - updatedAt) / 90f));
            if (step == 1 || from.equals(goal)) return goal;
            double yawDelta = Math.IEEEremainder(goal.yaw() - from.yaw(), Math.PI * 2);
            return new PracticeRoomChannel.RemotePose(from.x() + (goal.x() - from.x()) * step,
                    from.y() + (goal.y() - from.y()) * step, from.z() + (goal.z() - from.z()) * step,
                    from.yaw() + (float) yawDelta * step);
        }

        ActorPass pass(float[] camera, boolean snapshotActor) {
            var pose = pose(clock);
            if (!PreviewRenderer.actorInView(camera, pose.x(), pose.y() + 1, pose.z())) return null;
            AvatarPreview.Weapon nextWeapon = remoteWeapons.get(player.weapon());
            if (!player.appearance().equals(appearance) || !java.util.Objects.equals(weapon, nextWeapon)
                    || !java.util.Objects.equals(device, player.device())) {
                appearance = player.appearance();
                weapon = nextWeapon;
                device = player.device();
                try {
                    draws = model.battleMesh(appearance, weapon, device == null ? "" : device.model(),
                            device == null ? "" : device.animation());
                    animation = "";
                } catch (IOException | IllegalArgumentException error) {
                    android.util.Log.w(ScriptUi.TAG, "Cannot load PDE avatar for player " + player.uid(), error);
                    draws = List.of();
                }
                snapshot = null;
            }
            if (draws.isEmpty()) return null;
            int move = player.buttons() & (BattleMotion.FORWARD | BattleMotion.BACK | BattleMotion.LEFT | BattleMotion.RIGHT);
            boolean grounded = (player.buttons() & BattleMotion.ON_GROUND) != 0;
            boolean rising = (player.buttons() & BattleMotion.JUMP) != 0;
            String action = player.flying() ? "fly" : grounded ? runAction(move) : rising ? "stdjumpup" : "stdjumpdown";
            if (!action.equals(animation)) {
                animation = action;
                animationAt = clock;
            }
            boolean changed = model.animateBackDevice(player.flying(), grounded, rising, clock);
            if (model.battlePose(action, clock - animationAt, player.flying() || grounded && move != 0) || changed) snapshot = null;
            if (snapshotActor && snapshot == null) snapshot = snapshotAnimatedVertices(draws);
            float[] transform = camera.clone();
            Matrix.translateM(transform, 0, pose.x(), pose.y(), pose.z());
            Matrix.rotateM(transform, 0, 180f - (float) Math.toDegrees(pose.yaw()), 0, 1, 0);
            return new ActorPass(player.uid(), snapshotActor ? snapshot : draws, transform);
        }
    }

    private boolean animate() {
        long equipLength = avatar.battleEquipDuration();
        long elapsed = equippedAt < 0 ? 0 : Math.max(0, clock - equippedAt);
        int move = motion.running();
        String next;
        String fly = motion.flightPose();
        boolean wingChanged = avatar.animateBackDevice(fly != null, motion.grounded(), motion.rising(), clock);
        if (fly != null) {
            if (!fly.equals(animation)) {
                animation = fly;
                animationAt = clock;
            }
            return avatar.battlePose(fly, clock - animationAt, fly.startsWith("fly")) || wingChanged;
        }
        if (equipLength > 0 && elapsed < equipLength) return avatar.battlePose("stdchange2", elapsed, false) || wingChanged;
        long shotElapsed = attackAt >= 0 && clock - attackAt < attackDuration - recoilLead ? clock - attackAt + recoilLead : -1;
        Magazine magazine = magazines.get(weaponSlot);
        long reloadElapsed = magazine != null && magazine.reloading() && clock < magazine.animationEnd
                ? clock - magazine.reloadAt : -1;
        String overlay = reloadElapsed >= 0 ? "stdreload" : shotElapsed >= 0 ? attackAction : null;
        long overlayElapsed = reloadElapsed >= 0 ? reloadElapsed : shotElapsed;
        if (overlay != null && move == 0 && motion.grounded()) return avatar.battlePose(overlay, overlayElapsed, false) || wingChanged;
        if (!motion.grounded()) next = motion.rising() ? "stdjumpup" : "stdjumpdown";
        else next = runAction(move);
        if (!next.equals(animation)) {
            animation = next;
            animationAt = clock;
        }
        return avatar.battlePose(animation, clock - animationAt, move != 0 && motion.grounded(), overlay, overlayElapsed) || wingChanged;
    }

    private static String runAction(int move) {
        return switch (move) {
            case BattleMotion.FORWARD -> "stdrunforward";
            case BattleMotion.FORWARD | BattleMotion.LEFT -> "stdrunforwardleft";
            case BattleMotion.FORWARD | BattleMotion.RIGHT -> "stdrunforwardright";
            case BattleMotion.BACK -> "stdrunback";
            case BattleMotion.BACK | BattleMotion.LEFT -> "stdrunbackleft";
            case BattleMotion.BACK | BattleMotion.RIGHT -> "stdrunbackright";
            case BattleMotion.LEFT -> "stdrunleft";
            case BattleMotion.RIGHT -> "stdrunright";
            default -> "stdidle";
        };
    }

    Bitmap render(float ratio) throws IOException {
        RenderFrame next = prepareFrame(ratio, false, null);
        if (next == null) return image;
        if (renderer == null || rendererWidth != next.width() || rendererHeight != next.height()) {
            if (renderer != null) renderer.close();
            renderer = new PreviewRenderer(next.width(), next.height());
            rendererWidth = next.width();
            rendererHeight = next.height();
        }
        image = renderer.drawBattle(next);
        return image;
    }

    private int rendererWidth, rendererHeight;

    RenderFrame renderOnGpu(float ratio) {
        return renderOnGpu(ratio, null);
    }

    RenderFrame renderOnGpu(float ratio, long[] timings) {
        RenderFrame frame = prepareFrame(ratio, true, timings);
        if (frame != null) lastGpuFrame = frame;
        return lastGpuFrame;
    }

    private RenderFrame prepareFrame(float ratio, boolean snapshotActor, long[] timings) {
        if (map.isEmpty() || motion == null) return null;
        View next = motion.view();
        float facing = motion.facing();
        long start = timings == null ? 0 : System.nanoTime();
        boolean poseChanged = animate();
        if (poseChanged) snapshotSource = actorSnapshot = null;
        if (timings != null) timings[0] = System.nanoTime() - start;
        boolean stealth = effects.containsKey(15);
        boolean cached = snapshotActor ? lastGpuFrame != null : image != null;
        if (remoteActors.isEmpty() && shotEffects.isEmpty() && !poseChanged && previousStealth == stealth && cached && next.equals(view) && facing == renderedFacing
                && Math.abs(aspect - ratio) < .001f) return null;
        int width = Math.max(1, Math.round(RENDER_LONG_EDGE * Math.min(1, ratio)));
        int height = Math.max(1, Math.round(RENDER_LONG_EDGE * Math.min(1, 1 / ratio)));
        aspect = ratio;
        float angle = next.yaw() + next.orbit();
        float forwardX = (float) Math.sin(angle), forwardZ = -(float) Math.cos(angle);
        float pitch = next.pitch();
        float[] projection = new float[16], camera = new float[16], combined = new float[16];
        Matrix.perspectiveM(projection, 0, 62, ratio, near, far);
        // Cocos and the compatibility Bitmap both sample the first row as the top row.
        projection[5] = -projection[5];
        float shoulderY = next.y() + 1.45f;
        float rightX = -forwardZ, rightZ = forwardX;
        float shoulder = weaponSlot == 0 ? 0 : CAMERA_SHOULDER;
        float dx = -forwardX * 3.5f + rightX * shoulder;
        float dy = .5f + pitch;
        float dz = -forwardZ * 3.5f + rightZ * shoulder;
        if (timings != null) start = System.nanoTime();
        float clearance = trace(next.x(), shoulderY, next.z(), dx, dy, dz);
        if (timings != null) timings[1] = System.nanoTime() - start;
        if (clearance < 1) clearance = Math.max(.03f, clearance - .08f);
        // Aim back toward the existing center line at combat distance. The shoulder offset
        // keeps the avatar's head from masking the muzzle and the near part of the tracer.
        float aimHeight = next.y() + 1.42f - pitch + (AIM_DISTANCE - 3.8f) * (-.53f - 2 * pitch) / 7.3f;
        float eyeX = next.x() + dx * clearance, eyeY = shoulderY + dy * clearance, eyeZ = next.z() + dz * clearance;
        Matrix.setLookAtM(camera, 0, eyeX, eyeY, eyeZ,
                next.x() + forwardX * AIM_DISTANCE, aimHeight, next.z() + forwardZ * AIM_DISTANCE, 0, 1, 0);
        Matrix.multiplyMM(combined, 0, projection, 0, camera, 0);
        // A wall can force the camera inside the avatar. Keep the map visible at that distance.
        List<PreviewRenderer.Draw> visibleActor = clearance * 3.5f >= .85f ? actor : List.of();
        float[] actorCamera = combined.clone();
        Matrix.translateM(actorCamera, 0, next.x(), next.y(), next.z());
        Matrix.rotateM(actorCamera, 0, 180f - (float) Math.toDegrees(facing), 0, 1, 0);
        previousStealth = stealth;
        view = next;
        renderedFacing = facing;
        if (timings != null) start = System.nanoTime();
        List<PreviewRenderer.Draw> frameActor = visibleActor;
        if (snapshotActor && !visibleActor.isEmpty()) {
            if (snapshotSource != visibleActor) {
                actorSnapshot = snapshotAnimatedVertices(visibleActor);
                snapshotSource = visibleActor;
            }
            frameActor = actorSnapshot;
        }
        if (timings != null) timings[2] = System.nanoTime() - start;
        var peerPasses = new ArrayList<ActorPass>(remoteActors.size());
        for (RemoteActor remote : remoteActors.values()) {
            ActorPass pass = remote.pass(combined, snapshotActor);
            if (pass != null) peerPasses.add(pass);
        }
        var effectsToDraw = new ArrayList<PreviewRenderer.Draw>(shotEffects.size() * 4);
        for (var shot : shotEffects) {
            shot.append(effectsToDraw, clock, eyeX, eyeY, eyeZ);
        }
        return new RenderFrame(mapRevision, width, height, world, frameActor,
                combined, actorCamera, sky, stealth ? .28f : 1f, List.copyOf(peerPasses), List.copyOf(effectsToDraw));
    }

    private static List<PreviewRenderer.Draw> snapshotAnimatedVertices(List<PreviewRenderer.Draw> actor) {
        if (actor.isEmpty()) return actor;
        var buffers = new java.util.IdentityHashMap<java.nio.FloatBuffer, java.nio.FloatBuffer>();
        var output = new java.util.ArrayList<PreviewRenderer.Draw>(actor.size());
        for (var part : actor) {
            if (part.vertices() == part.primitive().vertices()) {
                output.add(part);
            } else {
                var copy = buffers.computeIfAbsent(part.vertices(), source -> {
                    var buffer = java.nio.ByteBuffer.allocateDirect(source.limit() * Float.BYTES)
                            .order(java.nio.ByteOrder.nativeOrder()).asFloatBuffer();
                    var input = source.duplicate();
                    input.position(0);
                    buffer.put(input);
                    buffer.flip();
                    return buffer;
                });
                output.add(new PreviewRenderer.Draw(part.primitive(), copy, part.texture(), part.opaque(),
                        part.uv(), part.lightMap(), part.stamp()));
            }
        }
        return output;
    }

    private float traceMovement(float x, float y, float z, float dx, float dy, float dz) {
        if (collision.isEmpty()) return trace(x, y, z, dx, dy, dz);
        float closest = 1;
        for (PdeCollision mesh : collision) closest = mesh.trace(x, y, z, dx, dy, dz, closest);
        return closest;
    }

    private float trace(float x, float y, float z, float dx, float dy, float dz) {
        float closest = 1;
        for (CameraSurface surface : cameraSurfaces) closest = surface.trace(x, y, z, dx, dy, dz, closest);
        return closest;
    }

    /** Bounds hierarchy over the original opaque triangles used by the chase camera. */
    private static final class CameraSurface {
        private static final int TRIANGLE_STRIDE = 9;
        private static final int LEAF_TRIANGLES = 12;
        private final float[] triangles;
        private final int[] order;
        private final Node root;

        private record Node(float[] low, float[] high, int from, int to, Node left, Node right) {
            boolean intersects(float x, float y, float z, float dx, float dy, float dz, float closest) {
                return overlaps(0, x, x + dx * closest) && overlaps(1, y, y + dy * closest)
                        && overlaps(2, z, z + dz * closest);
            }

            private boolean overlaps(int axis, float start, float end) {
                return Math.min(start, end) <= high[axis] && Math.max(start, end) >= low[axis];
            }
        }

        CameraSurface(FloatBuffer vertices, ShortBuffer indices) {
            int count = indices.limit() / 3;
            triangles = new float[count * TRIANGLE_STRIDE];
            order = new int[count];
            for (int triangle = 0; triangle < count; triangle++) {
                int a = Short.toUnsignedInt(indices.get(triangle * 3)) * PdeMesh.FLOATS_PER_VERTEX;
                int b = Short.toUnsignedInt(indices.get(triangle * 3 + 1)) * PdeMesh.FLOATS_PER_VERTEX;
                int c = Short.toUnsignedInt(indices.get(triangle * 3 + 2)) * PdeMesh.FLOATS_PER_VERTEX;
                int offset = triangle * TRIANGLE_STRIDE;
                order[triangle] = offset;
                for (int axis = 0; axis < 3; axis++) {
                    float origin = vertices.get(a + axis);
                    triangles[offset + axis] = origin;
                    triangles[offset + 3 + axis] = vertices.get(b + axis) - origin;
                    triangles[offset + 6 + axis] = vertices.get(c + axis) - origin;
                }
            }
            root = build(0, count, 0);
        }

        private Node build(int from, int to, int depth) {
            float[] low = {Float.POSITIVE_INFINITY, Float.POSITIVE_INFINITY, Float.POSITIVE_INFINITY};
            float[] high = {Float.NEGATIVE_INFINITY, Float.NEGATIVE_INFINITY, Float.NEGATIVE_INFINITY};
            float[] centersLow = low.clone(), centersHigh = high.clone();
            for (int i = from; i < to; i++) {
                int offset = order[i];
                for (int axis = 0; axis < 3; axis++) {
                    float a = triangles[offset + axis];
                    float b = a + triangles[offset + axis + 3], c = a + triangles[offset + axis + 6];
                    low[axis] = Math.min(low[axis], Math.min(a, Math.min(b, c)));
                    high[axis] = Math.max(high[axis], Math.max(a, Math.max(b, c)));
                    float center = centroid(offset, axis);
                    centersLow[axis] = Math.min(centersLow[axis], center);
                    centersHigh[axis] = Math.max(centersHigh[axis], center);
                }
            }
            for (int axis = 0; axis < 3; axis++) {
                // Edges are stored relative to the first vertex. Round the reconstructed bounds outwards.
                low[axis] -= Math.max(.0001f, Math.ulp(low[axis]) * 4);
                high[axis] += Math.max(.0001f, Math.ulp(high[axis]) * 4);
            }
            if (to - from > LEAF_TRIANGLES && depth < 24) {
                int axis = 0;
                for (int candidate = 1; candidate < 3; candidate++) {
                    if (centersHigh[candidate] - centersLow[candidate] > centersHigh[axis] - centersLow[axis]) axis = candidate;
                }
                float split = (centersLow[axis] + centersHigh[axis]) * .5f;
                int middle = from;
                for (int i = from; i < to; i++) {
                    int offset = order[i];
                    if (centroid(offset, axis) >= split) continue;
                    order[i] = order[middle];
                    order[middle++] = offset;
                }
                if (middle > from && middle < to) {
                    return new Node(low, high, from, to, build(from, middle, depth + 1), build(middle, to, depth + 1));
                }
            }
            return new Node(low, high, from, to, null, null);
        }

        private float centroid(int offset, int axis) {
            return triangles[offset + axis] + (triangles[offset + axis + 3] + triangles[offset + axis + 6]) / 3f;
        }

        float trace(float x, float y, float z, float dx, float dy, float dz, float closest) {
            return trace(root, x, y, z, dx, dy, dz, closest);
        }

        private float trace(Node node, float x, float y, float z, float dx, float dy, float dz, float closest) {
            if (!node.intersects(x, y, z, dx, dy, dz, closest)) return closest;
            if (node.left() != null) {
                closest = trace(node.left(), x, y, z, dx, dy, dz, closest);
                return trace(node.right(), x, y, z, dx, dy, dz, closest);
            }
            for (int i = node.from(); i < node.to(); i++) {
                int offset = order[i];
                float ax = triangles[offset], ay = triangles[offset + 1], az = triangles[offset + 2];
                float ux = triangles[offset + 3], uy = triangles[offset + 4], uz = triangles[offset + 5];
                float vx = triangles[offset + 6], vy = triangles[offset + 7], vz = triangles[offset + 8];
                float px = dy * vz - dz * vy, py = dz * vx - dx * vz, pz = dx * vy - dy * vx;
                float determinant = ux * px + uy * py + uz * pz;
                if (Math.abs(determinant) < .00001f) continue;
                float tx = x - ax, ty = y - ay, tz = z - az;
                float u = (tx * px + ty * py + tz * pz) / determinant;
                if (u < 0 || u > 1) continue;
                float qx = ty * uz - tz * uy, qy = tz * ux - tx * uz, qz = tx * uy - ty * ux;
                float v = (dx * qx + dy * qy + dz * qz) / determinant;
                if (v < 0 || u + v > 1) continue;
                float hit = (vx * qx + vy * qy + vz * qz) / determinant;
                if (hit > .0001f && hit < closest) closest = hit;
            }
            return closest;
        }
    }

    static float number(String value) throws IOException {
        try {
            float result = Float.parseFloat(value);
            if (Float.isFinite(result)) return result;
        } catch (NumberFormatException ignored) { }
        throw new IOException("无效的 PDE 场景坐标");
    }

    private static float[] rotation(float x, float y, float z, float w) {
        float length = x * x + y * y + z * z + w * w;
        if (length < .00001f || (x == 0 && y == 0 && z == 0)) return null;
        float f = 2 / length;
        return new float[]{1 - f * (y*y + z*z), f * (x*y - z*w), f * (x*z + y*w),
                f * (x*y + z*w), 1 - f * (x*x + z*z), f * (y*z - x*w),
                f * (x*z - y*w), f * (y*z + x*w), 1 - f * (x*x + y*y)};
    }

    private static FloatBuffer transform(FloatBuffer src, float[] basis, float x, float y, float z) {
        FloatBuffer result = ByteBuffer.allocateDirect(src.limit() * Float.BYTES)
                .order(ByteOrder.nativeOrder()).asFloatBuffer();
        for (int i = 0; i < src.limit(); i += PdeMesh.FLOATS_PER_VERTEX) {
            putVector(result, basis, src.get(i), src.get(i+1), src.get(i+2), x, y, z);
            putVector(result, basis, src.get(i+3), src.get(i+4), src.get(i+5), 0, 0, 0);
            result.put(src.get(i+6)).put(src.get(i+7));
        }
        result.flip();
        return result;
    }

    private static void putVector(FloatBuffer dst, float[] m, float x, float y, float z, float dx, float dy, float dz) {
        if (m == null) dst.put(x + dx).put(y + dy).put(z + dz);
        else dst.put(m[0]*x + m[1]*y + m[2]*z + dx).put(m[3]*x + m[4]*y + m[5]*z + dy)
                .put(m[6]*x + m[7]*y + m[8]*z + dz);
    }

    void clear() {
        lastGpuFrame = null;
        remoteActors.values().forEach(remote -> remote.model.close());
        remoteActors.clear();
        remoteSnapshot = null;
        snapshotSource = actorSnapshot = null;
        mapRevision++;
        if (renderer != null) renderer.close();
        renderer = null;
        map = world = actor = List.of();
        effects.clear();
        placedSkills.clear();
        shotEffects.clear();
        fireStyle = null;
        tracerTexture = flashTexture = null;
        previousStealth = false;
        motion = null;
        magazines.clear();
        weaponSlot = 0;
        configureDevice("", "", null);
        wingLoaded = false;
        collision = List.of();
        cameraSurfaces = List.of();
        image = null;
        view = null;
    }

    @Override public void close() {
        clear();
        avatar.close();
    }
}
