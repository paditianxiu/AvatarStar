package org.avatarstar.android;

import android.graphics.Bitmap;
import android.opengl.EGLConfig;
import android.opengl.EGLContext;
import android.opengl.EGLDisplay;
import android.opengl.EGLSurface;
import android.opengl.GLUtils;
import android.opengl.Matrix;

import java.io.Closeable;
import java.io.IOException;
import java.nio.ByteBuffer;
import java.nio.FloatBuffer;
import java.util.IdentityHashMap;
import java.util.Map;
import java.util.List;

import static android.opengl.EGL14.*;
import static android.opengl.GLES20.*;

/** Draws the original preview meshes into a depth-buffered layer behind the Lua GUI. */
final class PreviewRenderer implements Closeable {
    private final int width;
    private final int height;
    private static final int STRIDE = PdeMesh.FLOATS_PER_VERTEX * Float.BYTES;
    private static final String VERTEX = """
            attribute vec3 position;
            attribute vec3 normal;
            attribute vec2 texcoord;
            attribute vec2 lightCoord;
            attribute vec3 restPosition;
            uniform float stamp;
            uniform vec3 stampCenter;
            uniform vec3 stampU;
            uniform vec3 stampV;
            uniform vec3 stampNormal;
            varying float stampFacing;
            uniform mat4 camera;
            uniform float workshopCharacter;
            uniform vec3 uvU;
            uniform vec3 uvV;
            varying vec2 uv;
            varying vec2 lightUv;
            varying float light;
            varying float rim;
            void main() {
                gl_Position = camera * vec4(position, 1.0);
                lightUv = lightCoord;
                vec3 sourceUV = vec3(texcoord, 1.0);
                uv = vec2(dot(uvU, sourceUV), dot(uvV, sourceUV));
                vec3 n = normalize(normal + vec3(0.0001));
                stampFacing = 1.0;
                if (stamp > 0.5) {
                    vec3 offset = restPosition - stampCenter;
                    uv = vec2(dot(offset, stampU), dot(offset, stampV)) + 0.5;
                    stampFacing = dot(offset, stampNormal);
                }
                light = 0.57 + 0.43 * max(dot(n, normalize(vec3(-0.3, 0.5, 1.0))), 0.0);
                rim = 0.0;
                if (workshopCharacter > 0.5) {
                    light = 0.80 + 0.38 * max(dot(n, normalize(vec3(0.6, 0.6, 0.7))), 0.0);
                    rim = 0.35 * pow(1.0 - abs(n.z), 3.0) * max(0.0, 0.65 + n.y * 0.35);
                }
            }
            """;
    private static final String FRAGMENT = """
            precision mediump float;
            uniform sampler2D colorMap;
            uniform sampler2D lightMap;
            uniform float room;
            uniform float lightMapped;
            uniform float opaque;
            uniform float opacity;
            uniform float face;
            uniform float stamp;
            varying float stampFacing;
            varying vec2 uv;
            varying vec2 lightUv;
            varying float light;
            varying float rim;
            void main() {
                if (face > 0.5 && (any(lessThan(uv, vec2(0.0))) || any(greaterThan(uv, vec2(1.0))))) discard;
                if (stamp > 0.5 && abs(stampFacing) > 0.17) discard;
                vec4 color = texture2D(colorMap, uv);
                if (opaque < 0.5 && color.a < (face > 0.5 ? 0.015 : 0.28)) discard;
                vec3 lighting = vec3(light);
                if (room > 0.5) {
                    lighting = lightMapped > 0.5 ? texture2D(lightMap, lightUv).rgb * 2.0 : vec3(1.0);
                }
                gl_FragColor = vec4(color.rgb * lighting + vec3(1.0, 0.84, 0.66) * rim * color.a,
                                    face > 0.5 ? color.a : 1.0) * opacity;
            }
            """;

