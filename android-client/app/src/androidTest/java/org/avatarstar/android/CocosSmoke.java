package org.avatarstar.android;

import android.app.Instrumentation;
import android.graphics.Bitmap;
import android.view.View;

import java.nio.ByteBuffer;
import java.util.HashSet;
import java.util.IdentityHashMap;

import static android.opengl.EGL14.*;
import static android.opengl.GLES20.*;

/** Device GLES test for the real compositor, independent of window focus and lock screen. */
final class CocosSmoke {
    private static final int WIDTH = 240;
    private static final int HEIGHT = 144;

    static void verify(Instrumentation instrumentation, ScriptUi.Scene login, ScriptUi.Scene battle,
                       BattleScene.RenderFrame world) throws Exception {
        if (world == null || world.world().isEmpty() || world.actor().isEmpty()) {
            throw new AssertionError("PDE world and actor geometry missing from the direct frame");
        }
        var display = eglGetDisplay(EGL_DEFAULT_DISPLAY);
        var previousContext = eglGetCurrentContext();
        var previousDraw = eglGetCurrentSurface(EGL_DRAW);
        var previousRead = eglGetCurrentSurface(EGL_READ);
        var context = EGL_NO_CONTEXT;
        var surface = EGL_NO_SURFACE;
        var config = new android.opengl.EGLConfig[1];
        int[] count = {0};
        int[] configAttributes = {EGL_SURFACE_TYPE, EGL_PBUFFER_BIT, EGL_RENDERABLE_TYPE, EGL_OPENGL_ES2_BIT,
                EGL_RED_SIZE, 8, EGL_GREEN_SIZE, 8, EGL_BLUE_SIZE, 8, EGL_DEPTH_SIZE, 16, EGL_NONE};
        require(eglInitialize(display, null, 0, null, 0), "EGL initialization");
        try {
            require(eglChooseConfig(display, configAttributes, 0, config, 0, 1, count, 0) && count[0] > 0,
                    "EGL pbuffer config");
            context = eglCreateContext(display, config[0], EGL_NO_CONTEXT, new int[]{EGL_CONTEXT_CLIENT_VERSION, 2, EGL_NONE}, 0);
            surface = eglCreatePbufferSurface(display, config[0], new int[]{EGL_WIDTH, WIDTH, EGL_HEIGHT, HEIGHT, EGL_NONE}, 0);
            require(eglMakeCurrent(display, surface, surface, context), "activate EGL pbuffer");
            CocosSurface.nativeResize(WIDTH, HEIGHT, true);
            var ids = new IdentityHashMap<Bitmap, Long>();
            var frame = record(instrumentation, login, ids);
            present(frame);
            require(colors() > 150, "Cocos displays the PDE login UI");

            var directBattle = new ScriptUi.Scene(battle.widgets(), battle.width(), battle.height(), null,
                    battle.preview(), battle.otherPreview(), battle.rankPreview(), battle.headPreview(), battle.workshopRoom(),
                    battle.phase(), battle.timers(), battle.battleKeys(), world);
            frame = record(instrumentation, directBattle, ids);
            require(frame.world() == world, "world was submitted behind the PDE HUD");
            present(frame);
            int withoutWorld = colors();
            require(CocosSurface.nativeBeginWorld(world.width(), world.height()), "bind the Cocos world texture as a framebuffer");
            var renderer = PreviewRenderer.forCurrentContext(world.width(), world.height());
            try {
                renderer.drawBattleOnGpu(world);
                if (!world.peers().isEmpty()) {
                    var noPeers = new BattleScene.RenderFrame(world.mapRevision(), world.width(), world.height(),
                            world.world(), world.actor(), world.camera(), world.actorCamera(), world.sky(), world.actorOpacity(),
                            java.util.List.of(), world.shotEffects());
                    var pixels = ByteBuffer.allocateDirect(world.width() * world.height() * 4);
                    glReadPixels(0, 0, world.width(), world.height(), GL_RGBA, GL_UNSIGNED_BYTE, pixels);
                    int withPeers = pixels.hashCode();
                    renderer.drawBattleOnGpu(noPeers);
                    glReadPixels(0, 0, world.width(), world.height(), GL_RGBA, GL_UNSIGNED_BYTE, pixels);
                    require(withPeers != pixels.hashCode(), "Cocos draws visible pixels for the remote player");
                    renderer.drawBattleOnGpu(world);
                }
                if (!world.shotEffects().isEmpty()) {
                    var noShots = withEffects(world, java.util.List.of());
                    var pixels = ByteBuffer.allocateDirect(world.width() * world.height() * 4);
                    renderer.drawBattleOnGpu(noShots);
                    glReadPixels(0, 0, world.width(), world.height(), GL_RGBA, GL_UNSIGNED_BYTE, pixels);
                    int clean = pixels.hashCode();
                    for (int i = 0; i < world.shotEffects().size(); i++) {
                        var effect = world.shotEffects().get(i);
                        renderer.drawBattleOnGpu(withEffects(world, java.util.List.of(effect)));
                        glReadPixels(0, 0, world.width(), world.height(), GL_RGBA, GL_UNSIGNED_BYTE, pixels);
                        require(clean != pixels.hashCode(), "Cocos draws visible pixels for gunshot effect index " + i);
                    }
                    renderer.drawBattleOnGpu(world);
                }
                require(glGetError() == GL_NO_ERROR, "draw PDE meshes in the Cocos context");
            } finally {
                CocosSurface.nativeEndWorld();
                renderer.releaseCurrentContextResources();
            }
            present(frame);
            require(colors() > withoutWorld + 75, "Cocos displays the PDE world behind its HUD");
        } finally {
            eglMakeCurrent(display, previousDraw, previousRead, previousContext);
            if (surface != EGL_NO_SURFACE) eglDestroySurface(display, surface);
            if (context != EGL_NO_CONTEXT) eglDestroyContext(display, context);
            eglTerminate(display);
        }
    }

