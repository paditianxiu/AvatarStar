package org.avatarstar.android;

/** Client movement driven by WASD and Space, in the same world space as the PDE meshes. */
final class BattleMotion {
    static final int FORWARD = 0x10, BACK = 0x20, LEFT = 0x40, RIGHT = 0x80;
    static final int JUMP = 0x01, FIRE = 0x100;
    static final int ON_GROUND = 0x02;
    private static final int DIRECTION = FORWARD | BACK | LEFT | RIGHT;
    private static final float SPEED = 5f, GRAVITY = 20f, JUMP_SPEED = 6.6f;
    private static final float STEP_UP = .28f, RADIUS = .23f;
    private static final int HOLD_TO_FLY_MS = 220, DOUBLE_JUMP_MS = 750;

    interface Trace {
        float fraction(float x, float y, float z, float dx, float dy, float dz);
    }

    record Sample(int duration, int buttons, float x, float y, float z, float yaw, float pitch, boolean backDevice) {}

    record FlightPhase(float vx, float vy, float ax, float ay, float extraX, float extraY, float duration) {
        boolean moves() {
            return duration > 0 && (vx != 0 || vy != 0 || ax != 0 || ay != 0 || extraX != 0 || extraY != 0);
        }

        static FlightPhase from(float[] values, int offset) {
            return new FlightPhase(values[offset], values[offset + 1], values[offset + 2], values[offset + 3],
                    values[offset + 4], values[offset + 5], Math.max(0, Math.min(60, values[offset + 6])));
        }
    }

    record FlightProfile(FlightPhase rise, FlightPhase fly, int animation, boolean takeoff) {
        static FlightProfile from(float[] values) {
            for (float value : values) if (!Float.isFinite(value)) return null;
            FlightPhase rise = FlightPhase.from(values, 0), fly = FlightPhase.from(values, 7);
            if (!rise.moves() && !fly.moves()) return null;
            return new FlightProfile(rise, fly, Math.max(0, Math.min(3, Math.round(values[15]))), values[16] != 0);
        }
    }

    private final Trace trace;
    private final BattleScene.View spawn;
    private final float spawnGround;
    private int runButtons;
    private float x, y, z, orbit, pitch, facing, fallSpeed;
    private int buttons, lastSentButtons = ON_GROUND;
    private long lastTick = -1, lastSent = -1, lastJumpPress = -1;
    private int jumpPresses, jumpHeldMillis;
    private boolean doubleJumpPending, grounded = true;
    private FlightProfile flight;
    private boolean flying, lastSentFlying, flightSpent;
    private float flightTime;

    void configureFlight(FlightProfile profile) {
        if (!java.util.Objects.equals(flight, profile)) {
            if (flying) stopFlight();
            flight = profile;
        }
    }

    boolean toggleFlight() {
        if (flying) {
            stopFlight();
            return true;
        }
        return startFlight();
    }

    private boolean startFlight() {
        if (flight == null || flightSpent) return false;
        flying = flightSpent = true;
        grounded = false;
        jumpPresses = 0;
        flightTime = 0;
        lastJumpPress = -1;
        doubleJumpPending = false;
        return true;
    }

    boolean flying() { return flying; }
    String flightPose() {
        if (!flying) return null;
        if (flightTime < flight.rise.duration) return flight.takeoff ? "takeoff" : "stdjumpup";
        return switch (flight.animation) {
            case 1 -> "fly01";
            case 2 -> "fly02";
            case 3 -> "fly03";
            default -> "fly";
        };
    }

    private void stopFlight() {
        flying = false;
        fallSpeed = Math.min(0, fallSpeed);
    }