    private static final float[] UNCHANGED_UV = {1f, 0f, 0f, 0f, 1f, 0f};
    record Stamp(float[] center, float[] u, float[] v, float[] normal) {}
    record Draw(PdeMesh.Primitive primitive, FloatBuffer vertices, Bitmap texture, boolean opaque,
                float[] uv, Bitmap lightMap, Stamp stamp) {
        Draw {
            if (uv == null) uv = UNCHANGED_UV;
        }
        Draw(PdeMesh.Primitive primitive, Bitmap texture, boolean opaque, float[] uv) {
            this(primitive, primitive.vertices(), texture, opaque, uv, null, null);
        }
        Draw(PdeMesh.Primitive primitive, FloatBuffer vertices, Bitmap texture, boolean opaque, float[] uv) {
            this(primitive, vertices, texture, opaque, uv, null, null);
        }
    }
    private final Map<Bitmap, Integer> textures = new IdentityHashMap<>();
    private final ByteBuffer readback;
    // Draw identity distinguishes instances of the same PDE mesh at different map positions.
    private final IdentityHashMap<Draw, StaticMesh> staticMeshes = new IdentityHashMap<>();
    private final float[] frustum = new float[24];
    private List<Draw> cachedWorld;
    private Locations locations;

    private record StaticMesh(float[] bounds, int[] buffers) {}

    private static final class Locations {
        final int camera, uvU, uvV, opaque, opacity, face, stamp, stampCenter, stampU, stampV, stampNormal;
        final int position, normal, texcoord, lightCoord, restPosition, lightMapped;
        final int room, workshopCharacter, colorMap, lightMap;

        Locations(int program) {
            camera = glGetUniformLocation(program, "camera");
            uvU = glGetUniformLocation(program, "uvU");
            uvV = glGetUniformLocation(program, "uvV");
            opaque = glGetUniformLocation(program, "opaque");
            opacity = glGetUniformLocation(program, "opacity");
            face = glGetUniformLocation(program, "face");
            stamp = glGetUniformLocation(program, "stamp");
            stampCenter = glGetUniformLocation(program, "stampCenter");
            stampU = glGetUniformLocation(program, "stampU");
            stampV = glGetUniformLocation(program, "stampV");
            stampNormal = glGetUniformLocation(program, "stampNormal");
            lightMapped = glGetUniformLocation(program, "lightMapped");
            room = glGetUniformLocation(program, "room");
            workshopCharacter = glGetUniformLocation(program, "workshopCharacter");
            colorMap = glGetUniformLocation(program, "colorMap");
            lightMap = glGetUniformLocation(program, "lightMap");
            position = glGetAttribLocation(program, "position");
            normal = glGetAttribLocation(program, "normal");
            texcoord = glGetAttribLocation(program, "texcoord");
            lightCoord = glGetAttribLocation(program, "lightCoord");
            restPosition = glGetAttribLocation(program, "restPosition");
        }
    }
    private EGLDisplay display = EGL_NO_DISPLAY;
    private EGLSurface surface = EGL_NO_SURFACE;
    private EGLContext context = EGL_NO_CONTEXT;
    private int program;

    PreviewRenderer() { this(640, 640); }

    PreviewRenderer(int width, int height) { this(width, height, true); }

    private PreviewRenderer(int width, int height, boolean readPixels) {
        this.width = width;
        this.height = height;
        readback = readPixels ? ByteBuffer.allocateDirect(width * height * 4) : null;
    }

    static PreviewRenderer forCurrentContext(int width, int height) { return new PreviewRenderer(width, height, false); }

    void drawBattleOnGpu(BattleScene.RenderFrame frame) throws IOException {
        if (program == 0) initializeProgram();
        drawGeometry(frame.world(), frame.camera(), true, false, frame.sky(), frame.actor(),
                frame.actorCamera(), frame.actorOpacity(), frame.peers(), frame.shotEffects(), true);
    }

    void releaseCurrentContextResources() {
        if (program != 0) glDeleteProgram(program);
        program = 0;
        deleteTextures();
        for (StaticMesh mesh : staticMeshes.values()) deleteMesh(mesh);
        staticMeshes.clear();
        cachedWorld = null;
    }

