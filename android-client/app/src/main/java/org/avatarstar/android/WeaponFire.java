package org.avatarstar.android;

import android.graphics.Bitmap;

import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.ShortBuffer;
import java.util.List;
import java.util.function.Function;

/** Uses the original weapon bank and PDE effect textures for Android shot feedback. */
final class WeaponFire {
    private static final String VFX = "/vfx/textures/";
    // Use the renderer's alpha-preserving textured pass for the effect sprites.
    private static final float[] UV = {1, 0, 0, 0, 1, 0};
    private static final ShortBuffer QUAD = ByteBuffer.allocateDirect(12).order(ByteOrder.nativeOrder()).asShortBuffer();
    static { QUAD.put(new short[]{0, 1, 2, 2, 1, 3}).rewind(); }

    record Style(String sound, String tracer, String flash) {}

    static Style style(int subtype, String soundGroup) {
        String sound = switch (soundGroup) {
            case "smg" -> "smg_fire_mono_4";
            case "machinegun", "minigun" -> "machine_fire_mono";
            case "sniperrifle", "sniper" -> "sniper_fire";
            case "pistol" -> "pistol_2";
            case "shotgun" -> "shotgun_fire_mono";
            case "knives" -> "knife_2";
            case "shield" -> "shield_fire_pt1";
            default -> switch (subtype) {
                case 2 -> "sniper_fire";
                case 3 -> "machine_fire_mono";
                case 4 -> "shotgun_fire_mono";
                case 5 -> "pistol_2";
                case 6 -> "knife_2";
                case 10 -> "grenade_2";
                case 11 -> "rocket_2";
                case 12 -> "bow_fire_b";
                case 13 -> "shield_fire_pt1";
                case 14 -> "sb-at_grenlauncher-fire";
                case 15 -> "sb-at_sprayer-fire_sq1";
                case 16 -> "sb-at_crossbow-fire";
                default -> "smg_fire_mono_4";
            };
        };
        return switch (sound) {
            case "knife_2", "shield_fire_pt1", "grenade_2", "sb-at_sprayer-fire_sq1" -> new Style(sound, "", "");
            case "pistol_2" -> new Style(sound, "vfx_bullet_pistol", "vfx_muzzle_tile_02");
            case "shotgun_fire_mono" -> new Style(sound, "vfx_bullet_anim_02", "vfx_muzzle_flash_shotgun_01");
            case "sniper_fire" -> new Style(sound, "vfx_bullet_sniperrifle", "vfx_muzzle_tile_03");
            case "machine_fire_mono" -> new Style(sound, "vfx_bullet_machinegun", "vfx_muzzle_machine_gun");
            case "bow_fire_b", "sb-at_crossbow-fire" -> new Style(sound, "vfx_arrows", "");
            case "rocket_2", "sb-at_grenlauncher-fire" -> new Style(sound, "vfx_grenade_trail", "vfx_muzzle_tile_03");
            default -> new Style(sound, "vfx_bullet_smg", "vfx_muzzle_flash_ak47_side");
        };
    }

    record Visual(long time, float x, float y, float z, float dx, float dy, float dz,
                  float distance, Bitmap tracer, Bitmap flash) {
        private static final int DURATION = 145;

        boolean expired(long now) { return now - time >= DURATION; }

        void append(List<PreviewRenderer.Draw> output, long now, float eyeX, float eyeY, float eyeZ) {
            float elapsed = Math.max(0, now - time);
            float vx = eyeX - x, vy = eyeY - y, vz = eyeZ - z;
            float rightLength = (float) Math.hypot(vx, vz);
            if (flash != null && elapsed < 72 && distance > .03f && rightLength > .001f) {
                float rx = vz / rightLength, rz = -vx / rightLength;
                float viewLength = (float) Math.hypot(rightLength, vy);
                float ux = -vx / viewLength * vy / rightLength;
                float uy = rightLength / viewLength;
                float uz = -vz / viewLength * vy / rightLength;
                float at = Math.min(.18f, distance * .5f);
                float cx = x + dx * at, cy = y + dy * at, cz = z + dz * at;
                float size = .22f;
                strip(output, flash, cx - ux * size, cy - uy * size, cz - uz * size,
                        cx + ux * size, cy + uy * size, cz + uz * size, rx * size, 0, rz * size);
            }
            if (tracer != null && distance > .15f) {
                float tip = Math.min(distance, 2.9f + elapsed * .085f);
                float tail = Math.max(.06f, tip - 2.5f);
                float hx = dy * vz - dz * vy;
                float hy = dz * vx - dx * vz;
                float hz = dx * vy - dy * vx;
                float width = (float) Math.sqrt(hx * hx + hy * hy + hz * hz);
                if (width > .001f) {
                    float scale = .085f / width;
                    strip(output, tracer, x + dx * tail, y + dy * tail, z + dz * tail,
                            x + dx * tip, y + dy * tip, z + dz * tip, hx * scale, hy * scale, hz * scale);
                }
            }
        }
    }

    static Bitmap texture(Function<String, Bitmap> loader, String name) {
        return name.isEmpty() ? null : loader.apply(VFX + name + ".dds");
    }

    private static void strip(List<PreviewRenderer.Draw> output, Bitmap texture,
                              float ax, float ay, float az, float bx, float by, float bz,
                              float hx, float hy, float hz) {
        var buffer = ByteBuffer.allocateDirect(4 * PdeMesh.FLOATS_PER_VERTEX * Float.BYTES)
                .order(ByteOrder.nativeOrder()).asFloatBuffer();
        buffer.put(new float[]{ax-hx, ay-hy, az-hz, 0, 1, 0, 0, 0, ax+hx, ay+hy, az+hz, 0, 1, 0, 0, 1,
                bx-hx, by-hy, bz-hz, 0, 1, 0, 1, 0, bx+hx, by+hy, bz+hz, 0, 1, 0, 1, 1}).rewind();
        var primitive = new PdeMesh.Primitive(buffer, QUAD, null, null, null, null, null, 0);
        output.add(new PreviewRenderer.Draw(primitive, texture, false, UV));
    }

    private WeaponFire() {}
}