    private void fly(float step, int forward, int side) {
        float riseEnd = flight.rise.duration;
        boolean rising = flightTime < riseEnd;
        FlightPhase phase = rising ? flight.rise : flight.fly;
        float time = rising ? flightTime : flightTime - riseEnd;
        if (time >= phase.duration) {
            stopFlight();
            fall(step);
            return;
        }
        faceView();
        float vx = Math.max(-32f, Math.min(32f, phase.vx + (phase.ax + phase.extraX) * time));
        float vy = Math.max(-30f, Math.min(30f, phase.vy + (phase.ay + phase.extraY) * time));
        float sin = (float) Math.sin(facing), cos = (float) Math.cos(facing);
        float advance = forward < 0 ? 0 : vx;
        float strafe = side * Math.min(6f, Math.abs(vx));
        walk((advance * sin + strafe * cos) * step, (-advance * cos + strafe * sin) * step);
        float next = y + vy * step;
        fallSpeed = vy;
        if (vy > 0) {
            float rise = next - y;
            float clearance = trace.fraction(x, y + 1.25f, z, 0, rise, 0);
            // Keep the device running near an overhang, but leave the player's head below it.
            y += clearance < 1 ? Math.max(0, rise * clearance - .01f) : rise;
        } else {
            float ground = floor(x, y + .05f, z, y - next + .06f);
            if (Float.isFinite(ground)) {
                y = ground;
                grounded = true;
                stopFlight();
                return;
            }
            y = next;
        }
        flightTime += step;
        // Takeoff-only devices have no sustained flight velocity.
        if (flight.takeoff && flightTime >= riseEnd && flight.fly.vx == 0 && flight.fly.vy == 0) stopFlight();
    }

    BattleMotion(BattleScene.View spawn, Trace trace) {
        this.spawn = spawn;
        this.trace = trace;
        x = spawn.x(); y = spawn.y(); z = spawn.z();
        look(spawn.orbit(), spawn.pitch());
        facing = spawn.yaw();
        float ground = floor(x, y + .45f, z, 4f);
        grounded = Float.isFinite(ground);
        if (grounded) y = ground;
        spawnGround = y;
    }

    void input(int next, long eventTime) {
        next &= DIRECTION | JUMP;
        if ((next & JUMP) != 0 && (buttons & JUMP) == 0) {
            // Keep both press edges when a double tap arrives between movement ticks.
            jumpPresses = Math.min(2, jumpPresses + 1);
            jumpHeldMillis = 0;
            // A short jump can already have landed by the time the second tap is processed.
            if (!flightSpent) {
                if (lastJumpPress >= 0 && eventTime >= lastJumpPress && eventTime - lastJumpPress <= DOUBLE_JUMP_MS) {
                    doubleJumpPending = true;
                }
                lastJumpPress = eventTime;
            }
        }
        buttons = next;
    }

    void release() {
        buttons = 0;
        jumpPresses = jumpHeldMillis = 0;
        lastJumpPress = -1;
        doubleJumpPending = false;
        if (flying) stopFlight();
    }

    void look(float orbit, float pitch) {
        this.orbit = orbit;
        this.pitch = pitch;
    }

    BattleScene.View view() { return new BattleScene.View(x, y, z, spawn.yaw(), orbit, pitch); }
    float facing() { return facing; }
    void faceView() { facing = spawn.yaw() + orbit; }
    boolean grounded() { return grounded; }
    boolean rising() { return fallSpeed > 0; }
    int running() { return runButtons; }