    Bitmap drawBattle(BattleScene.RenderFrame frame) throws IOException {
        return draw(frame.world(), frame.camera(), true, false, frame.sky(), frame.actor(), frame.actorCamera(),
                frame.actorOpacity(), frame.peers(), frame.shotEffects());
    }

    Bitmap draw(List<Draw> parts, float rotation, boolean workshopCharacter) throws IOException {
        float[] projection = new float[16], view = new float[16], camera = new float[16];
        Matrix.perspectiveM(projection, 0, 41, 1, 0.1f, 10);
        Matrix.setLookAtM(view, 0, 0.12f, 0.76f, 2.35f, 0, 0.67f, 0, 0, 1, 0);
        float[] model = new float[16], viewModel = new float[16];
        Matrix.setRotateM(model, 0, rotation, 0, 1, 0);
        Matrix.multiplyMM(viewModel, 0, view, 0, model, 0);
        Matrix.multiplyMM(camera, 0, projection, 0, viewModel, 0);
        return draw(parts, camera, false, workshopCharacter);
    }

    Bitmap drawWorkshop(List<Draw> parts) throws IOException {
        float[] projection = new float[16], view = new float[16], camera = new float[16];
        Matrix.perspectiveM(projection, 0, 43, 716f / 678f, 0.05f, 35);
        // Match the original room framing inside the left-hand viewport.
        projection[8] = .15f;
        projection[9] = .13f;
        Matrix.setLookAtM(view, 0, -.4f, 1.32f, 2.4f, .08f, .62f, 0, 0, 1, 0);
        Matrix.multiplyMM(camera, 0, projection, 0, view, 0);
        return draw(parts, camera, true, false);
    }

    private Bitmap draw(List<Draw> parts, float[] camera, boolean room, boolean workshopCharacter) throws IOException {
        return draw(parts, camera, room, workshopCharacter, null, List.of(), camera, 1f, List.of(), List.of());
    }

    private Bitmap draw(List<Draw> parts, float[] camera, boolean room, boolean workshopCharacter,
                        float[] clear, List<Draw> actor, float[] actorCamera, float actorOpacity,
                        List<BattleScene.ActorPass> peers, List<Draw> shotEffects) throws IOException {
        if (parts.isEmpty()) return null;
        if (program == 0) initialize();
        if (!eglMakeCurrent(display, surface, surface, context)) throw new IOException("Cannot activate PDE preview context");
        drawGeometry(parts, camera, room, workshopCharacter, clear, actor, actorCamera, actorOpacity, peers, shotEffects, false);
        return readPixels(clear);
    }

    private void drawGeometry(List<Draw> parts, float[] camera, boolean room, boolean workshopCharacter,
                              float[] clear, List<Draw> actor, float[] actorCamera, float actorOpacity,
                              List<BattleScene.ActorPass> peers, List<Draw> shotEffects, boolean staticWorld) {
        if (staticWorld) prepareWorld(parts, camera);
        glBindBuffer(GL_ARRAY_BUFFER, 0);
        glBindBuffer(GL_ELEMENT_ARRAY_BUFFER, 0);
        glDisable(GL_SCISSOR_TEST);
        glDepthMask(true);
        glViewport(0, 0, width, height);
        if (clear == null) glClearColor(0, 0, 0, 0);
        else glClearColor(clear[0], clear[1], clear[2], 1);
        glClear(GL_COLOR_BUFFER_BIT | GL_DEPTH_BUFFER_BIT);
        glEnable(GL_DEPTH_TEST);
        glDisable(GL_CULL_FACE);
        // Android uploads premultiplied Bitmap pixels. Keep the edges of facial decals soft.
        glBlendFunc(GL_ONE, GL_ONE_MINUS_SRC_ALPHA);
        glUseProgram(program);
        Locations loc = locations;
        glUniform1f(loc.room, room ? 1f : 0f);
        glUniform1f(loc.workshopCharacter, workshopCharacter ? 1f : 0f);
        glUniform1i(loc.colorMap, 0);
        glUniform1i(loc.lightMap, 1);
        drawParts(parts, camera, room, staticWorld, 1);
        for (var peer : peers) drawParts(peer.draws(), peer.camera(), room, false, 1);
        drawParts(actor, actorCamera, room, false, actorOpacity);
        if (!shotEffects.isEmpty()) {
            glBlendFuncSeparate(GL_ONE, GL_ONE, GL_ZERO, GL_ONE);
            drawParts(shotEffects, camera, true, false, 1, true);
            glBlendFunc(GL_ONE, GL_ONE_MINUS_SRC_ALPHA);
        }
        glDepthFunc(GL_LESS);
        glDepthMask(true);
    }

