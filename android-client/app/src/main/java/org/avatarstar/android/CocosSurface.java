package org.avatarstar.android;

import android.content.Context;
import android.graphics.Bitmap;
import android.opengl.GLSurfaceView;

import java.util.WeakHashMap;
import java.util.concurrent.atomic.AtomicLong;

import javax.microedition.khronos.egl.EGLConfig;
import javax.microedition.khronos.opengles.GL10;

/** One on-demand Cocos GL thread. Widget hit targets and the IME stay in SceneView. */
final class CocosSurface extends GLSurfaceView implements GLSurfaceView.Renderer {
    private static final boolean AVAILABLE;
    static {
        boolean loaded = false;
        try {
            System.loadLibrary("avatarstar_cocos");
            loaded = true;
        } catch (UnsatisfiedLinkError unavailable) {
            android.util.Log.w("AvatarStarCocos", "Cocos2d-x is unavailable for this build", unavailable);
        }
        AVAILABLE = loaded;
    }

    static boolean available() { return AVAILABLE; }
    private static final AtomicLong nextTexture = new AtomicLong();
    private final WeakHashMap<Bitmap, Long> textureIds = new WeakHashMap<>();
    private volatile CocosCanvas.Frame pending;
    private CocosCanvas.Frame presented;
    private boolean newContext;
    private PreviewRenderer worldRenderer;
    private BattleScene.RenderFrame lastWorld;
    private boolean worldFailureLogged;

    CocosSurface(Context context) {
        super(context);
        setEGLContextClientVersion(2);
        setEGLConfigChooser(8, 8, 8, 0, 16, 0);
        setPreserveEGLContextOnPause(true);
        setFocusable(false);
        setImportantForAccessibility(IMPORTANT_FOR_ACCESSIBILITY_NO);
        setRenderer(this);
        setRenderMode(RENDERMODE_WHEN_DIRTY);
    }

    long textureId(Bitmap image) {
        return textureIds.computeIfAbsent(image, ignored -> nextTexture.incrementAndGet());
    }

    void present(CocosCanvas.Frame frame) {
        pending = frame;
        requestRender();
    }

    @Override public void onSurfaceCreated(GL10 gl, EGLConfig config) {
        newContext = true;
        worldFailureLogged = false;
        worldRenderer = null;
        lastWorld = null;
    }

    @Override public void onSurfaceChanged(GL10 gl, int width, int height) {
        nativeResize(width, height, newContext);
        newContext = false;
        presented = null;
    }

    @Override public void onDrawFrame(GL10 gl) {
        CocosCanvas.Frame frame = pending;
        if (frame == null || frame == presented) {
            nativePresent(0, 0, null, 0, null, null);
        } else {
            renderWorld(frame.world());
            nativePresent(frame.width(), frame.height(), frame.commands(), frame.size(), frame.ids(), frame.images());
            presented = frame;
        }
    }

    private void renderWorld(BattleScene.RenderFrame world) {
        if (world == lastWorld) return;
        if (worldRenderer != null && (world == null || lastWorld == null || world.mapRevision() != lastWorld.mapRevision()
                || world.width() != lastWorld.width() || world.height() != lastWorld.height())) {
            worldRenderer.releaseCurrentContextResources();
            worldRenderer = null;
        }
        lastWorld = world;
        if (world == null) {
            nativeReleaseWorld();
            return;
        }
        if (!nativeBeginWorld(world.width(), world.height())) return;
        try {
            if (worldRenderer == null) worldRenderer = PreviewRenderer.forCurrentContext(world.width(), world.height());
            worldRenderer.drawBattleOnGpu(world);
        } catch (java.io.IOException error) {
            if (!worldFailureLogged) android.util.Log.e("AvatarStarCocos", "Cannot draw the PDE world", error);
            worldFailureLogged = true;
        } finally {
            nativeEndWorld();
        }
    }

    static native boolean nativeBeginWorld(int width, int height);
    static native void nativeEndWorld();
    private static native void nativeReleaseWorld();
    static native void nativeResize(int width, int height, boolean newContext);
    static native void nativePresent(int width, int height, float[] commands, int size, long[] ids, Bitmap[] images);
}
