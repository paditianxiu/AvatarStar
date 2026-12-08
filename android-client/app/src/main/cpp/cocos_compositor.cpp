#include <android/bitmap.h>
#include <android/log.h>
#include <jni.h>

#include "2d/CCScene.h"
#include "2d/CCSprite.h"
#include "base/CCDirector.h"
#include "base/CCEventCustom.h"
#include "base/CCEventDispatcher.h"
#include "base/CCEventType.h"
#include "platform/android/CCApplication-android.h"
#include "platform/android/CCGLViewImpl-android.h"
#include "renderer/CCTexture2D.h"
#include "renderer/backend/opengl/TextureGL.h"

#include <algorithm>
#include <cstdint>
#include <cstring>
#include <unordered_map>
#include <vector>

namespace {
using namespace cocos2d;

class AvatarStarApplication final : public Application {
public:
    bool applicationDidFinishLaunching() override { return true; }
    void applicationDidEnterBackground() override {}
    void applicationWillEnterForeground() override {}
    void setAnimationInterval(float) override {} // GLSurfaceView delivers frames on demand.
};

constexpr int kCommandSize = 13;
constexpr size_t kTextureBudget = 64 * 1024 * 1024;
struct TextureEntry {
    Texture2D* texture;
    size_t bytes;
    uint64_t used;
};
std::unordered_map<jlong, TextureEntry> textures;
size_t cachedBytes = 0;
uint64_t frameNumber = 0;
Scene* scene = nullptr;
std::vector<Sprite*> sprites;
std::vector<Texture2D*> frameTextures;
std::vector<jlong> frameKeys;
std::vector<float> commands;
int width = 0, height = 0;
size_t visible = 0;
Texture2D* worldTexture = nullptr;
GLuint worldFramebuffer = 0, worldDepth = 0;
int worldWidth = 0, worldHeight = 0;
GLint windowFramebuffer = 0;

void releaseWorld(bool sameContext) {
    if (worldTexture) worldTexture->release();
    if (sameContext && worldFramebuffer) glDeleteFramebuffers(1, &worldFramebuffer);
    if (sameContext && worldDepth) glDeleteRenderbuffers(1, &worldDepth);
    worldTexture = nullptr;
    worldFramebuffer = worldDepth = 0;
    worldWidth = worldHeight = 0;
}

Texture2D* upload(const void* pixels, int w, int h) {
    auto* texture = new Texture2D;
    if (!texture->initWithData(pixels, size_t(w) * h * 4, backend::PixelFormat::RGBA8888,
                               w, h, Size(w, h), true)) {
        texture->release();
        return nullptr;
    }
    return texture;
}

Texture2D* textureFor(JNIEnv* env, jlong id, jobject bitmap) {
    auto existing = textures.find(id);
    if (existing != textures.end()) {
        existing->second.used = frameNumber;
        return existing->second.texture;
    }
    AndroidBitmapInfo info{};
    void* pixels = nullptr;
    Texture2D* texture = nullptr;
    size_t bytes = 4;
    if (id == 0) {
        constexpr uint32_t white = 0xffffffff;
        texture = upload(&white, 1, 1);
    } else if (bitmap && AndroidBitmap_getInfo(env, bitmap, &info) == ANDROID_BITMAP_RESULT_SUCCESS
            && info.format == ANDROID_BITMAP_FORMAT_RGBA_8888
            && AndroidBitmap_lockPixels(env, bitmap, &pixels) == ANDROID_BITMAP_RESULT_SUCCESS) {
        const size_t rowBytes = size_t(info.width) * 4;
        bytes = rowBytes * info.height;
        if (rowBytes == info.stride) {
            texture = upload(pixels, info.width, info.height);
        } else {
            std::vector<unsigned char> packed(bytes);
            const auto* source = static_cast<const unsigned char*>(pixels);
            for (size_t row = 0; row < info.height; ++row) {
                std::memcpy(packed.data() + row * rowBytes, source + row * info.stride, rowBytes);
            }
            texture = upload(packed.data(), info.width, info.height);
        }
        AndroidBitmap_unlockPixels(env, bitmap);
    }
    if (texture) {
        textures.emplace(id, TextureEntry{texture, bytes, frameNumber});
        cachedBytes += bytes;
    }
    return texture;
}

void hideSprite(Sprite* sprite) {
    sprite->setVisible(false);
    auto white = textures.find(0);
    if (white != textures.end()) sprite->setTexture(white->second.texture);
}

void discardOldTextures() {
    for (auto item = textures.begin(); item != textures.end();) {
        auto& entry = item->second;
        if (item->first != 0 && entry.used != frameNumber
                && (cachedBytes > kTextureBudget || frameNumber - entry.used > 45)) {
            cachedBytes -= entry.bytes;
            entry.texture->release();
            item = textures.erase(item);
        } else {
            ++item;
        }
    }
}
}  // namespace

extern "C" JNIEXPORT void JNICALL Java_org_avatarstar_android_CocosSurface_nativeResize(
        JNIEnv*, jclass, jint w, jint h, jboolean newContext) {
    if (w <= 0 || h <= 0) return;
    auto* director = Director::getInstance();
    auto* view = director->getOpenGLView();
    if (!view) {
        view = GLViewImpl::create("AvatarStar PDE");
        view->setFrameSize(w, h);
        director->setOpenGLView(view);
        director->setProjection(Director::Projection::_2D);
        director->setDisplayStats(false);
        scene = Scene::create();
        director->runWithScene(scene);
        __android_log_print(ANDROID_LOG_INFO, "AvatarStarCocos", "Cocos2d-x scene started (%dx%d)", w, h);
    } else {
        if (newContext) {
            director->resetMatrixStack();
            EventCustom recreated(EVENT_RENDERER_RECREATED);
            director->getEventDispatcher()->dispatchEvent(&recreated);
            for (auto* sprite : sprites) hideSprite(sprite);
            visible = 0;
            for (auto& entry : textures) entry.second.texture->release();
            textures.clear();
            cachedBytes = 0;
            releaseWorld(false);
            director->setGLDefaultValues();
        }
        view->setFrameSize(w, h);
        director->setProjection(Director::Projection::_2D);
    }
    width = w;
    height = h;
}