    private void drawParts(List<Draw> parts, float[] camera, boolean room, boolean staticWorld, float opacity) {
        drawParts(parts, camera, room, staticWorld, opacity, false);
    }

    private void drawParts(List<Draw> parts, float[] camera, boolean room, boolean staticWorld, float opacity,
                           boolean effect) {
        if (parts.isEmpty()) return;
        Locations loc = locations;
        glUniformMatrix4fv(loc.camera, 1, false, camera, 0);
        glUniform1f(loc.opacity, opacity);
        for (Draw part : parts) {
            StaticMesh mesh = staticWorld ? staticMeshes.get(part) : null;
            if (mesh != null && outsideFrustum(mesh.bounds())) continue;
            if (mesh != null && mesh.buffers()[0] == 0) uploadMesh(part, mesh.buffers());
            boolean stampDraw = part.stamp() != null;
            boolean decal = stampDraw || part.uv() != UNCHANGED_UV;
            glUniform1f(loc.stamp, stampDraw ? 1f : 0f);
            if (mesh == null && staticWorld) {
                glBindBuffer(GL_ARRAY_BUFFER, 0);
                glBindBuffer(GL_ELEMENT_ARRAY_BUFFER, 0);
            }
            if (stampDraw) {
                glDepthFunc(GL_EQUAL);
                glDepthMask(false);
                glUniform3fv(loc.stampCenter, 1, part.stamp().center(), 0);
                glUniform3fv(loc.stampU, 1, part.stamp().u(), 0);
                glUniform3fv(loc.stampV, 1, part.stamp().v(), 0);
                glUniform3fv(loc.stampNormal, 1, part.stamp().normal(), 0);
                attribute(loc.restPosition, 3, part.primitive().vertices(), 0);
            } else {
                glDepthFunc(GL_LESS);
                glDepthMask(!effect);
                glDisableVertexAttribArray(loc.restPosition);
            }
            if (decal || opacity < 1f) glEnable(GL_BLEND);
            else glDisable(GL_BLEND);
            glActiveTexture(GL_TEXTURE0);
            glBindTexture(GL_TEXTURE_2D, texture(part.texture()));
            // The room's repeating atlases are power-of-two DDS textures.
            boolean repeat = room && !effect && part.texture() != null && powerOfTwo(part.texture().getWidth())
                    && powerOfTwo(part.texture().getHeight());
            glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, repeat ? GL_REPEAT : GL_CLAMP_TO_EDGE);
            glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, repeat ? GL_REPEAT : GL_CLAMP_TO_EDGE);
            boolean mapped = part.lightMap() != null && part.primitive().lightUv() != null;
            glUniform1f(loc.lightMapped, mapped ? 1f : 0f);
            if (mapped) {
                glActiveTexture(GL_TEXTURE1);
                glBindTexture(GL_TEXTURE_2D, texture(part.lightMap()));
                glActiveTexture(GL_TEXTURE0);
                glEnableVertexAttribArray(loc.lightCoord);
                if (mesh == null) {
                    glVertexAttribPointer(loc.lightCoord, 2, GL_FLOAT, false, 0, part.primitive().lightUv());
                } else {
                    glBindBuffer(GL_ARRAY_BUFFER, mesh.buffers()[2]);
                    glVertexAttribPointer(loc.lightCoord, 2, GL_FLOAT, false, 0, 0);
                }
            } else {
                glDisableVertexAttribArray(loc.lightCoord);
                glVertexAttrib2f(loc.lightCoord, 0, 0);
            }
            glUniform3fv(loc.uvU, 1, part.uv(), 0);
            glUniform3fv(loc.uvV, 1, part.uv(), 3);
            glUniform1f(loc.opaque, part.opaque() ? 1f : 0f);
            glUniform1f(loc.face, decal ? 1f : 0f);
            int count = part.primitive().indices().remaining();
            if (mesh == null) {
                FloatBuffer vertices = part.vertices();
                attribute(loc.position, 3, vertices, 0);
                attribute(loc.normal, 3, vertices, 3);
                attribute(loc.texcoord, 2, vertices, 6);
                glDrawElements(GL_TRIANGLES, count, GL_UNSIGNED_SHORT, part.primitive().indices());
            } else {
                int[] buffers = mesh.buffers();
                glBindBuffer(GL_ARRAY_BUFFER, buffers[0]);
                bufferAttribute(loc.position, 3, 0);
                bufferAttribute(loc.normal, 3, 3);
                bufferAttribute(loc.texcoord, 2, 6);
                glBindBuffer(GL_ELEMENT_ARRAY_BUFFER, buffers[1]);
                glDrawElements(GL_TRIANGLES, count, GL_UNSIGNED_SHORT, 0);
            }
        }
        glBindBuffer(GL_ARRAY_BUFFER, 0);
        glBindBuffer(GL_ELEMENT_ARRAY_BUFFER, 0);
    }

    private void prepareWorld(List<Draw> parts, float[] camera) {
        if (cachedWorld != parts) {
            var next = new IdentityHashMap<Draw, StaticMesh>(parts.size());
            for (Draw part : parts) {
                if (part.stamp() != null) continue;
                StaticMesh mesh = staticMeshes.remove(part);
                if (mesh == null) {
                    float[] bounds = {Float.POSITIVE_INFINITY, Float.POSITIVE_INFINITY, Float.POSITIVE_INFINITY,
                            Float.NEGATIVE_INFINITY, Float.NEGATIVE_INFINITY, Float.NEGATIVE_INFINITY};
                    FloatBuffer vertices = part.vertices();
                    for (int i = 0; i < vertices.limit(); i += PdeMesh.FLOATS_PER_VERTEX) {
                        for (int axis = 0; axis < 3; axis++) {
                            float value = vertices.get(i + axis);
                            bounds[axis] = Math.min(bounds[axis], value);
                            bounds[axis + 3] = Math.max(bounds[axis + 3], value);
                        }
                    }
                    mesh = new StaticMesh(bounds, new int[3]);
                }
                next.put(part, mesh);
            }
            for (StaticMesh mesh : staticMeshes.values()) deleteMesh(mesh);
            staticMeshes.clear();
            staticMeshes.putAll(next);
            cachedWorld = parts;
        }
        // Extract the six clip planes as row 3 +/- rows 0, 1 and 2 of the column-major camera matrix.
        for (int plane = 0; plane < 6; plane++) {
            int row = plane / 2;
            int sign = plane % 2 == 0 ? 1 : -1;
            for (int column = 0; column < 4; column++) {
                frustum[plane * 4 + column] = camera[column * 4 + 3] + sign * camera[column * 4 + row];
            }
        }
    }

    static boolean actorInView(float[] camera, float x, float y, float z) {
        // Allow space for the equipped weapon and wings around the actor's root.
        float radius = 4;
        for (int axis = 0; axis < 3; axis++) {
            for (int sign = -1; sign <= 1; sign += 2) {
                float nx = camera[3] + sign * camera[axis];
                float ny = camera[7] + sign * camera[axis + 4];
                float nz = camera[11] + sign * camera[axis + 8];
                float w = camera[15] + sign * camera[axis + 12];
                float support = radius * (Math.abs(nx) + Math.abs(ny) + Math.abs(nz));
                if (nx * x + ny * y + nz * z + w < -support) return false;
            }
        }
        return true;
    }

    private boolean outsideFrustum(float[] bounds) {
        for (int i = 0; i < frustum.length; i += 4) {
            float nx = frustum[i], ny = frustum[i + 1], nz = frustum[i + 2];
            float x = nx * bounds[nx < 0 ? 0 : 3];
            float y = ny * bounds[ny < 0 ? 1 : 4];
            float z = nz * bounds[nz < 0 ? 2 : 5];
            float w = frustum[i + 3];
            // Reject only when even the positive corner lies outside. Allow for transform rounding.
            if (x + y + z + w < -.0001f - .00001f * (Math.abs(x) + Math.abs(y) + Math.abs(z) + Math.abs(w))) return true;
        }
        return false;
    }

    private static void uploadMesh(Draw part, int[] buffers) {
        FloatBuffer light = part.primitive().lightUv();
        boolean mapped = part.lightMap() != null && light != null;
        glGenBuffers(mapped ? 3 : 2, buffers, 0);
        glBindBuffer(GL_ARRAY_BUFFER, buffers[0]);
        glBufferData(GL_ARRAY_BUFFER, part.vertices().remaining() * Float.BYTES, part.vertices(), GL_STATIC_DRAW);
        var indices = part.primitive().indices();
        glBindBuffer(GL_ELEMENT_ARRAY_BUFFER, buffers[1]);
        glBufferData(GL_ELEMENT_ARRAY_BUFFER, indices.remaining() * Short.BYTES, indices, GL_STATIC_DRAW);
        if (mapped) {
            glBindBuffer(GL_ARRAY_BUFFER, buffers[2]);
            glBufferData(GL_ARRAY_BUFFER, light.remaining() * Float.BYTES, light, GL_STATIC_DRAW);
        }
    }

    private static void deleteMesh(StaticMesh mesh) {
        if (mesh.buffers()[0] != 0) glDeleteBuffers(mesh.buffers().length, mesh.buffers(), 0);
    }

    private static void bufferAttribute(int location, int count, int offset) {
        glEnableVertexAttribArray(location);
        glVertexAttribPointer(location, count, GL_FLOAT, false, STRIDE, offset * Float.BYTES);
    }

    private Bitmap readPixels(float[] clear) throws IOException {
        ByteBuffer output = readback;
        output.clear();
        glReadPixels(0, 0, width, height, GL_RGBA, GL_UNSIGNED_BYTE, output);
        int failure = glGetError();
        if (failure != GL_NO_ERROR) throw new IOException("PDE preview OpenGL error " + failure);
        if (clear != null) {
            Bitmap frame = Bitmap.createBitmap(width, height, Bitmap.Config.ARGB_8888);
            frame.setHasAlpha(false);
            frame.copyPixelsFromBuffer(output);
            return frame;
        }
        int[] pixels = new int[width * height];
        for (int y = height - 1; y >= 0; y--) {
            for (int x = 0; x < width; x++) {
                int r = output.get() & 255, g = output.get() & 255, b = output.get() & 255, a = output.get() & 255;
                pixels[y * width + x] = (a << 24) | (r << 16) | (g << 8) | b;
            }
        }
        return Bitmap.createBitmap(pixels, width, height, Bitmap.Config.ARGB_8888);
    }

    private static boolean powerOfTwo(int n) { return (n & (n - 1)) == 0; }

    private int texture(Bitmap bitmap) {
        Integer previous = textures.get(bitmap);
        if (previous != null) return previous;
        int[] name = new int[1];
        glGenTextures(1, name, 0);
        glBindTexture(GL_TEXTURE_2D, name[0]);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_LINEAR);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
        if (bitmap != null) {
            GLUtils.texImage2D(GL_TEXTURE_2D, 0, bitmap, 0);
        } else {
            ByteBuffer white = ByteBuffer.allocateDirect(4);
            white.putInt(-1).flip();
            glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA, 1, 1, 0, GL_RGBA, GL_UNSIGNED_BYTE, white);
        }
        textures.put(bitmap, name[0]);
        return name[0];
    }

    void resetTextures() {
        if (textures.isEmpty()) return;
        if (!eglMakeCurrent(display, surface, surface, context)) return;
        deleteTextures();
    }

    private void deleteTextures() {
        if (textures.isEmpty()) return;
        int[] names = new int[textures.size()];
        int index = 0;
        for (int name : textures.values()) names[index++] = name;
        glDeleteTextures(names.length, names, 0);
        textures.clear();
    }

    private static void attribute(int location, int count, FloatBuffer vertices, int offset) {
        glEnableVertexAttribArray(location);
        glVertexAttribPointer(location, count, GL_FLOAT, false, STRIDE, vertices.duplicate().position(offset));
    }

    private void initialize() throws IOException {
        display = eglGetDisplay(EGL_DEFAULT_DISPLAY);
        if (display == EGL_NO_DISPLAY || !eglInitialize(display, new int[2], 0, new int[2], 0)) {
            throw new IOException("Cannot initialize the PDE preview's EGL display");
        }
        try {
            int[] options = {EGL_SURFACE_TYPE, EGL_PBUFFER_BIT, EGL_RENDERABLE_TYPE, EGL_OPENGL_ES2_BIT,
                    EGL_RED_SIZE, 8, EGL_GREEN_SIZE, 8, EGL_BLUE_SIZE, 8, EGL_ALPHA_SIZE, 8,
                    EGL_DEPTH_SIZE, 16, EGL_NONE};
            EGLConfig[] config = new EGLConfig[1];
            int[] count = new int[1];
            if (!eglChooseConfig(display, options, 0, config, 0, 1, count, 0) || count[0] == 0) {
                throw new IOException("No EGL config for the PDE preview");
            }
            surface = eglCreatePbufferSurface(display, config[0], new int[]{EGL_WIDTH, width, EGL_HEIGHT, height, EGL_NONE}, 0);
            context = eglCreateContext(display, config[0], EGL_NO_CONTEXT, new int[]{EGL_CONTEXT_CLIENT_VERSION, 2, EGL_NONE}, 0);
            if (surface == EGL_NO_SURFACE || context == EGL_NO_CONTEXT || !eglMakeCurrent(display, surface, surface, context)) {
                throw new IOException("Cannot create the PDE preview's GLES context");
            }
            initializeProgram();
        } catch (IOException error) {
            close();
            throw error;
        }
    }

    private void initializeProgram() throws IOException {
        int vertex = shader(GL_VERTEX_SHADER, VERTEX);
        int fragment = 0;
        try {
            fragment = shader(GL_FRAGMENT_SHADER, FRAGMENT);
            int linked = glCreateProgram();
            glAttachShader(linked, vertex);
            glAttachShader(linked, fragment);
            glLinkProgram(linked);
            int[] status = new int[1];
            glGetProgramiv(linked, GL_LINK_STATUS, status, 0);
            if (status[0] == 0) {
                String reason = glGetProgramInfoLog(linked);
                glDeleteProgram(linked);
                throw new IOException(reason);
            }
            locations = new Locations(linked);
            program = linked;
        } finally {
            glDeleteShader(vertex);
            if (fragment != 0) glDeleteShader(fragment);
        }
    }

    private static int shader(int type, String source) throws IOException {
        int shader = glCreateShader(type);
        glShaderSource(shader, source);
        glCompileShader(shader);
        int[] status = new int[1];
        glGetShaderiv(shader, GL_COMPILE_STATUS, status, 0);
        if (status[0] == 0) {
            String error = glGetShaderInfoLog(shader);
            glDeleteShader(shader);
            throw new IOException(error);
        }
        return shader;
    }

    @Override public void close() {
        if (display == EGL_NO_DISPLAY) return;
        resetTextures();
        if (program != 0 && eglMakeCurrent(display, surface, surface, context)) glDeleteProgram(program);
        program = 0;
        eglMakeCurrent(display, EGL_NO_SURFACE, EGL_NO_SURFACE, EGL_NO_CONTEXT);
        if (surface != EGL_NO_SURFACE) eglDestroySurface(display, surface);
        if (context != EGL_NO_CONTEXT) eglDestroyContext(display, context);
        eglTerminate(display);
        eglReleaseThread();
        surface = EGL_NO_SURFACE;
        context = EGL_NO_CONTEXT;
        display = EGL_NO_DISPLAY;
    }
}