    private static BattleScene.RenderFrame withEffects(BattleScene.RenderFrame world, java.util.List<PreviewRenderer.Draw> effects) {
        return new BattleScene.RenderFrame(world.mapRevision(), world.width(), world.height(), world.world(), world.actor(),
                world.camera(), world.actorCamera(), world.sky(), world.actorOpacity(), world.peers(), effects);
    }

    static String benchmark(Instrumentation instrumentation, ScriptUi.Scene hud, BattleScene battle, long clock) throws Exception {
        float aspect = 16f / 9;
        var world = battle.renderOnGpu(aspect);
        var display = eglGetDisplay(EGL_DEFAULT_DISPLAY);
        var previousContext = eglGetCurrentContext();
        var previousDraw = eglGetCurrentSurface(EGL_DRAW);
        var previousRead = eglGetCurrentSurface(EGL_READ);
        var context = EGL_NO_CONTEXT;
        var surface = EGL_NO_SURFACE;
        var config = new android.opengl.EGLConfig[1];
        int[] count = {0};
        int[] options = {EGL_SURFACE_TYPE, EGL_PBUFFER_BIT, EGL_RENDERABLE_TYPE, EGL_OPENGL_ES2_BIT,
                EGL_RED_SIZE, 8, EGL_GREEN_SIZE, 8, EGL_BLUE_SIZE, 8, EGL_DEPTH_SIZE, 16, EGL_NONE};
        require(eglInitialize(display, null, 0, null, 0), "benchmark EGL initialization");
        try {
            require(eglChooseConfig(display, options, 0, config, 0, 1, count, 0) && count[0] > 0, "benchmark EGL config");
            context = eglCreateContext(display, config[0], EGL_NO_CONTEXT, new int[]{EGL_CONTEXT_CLIENT_VERSION, 2, EGL_NONE}, 0);
            surface = eglCreatePbufferSurface(display, config[0],
                    new int[]{EGL_WIDTH, world.width(), EGL_HEIGHT, world.height(), EGL_NONE}, 0);
            require(eglMakeCurrent(display, surface, surface, context), "activate benchmark EGL pbuffer");
            CocosSurface.nativeResize(world.width(), world.height(), true);
            var directHud = new ScriptUi.Scene(hud.widgets(), hud.width(), hud.height(), null,
                    hud.preview(), hud.otherPreview(), hud.rankPreview(), hud.headPreview(), hud.workshopRoom(),
                    hud.phase(), hud.timers(), hud.battleKeys(), world);
            var hudFrame = record(instrumentation, directHud, new IdentityHashMap<>());
            var renderer = PreviewRenderer.forCurrentContext(world.width(), world.height());
            try {
                final int warmup = 36, samples = 120;
                long[][] data = new long[9][samples];
                int[] fingerprints = new int[4];
                var pixels = ByteBuffer.allocateDirect(world.width() * world.height() * 4);
                int actorDraws = 0, actorTriangles = 0;
                long initialDraw = 0, firstOrbitPeak = 0;
                PreviewRenderer.Draw animatedPart = null;
                float firstX = 0;
                boolean checkedPoseSnapshot = false;
                for (int i = 0; i < warmup + samples; i++) {
                    long start = System.nanoTime();
                    battle.look((float) (i * Math.PI / 45), (float) Math.sin(i * .1) * .21f);
                    battle.advance(clock + (i + 1) * 33L);
                    long moved = System.nanoTime();
                    long[] parts = new long[3];
                    world = battle.renderOnGpu(aspect, parts);
                    long prepared = System.nanoTime();
                    require(CocosSurface.nativeBeginWorld(world.width(), world.height()), "benchmark world target");
                    renderer.drawBattleOnGpu(world);
                    CocosSurface.nativeEndWorld();
                    long submitted = System.nanoTime();
                    glFinish();
                    long worldDone = System.nanoTime();
                    present(hudFrame);
                    glFinish();
                    long done = System.nanoTime();
                    if (i == 0) initialDraw = done - start;
                    else if (i <= 90) firstOrbitPeak = Math.max(firstOrbitPeak, done - start);
                    if (i < warmup) continue;
                    int sample = i - warmup;
                    data[0][sample] = moved - start;
                    data[1][sample] = parts[0];
                    data[2][sample] = parts[1];
                    data[3][sample] = parts[2];
                    data[4][sample] = prepared - start;
                    data[5][sample] = submitted - prepared;
                    data[6][sample] = worldDone - prepared;
                    data[7][sample] = done - worldDone;
                    data[8][sample] = done - start;
                    if (sample % 30 == 0) {
                        pixels.clear();
                        require(CocosSurface.nativeBeginWorld(world.width(), world.height()), "read benchmark world target");
                        glReadPixels(0, 0, world.width(), world.height(), GL_RGBA, GL_UNSIGNED_BYTE, pixels);
                        CocosSurface.nativeEndWorld();
                        fingerprints[sample / 30] = pixels.hashCode();
                    }
                    if (!world.actor().isEmpty()) {
                        actorDraws = world.actor().size();
                        actorTriangles = world.actor().stream().mapToInt(part -> part.primitive().indices().limit() / 3).sum();
                        if (animatedPart == null) {
                            animatedPart = world.actor().stream().filter(part -> part.vertices() != part.primitive().vertices())
                                    .findFirst().orElseThrow();
                            firstX = animatedPart.vertices().get(0);
                        } else if (sample >= 10) {
                            require(animatedPart.vertices().get(0) == firstX, "published animated vertices remain immutable");
                            checkedPoseSnapshot = true;
                        }
                    }
                }
                require(java.util.Arrays.stream(fingerprints).distinct().count() > 1, "orbit changes the world pixels");
                require(checkedPoseSnapshot && glGetError() == GL_NO_ERROR, "benchmark renders the animated actor without GLES errors");
                int triangles = world.world().stream().mapToInt(part -> part.primitive().indices().limit() / 3).sum();
                var output = new StringBuilder(String.format(java.util.Locale.ROOT,
                        "level17 Cocos %dx%d, %d frames, map %d meshes / %d tris, actor %d meshes / %d tris%n",
                        world.width(), world.height(), samples, world.world().size(), triangles, actorDraws, actorTriangles));
                String[] stages = {"movement", "pose", "camera collision", "pose snapshot", "worker total", "GL submit",
                        "world GPU complete", "HUD GPU complete", "sequential total"};
                for (int stage = 0; stage < stages.length; stage++) {
                    java.util.Arrays.sort(data[stage]);
                    output.append(String.format(java.util.Locale.ROOT, "%s: median %.2f ms, p95 %.2f ms%n",
                            stages[stage], data[stage][samples / 2] / 1e6, data[stage][samples * 95 / 100 - 1] / 1e6));
                }
                output.append(String.format(java.util.Locale.ROOT,
                        "Initial draw %.2f ms, first orbit max after initial draw %.2f ms%n", initialDraw / 1e6, firstOrbitPeak / 1e6));
                return output.append("Frame fingerprints: ").append(java.util.Arrays.toString(fingerprints)).append('\n').toString();
            } finally {
                renderer.releaseCurrentContextResources();
            }
        } finally {
            eglMakeCurrent(display, previousDraw, previousRead, previousContext);
            if (surface != EGL_NO_SURFACE) eglDestroySurface(display, surface);
            if (context != EGL_NO_CONTEXT) eglDestroyContext(display, context);
            eglTerminate(display);
        }
    }