extern "C" JNIEXPORT void JNICALL Java_org_avatarstar_android_CocosSurface_nativePresent(
        JNIEnv* env, jclass, jint w, jint h, jfloatArray data, jint size, jlongArray ids, jobjectArray bitmaps) {
    if (!scene) return;
    if (data && size >= 0 && size <= env->GetArrayLength(data) && size % kCommandSize == 0 && w == width && h == height) {
        ++frameNumber;
        const auto count = env->GetArrayLength(ids);
        frameKeys.resize(count);
        frameTextures.resize(count + 1);
        env->GetLongArrayRegion(ids, 0, count, frameKeys.data());
        frameTextures[0] = textureFor(env, 0, nullptr);
        for (int i = 0; i < count; ++i) {
            auto found = textures.find(frameKeys[i]);
            if (found != textures.end()) {
                found->second.used = frameNumber;
                frameTextures[i + 1] = found->second.texture;
            } else {
                auto bitmap = env->GetObjectArrayElement(bitmaps, i);
                frameTextures[i + 1] = textureFor(env, frameKeys[i], bitmap);
                env->DeleteLocalRef(bitmap);
            }
        }
        commands.resize(size);
        env->GetFloatArrayRegion(data, 0, size, commands.data());
        size_t index = 0;
        for (int offset = 0; offset < size; offset += kCommandSize) {
            const float* command = commands.data() + offset;
            int slot = static_cast<int>(command[0]);
            auto* texture = slot == -1 ? worldTexture : frameTextures[slot];
            if (!texture) continue;
            Sprite* sprite;
            if (index == sprites.size()) {
                sprite = Sprite::createWithTexture(texture);
                sprite->setAnchorPoint(Vec2::ZERO);
                scene->addChild(sprite, static_cast<int>(index));
                sprites.push_back(sprite);
            } else {
                sprite = sprites[index];
                if (sprite->getTexture() != texture) sprite->setTexture(texture);
            }
            sprite->setVisible(true);
            sprite->setTextureRect(Rect(command[5], command[6], command[7], command[8]));
            sprite->setPosition(command[1], height - command[2] - command[4]);
            sprite->setScale(command[3] / command[7], command[4] / command[8]);
            sprite->setColor(Color3B(command[9], command[10], command[11]));
            sprite->setOpacity(command[12]);
            ++index;
        }
        for (size_t i = index; i < visible; ++i) hideSprite(sprites[i]);
        visible = index;
        discardOldTextures();
    }
    Director::getInstance()->mainLoop();
}

extern "C" JNIEXPORT jboolean JNICALL Java_org_avatarstar_android_CocosSurface_nativeBeginWorld(
        JNIEnv*, jclass, jint w, jint h) {
    glGetIntegerv(GL_FRAMEBUFFER_BINDING, &windowFramebuffer);
    if (!worldTexture || w != worldWidth || h != worldHeight) {
        releaseWorld(true);
        worldTexture = upload(nullptr, w, h);
        if (!worldTexture) return JNI_FALSE;
        worldWidth = w;
        worldHeight = h;
        glGenFramebuffers(1, &worldFramebuffer);
        glBindFramebuffer(GL_FRAMEBUFFER, worldFramebuffer);
        auto* texture = static_cast<backend::Texture2DGL*>(worldTexture->getBackendTexture());
        glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, texture->getHandler(), 0);
        glGenRenderbuffers(1, &worldDepth);
        glBindRenderbuffer(GL_RENDERBUFFER, worldDepth);
        glRenderbufferStorage(GL_RENDERBUFFER, GL_DEPTH_COMPONENT16, w, h);
        glFramebufferRenderbuffer(GL_FRAMEBUFFER, GL_DEPTH_ATTACHMENT, GL_RENDERBUFFER, worldDepth);
        if (glCheckFramebufferStatus(GL_FRAMEBUFFER) != GL_FRAMEBUFFER_COMPLETE) {
            glBindFramebuffer(GL_FRAMEBUFFER, windowFramebuffer);
            releaseWorld(true);
            __android_log_print(ANDROID_LOG_ERROR, "AvatarStarCocos", "PDE world framebuffer is incomplete");
            return JNI_FALSE;
        }
        __android_log_print(ANDROID_LOG_INFO, "AvatarStarCocos", "PDE world renders into a Cocos texture (%dx%d)", w, h);
    } else {
        glBindFramebuffer(GL_FRAMEBUFFER, worldFramebuffer);
    }
    return JNI_TRUE;
}

extern "C" JNIEXPORT void JNICALL Java_org_avatarstar_android_CocosSurface_nativeEndWorld(JNIEnv*, jclass) {
    glBindFramebuffer(GL_FRAMEBUFFER, windowFramebuffer);
    glBindRenderbuffer(GL_RENDERBUFFER, 0);
    glViewport(0, 0, width, height);
    glActiveTexture(GL_TEXTURE0);
}

extern "C" JNIEXPORT void JNICALL Java_org_avatarstar_android_CocosSurface_nativeReleaseWorld(JNIEnv*, jclass) {
    releaseWorld(true);
}

// Android's Activity remains responsible for PDE storage, audio and input.
void cocos_android_app_init(JNIEnv*) {
    static AvatarStarApplication application;
}