    Sample advance(long now, boolean sprint, float speedBonus) {
        long elapsed = lastTick < 0 ? 42 : Math.max(0, Math.min(100, now - lastTick));
        lastTick = now;
        if (elapsed == 0) return null;
        int presses = jumpPresses;
        jumpPresses = 0;
        boolean heldToFly = false;
        if ((buttons & JUMP) != 0 && jumpHeldMillis < HOLD_TO_FLY_MS) {
            jumpHeldMillis += (int) elapsed;
            heldToFly = jumpHeldMillis >= HOLD_TO_FLY_MS;
        }
        boolean jumping = presses > 0 && grounded;
        if (jumping) {
            grounded = false;
            fallSpeed = JUMP_SPEED;
            presses--;
        }
        if (!grounded && (presses > 0 || heldToFly || doubleJumpPending)) startFlight();
        doubleJumpPending = false;

        int forward = bit(FORWARD) - bit(BACK), side = bit(RIGHT) - bit(LEFT);
        if (sprint && !flying) {
            forward = 1;
            side = 0;
        }
        int directions = (forward > 0 ? FORWARD : forward < 0 ? BACK : 0)
                | (side > 0 ? RIGHT : side < 0 ? LEFT : 0);
        float oldX = x, oldY = y, oldZ = z;
        if (directions != 0 || !grounded || flying) {
            if (directions != 0) faceView();
            float sin = (float) Math.sin(facing), cos = (float) Math.cos(facing);
            float speed = SPEED + (sprint ? Math.max(SPEED, speedBonus) : speedBonus);
            if (forward != 0 && side != 0) speed *= .70710678f;
            float vx = (forward * sin + side * cos) * speed;
            float vz = (-forward * cos + side * sin) * speed;
            for (long remaining = elapsed; remaining > 0; remaining -= 20) {
                float step = Math.min(remaining, 20) * .001f;
                if (flying) fly(step, forward, side);
                else {
                    walk(vx * step, vz * step);
                    fall(step);
                }
            }
            if (y < spawn.y() - 30) {
                x = spawn.x(); y = spawnGround; z = spawn.z();
                fallSpeed = 0;
                stopFlight();
                grounded = true;
            }
        }
        if (grounded) flightSpent = false;
        runButtons = oldX != x || oldZ != z ? directions : 0;
        int wireButtons = directions | (jumping ? JUMP : 0) | (grounded ? ON_GROUND : 0);
        if (x == oldX && y == oldY && z == oldZ && wireButtons == lastSentButtons && flying == lastSentFlying) return null;
        int duration = (int) Math.max(1, Math.min(255, Math.round(
                (lastSent < 0 ? elapsed : now - lastSent) * .255f)));
        lastSent = now;
        lastSentButtons = wireButtons;
        lastSentFlying = flying;
        return new Sample(duration, wireButtons, x, y, z, facing, pitch, flying);
    }

    private int bit(int key) { return (buttons & key) != 0 ? 1 : 0; }

    private void walk(float dx, float dz) {
        if (dx == 0 && dz == 0) return;
        if (clear(dx, dz)) {
            x += dx;
            z += dz;
        } else {
            if (dx != 0 && clear(dx, 0)) x += dx;
            if (dz != 0 && clear(0, dz)) z += dz;
        }
    }

    private boolean clear(float dx, float dz) {
        float length = (float) Math.hypot(dx, dz);
        float scale = (length + RADIUS) / length;
        return trace.fraction(x, y + .32f, z, dx * scale, 0, dz * scale) >= 1
                && trace.fraction(x, y + 1f, z, dx * scale, 0, dz * scale) >= 1;
    }

    private float floor(float x, float top, float z, float depth) {
        float hit = trace.fraction(x, top, z, 0, -depth, 0);
        return hit < 1 ? top - depth * hit : Float.NaN;
    }

    private void fall(float step) {
        float next = y;
        if (!grounded) {
            next += (fallSpeed - .5f * GRAVITY * step) * step;
            fallSpeed -= GRAVITY * step;
            if (next > y && trace.fraction(x, y + 1.25f, z, 0, next - y, 0) < 1) {
                next = y;
                fallSpeed = 0;
            }
        }
        if (grounded || fallSpeed <= 0) {
            float top = y + (grounded ? STEP_UP : .03f);
            float bottom = next - (grounded ? .28f : .01f);
            float ground = floor(x, top, z, top - bottom);
            if (Float.isFinite(ground) && ground >= bottom && ground <= top) {
                y = ground;
                fallSpeed = 0;
                grounded = true;
                return;
            }
        }
        y = next;
        grounded = false;
    }
}