    private static CocosCanvas.Frame record(Instrumentation instrumentation, ScriptUi.Scene snapshot,
                                           IdentityHashMap<Bitmap, Long> ids) {
        var frames = new CocosCanvas.Frame[1];
        instrumentation.runOnMainSync(() -> {
            var scene = new SceneView(instrumentation.getTargetContext(), (operation, id, value) -> {});
            scene.present(snapshot);
            scene.measure(View.MeasureSpec.makeMeasureSpec(WIDTH, View.MeasureSpec.EXACTLY),
                    View.MeasureSpec.makeMeasureSpec(HEIGHT, View.MeasureSpec.EXACTLY));
            scene.layout(0, 0, WIDTH, HEIGHT);
            var canvas = new CocosCanvas(bitmap -> ids.computeIfAbsent(bitmap, unused -> 1L + ids.size()), WIDTH, HEIGHT);
            scene.drawScene(canvas);
            frames[0] = canvas.frame();
        });
        return frames[0];
    }

    private static void present(CocosCanvas.Frame frame) {
        CocosSurface.nativePresent(frame.width(), frame.height(), frame.commands(), frame.size(), frame.ids(), frame.images());
    }

    private static int colors() {
        var buffer = ByteBuffer.allocateDirect(WIDTH * HEIGHT * 4);
        glReadPixels(0, 0, WIDTH, HEIGHT, GL_RGBA, GL_UNSIGNED_BYTE, buffer);
        require(glGetError() == GL_NO_ERROR, "read the rendered Cocos scene");
        var unique = new HashSet<Integer>();
        for (int i = 0; i < WIDTH * HEIGHT * 4; i += 16) unique.add(buffer.getInt(i));
        return unique.size();
    }

    private static void require(boolean condition, String description) {
        if (!condition) throw new AssertionError(description);
    }
}
