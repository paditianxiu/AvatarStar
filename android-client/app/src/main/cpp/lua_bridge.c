#include <jni.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include "lua.h"
#include "lauxlib.h"
#include "lualib.h"

typedef struct {
    JNIEnv *env;
    jobject reader;
    jmethodID read, request;
    jclass bytes;
    lua_State *lua;
    size_t allocated;
    int ticks;
} Host;

static void *allocate(void *ctx, void *ptr, size_t old_size, size_t size) {
    Host *host = ctx;
    if (!ptr) old_size = 0;
    if (!size) {
        free(ptr);
        host->allocated -= old_size;
        return NULL;
    }
    if (size > 48 * 1024 * 1024 - (host->allocated - old_size)) return NULL;
    void *result = realloc(ptr, size);
    if (result) host->allocated = host->allocated - old_size + size;
    return result;
}

static void tick(lua_State *lua, lua_Debug *debug) {
    (void) debug;
    void *ctx;
    lua_getallocf(lua, &ctx);
    if (++((Host *) ctx)->ticks > 4000) luaL_error(lua, "Lua instruction limit reached");
}

// Resource names accepted by this bridge are ASCII virtual PDE paths.
static int load_script(lua_State *lua) {
    Host *host = lua_touserdata(lua, lua_upvalueindex(1));
    size_t length;
    const char *path = luaL_checklstring(lua, 1, &length);
    if (!length || length > 255) return luaL_error(lua, "Invalid script path length");
    for (size_t i = 0; i < length; ++i) {
        unsigned char c = (unsigned char) path[i];
        if (c < 32 || c > 126) return luaL_error(lua, "Invalid script path character");
    }
    JNIEnv *env = host->env;
    jstring name = (*env)->NewStringUTF(env, path);
    if (!name) return 0;
    jbyteArray data = (*env)->CallObjectMethod(env, host->reader, host->read, name);
    (*env)->DeleteLocalRef(env, name);
    if ((*env)->ExceptionCheck(env)) {
        (*env)->ExceptionClear(env);
        return luaL_error(lua, "Cannot read PDE script: %s", path);
    }
    if (!data) return 0;
    jsize size = (*env)->GetArrayLength(env, data);
    jbyte *bytes = (*env)->GetByteArrayElements(env, data, NULL);
    if (!bytes) return 0;
    int result = luaL_loadbuffer(lua, (const char *) bytes, (size_t) size, path);
    (*env)->ReleaseByteArrayElements(env, data, bytes, JNI_ABORT);
    (*env)->DeleteLocalRef(env, data);
    if (result) return lua_error(lua);
    return 1;
}

// A callback can require a sibling script after its defining chunk has returned.
static int caller_script_directory(lua_State *lua) {
    lua_Debug frame;
    if (!lua_getstack(lua, 2, &frame) || !lua_getinfo(lua, "S", &frame)) return 0;
    const char *source = frame.source;
    static const char prefix[] = "@/scripts/";
    if (!source || strncmp(source, prefix, sizeof(prefix) - 1) != 0) return 0;
    source += sizeof(prefix) - 1;
    const char *slash = strrchr(source, '/');
    lua_pushlstring(lua, source, slash ? (size_t) (slash + 1 - source) : 0);
    return 1;
}

// The reply is generated from validated data by the Java transport, never from wire code.
static int request_host(lua_State *lua) {
    Host *host = lua_touserdata(lua, lua_upvalueindex(1));
    JNIEnv *env = host->env;
    int count = lua_gettop(lua);
    if (count > 257) return luaL_error(lua, "Too many host arguments");
    jobjectArray arguments = (*env)->NewObjectArray(env, count, host->bytes, NULL);
    if (!arguments) return 0;
    for (int i = 1; i <= count; i++) {
        size_t length;
        const char *value = lua_tolstring(lua, i, &length);
        if (!value || length > 65536) return luaL_error(lua, "Invalid host argument");
        jbyteArray bytes = (*env)->NewByteArray(env, (jsize) length);
        if (!bytes) return 0;
        (*env)->SetByteArrayRegion(env, bytes, 0, (jsize) length, (const jbyte *) value);
        (*env)->SetObjectArrayElement(env, arguments, i - 1, bytes);
        (*env)->DeleteLocalRef(env, bytes);
    }
    jbyteArray reply = (*env)->CallObjectMethod(env, host->reader, host->request, arguments);
    (*env)->DeleteLocalRef(env, arguments);
    if ((*env)->ExceptionCheck(env)) {
        (*env)->ExceptionClear(env);
        return luaL_error(lua, "Android host request failed");
    }
    if (!reply) return luaL_error(lua, "Missing Android host reply");
    jsize length = (*env)->GetArrayLength(env, reply);
    jbyte *bytes = (*env)->GetByteArrayElements(env, reply, NULL);
    if (!bytes) return 0;
    int status = luaL_loadbuffer(lua, (const char *) bytes, (size_t) length, "@android/host_reply");
    (*env)->ReleaseByteArrayElements(env, reply, bytes, JNI_ABORT);
    (*env)->DeleteLocalRef(env, reply);
    if (status) return lua_error(lua);
    lua_call(lua, 0, 2);
    return 2;
}

// A script may catch routine compatibility errors but cannot catch the host's frame limit.
static int protected_call(lua_State *lua) {
    Host *host = lua_touserdata(lua, lua_upvalueindex(1));
    int nargs = lua_gettop(lua) - 1;
    if (nargs < 0) return luaL_error(lua, "pcall requires a function");
    int status = lua_pcall(lua, nargs, LUA_MULTRET, 0);
    if (host->ticks > 4000) return lua_error(lua);
    lua_pushboolean(lua, status == 0);
    lua_insert(lua, 1);
    return lua_gettop(lua);
}

/* The client's loadin takes a module table followed by inline Lua source. */
static int load_in_environment(lua_State *lua) {
    luaL_checktype(lua, 1, LUA_TTABLE);
    size_t length;
    const char *source = luaL_checklstring(lua, 2, &length);
    const char *name = luaL_optstring(lua, 3, "=(loadin)");
    if (length != 0 && (unsigned char) source[0] == 0x1b) {
        lua_pushnil(lua);
        lua_pushliteral(lua, "loadin expects Lua source");
        return 2;
    }
    if (luaL_loadbuffer(lua, source, length, name) != 0) {
        lua_pushnil(lua);
        lua_insert(lua, -2);
        return 2;
    }
    lua_pushvalue(lua, 1);
    lua_setfenv(lua, -2);
    return 1;
}

// The PDE Samurai module extends SelectCharacter through its Lua closures.
// Expose only the two operations it uses, limited to that script's functions.
static int is_profession_closure(lua_State *lua) {
    if (!lua_isfunction(lua, 1) || lua_iscfunction(lua, 1)) return 0;
    lua_Debug frame;
    lua_pushvalue(lua, 1);
    if (!lua_getinfo(lua, ">S", &frame) || !frame.source) return 0;
    return strcmp(frame.source, "@/scripts/select_character.lua") == 0
            || strcmp(frame.source, "select_character.lua") == 0;
}

static int get_profession_upvalue(lua_State *lua) {
    if (!is_profession_closure(lua)) return 0;
    int index = luaL_checkint(lua, 2);
    const char *name = lua_getupvalue(lua, 1, index);
    if (!name) return 0;
    lua_pushstring(lua, name);
    lua_insert(lua, -2);
    return 2;
}

static int set_profession_upvalue(lua_State *lua) {
    if (!is_profession_closure(lua)) return 0;
    int index = luaL_checkint(lua, 2);
    luaL_checkany(lua, 3);
    lua_pushvalue(lua, 3);
    const char *name = lua_setupvalue(lua, 1, index);
    if (!name) return 0;
    lua_pushstring(lua, name);
    return 1;
}

static int open_profession_debug(lua_State *lua) {
    lua_newtable(lua);
    lua_pushcfunction(lua, get_profession_upvalue);
    lua_setfield(lua, -2, "getupvalue");
    lua_pushcfunction(lua, set_profession_upvalue);
    lua_setfield(lua, -2, "setupvalue");
    return 1;
}

static void set_nil(lua_State *lua, const char *name) {
    lua_pushnil(lua);
    lua_setglobal(lua, name);
}

static int initialize(lua_State *lua) {
    Host *host = lua_touserdata(lua, 1);
    // Call each opener in its own Lua frame so it cannot rewrite the host argument.
    const luaL_Reg libraries[] = {
        {"", luaopen_base}, {LUA_LOADLIBNAME, luaopen_package},
        {LUA_TABLIBNAME, luaopen_table}, {LUA_STRLIBNAME, luaopen_string},
        {LUA_MATHLIBNAME, luaopen_math}, {LUA_BITLIBNAME, luaopen_bit}, {NULL, NULL}
    };
    for (const luaL_Reg *library = libraries; library->func; ++library) {
        lua_pushcfunction(lua, library->func);
        lua_pushstring(lua, library->name);
        lua_call(lua, 1, 0);
    }
    // PDE calendars use wall-clock time. Expose only the read-only OS functions.
    luaopen_os(lua);
    lua_newtable(lua);
    const char *clock_functions[] = {"clock", "date", "difftime", "time"};
    for (size_t i = 0; i < sizeof(clock_functions) / sizeof(clock_functions[0]); ++i) {
        lua_getfield(lua, -2, clock_functions[i]);
        lua_setfield(lua, -2, clock_functions[i]);
    }
    lua_setglobal(lua, LUA_OSLIBNAME);
    lua_pop(lua, 1);
    lua_getfield(lua, LUA_REGISTRYINDEX, "_LOADED");
    lua_getglobal(lua, LUA_OSLIBNAME);
    lua_setfield(lua, -2, LUA_OSLIBNAME);
    lua_pop(lua, 1);
    lua_getglobal(lua, "package");
    lua_getfield(lua, -1, "preload");
    lua_pushcfunction(lua, open_profession_debug);
    lua_setfield(lua, -2, "debug");
    lua_pop(lua, 1);
    const char *disabled[] = {"loaders", "loadlib", "path", "cpath"};
    for (size_t i = 0; i < sizeof(disabled) / sizeof(disabled[0]); ++i) {
        lua_pushnil(lua);
        lua_setfield(lua, -2, disabled[i]);
    }
    lua_pop(lua, 1);
    set_nil(lua, "dofile");
    set_nil(lua, "loadfile");
    set_nil(lua, "load");
    set_nil(lua, "loadstring");
    lua_pushcfunction(lua, load_in_environment);
    lua_setglobal(lua, "loadin");
    lua_pushlightuserdata(lua, host);
    lua_pushcclosure(lua, protected_call, 1);
    lua_setglobal(lua, "pcall");
    set_nil(lua, "xpcall");
    set_nil(lua, "coroutine");
    set_nil(lua, "print");
    lua_pushlightuserdata(lua, host);
    lua_pushcclosure(lua, load_script, 1);
    lua_setglobal(lua, "load_pde_script");
    lua_pushcfunction(lua, caller_script_directory);
    lua_setglobal(lua, "pde_caller_directory");
    lua_pushlightuserdata(lua, host);
    lua_pushcclosure(lua, request_host, 1);
    lua_setglobal(lua, "android_request");
    return 0;
}

static void destroy(JNIEnv *env, Host *host) {
    if (host->lua) lua_close(host->lua);
    if (host->reader) (*env)->DeleteGlobalRef(env, host->reader);
    if (host->bytes) (*env)->DeleteGlobalRef(env, host->bytes);
    free(host);
}

JNIEXPORT jlong JNICALL Java_org_avatarstar_android_ScriptUi_nativeCreate(
        JNIEnv *env, jclass type, jobject reader) {
    (void) type;
    Host *host = calloc(1, sizeof(*host));
    if (!host) return 0;
    host->env = env;
    jclass reader_type = (*env)->GetObjectClass(env, reader);
    host->read = (*env)->GetMethodID(env, reader_type, "readScript", "(Ljava/lang/String;)[B");
    host->request = (*env)->GetMethodID(env, reader_type, "request", "([[B)[B");
    host->reader = (*env)->NewGlobalRef(env, reader);
    jclass bytes_type = (*env)->FindClass(env, "[B");
    if (bytes_type) host->bytes = (*env)->NewGlobalRef(env, bytes_type);
    if (host->read && host->request && host->reader && host->bytes) {
        host->lua = lua_newstate(allocate, host);
        if (host->lua && !lua_cpcall(host->lua, initialize, host)) {
            lua_sethook(host->lua, tick, LUA_MASKCOUNT, 10000);
            return (jlong)(intptr_t) host;
        }
    }
    destroy(env, host);
    return 0;
}

static int traceback(lua_State *lua) {
    luaL_traceback(lua, lua, lua_tostring(lua, 1), 1);
    return 1;
}

JNIEXPORT jbyteArray JNICALL Java_org_avatarstar_android_ScriptUi_nativeStep(
        JNIEnv *env, jclass type, jlong handle, jbyteArray bridge,
        jstring operation, jint id, jbyteArray text) {
    (void) type;
    Host *host = (Host *)(intptr_t) handle;
    lua_State *lua = host->lua;
    host->env = env;
    host->ticks = 0;
    lua_settop(lua, 0);
    lua_pushcfunction(lua, traceback);
    int status = 0;
    if (bridge) {
        jbyte *source = (*env)->GetByteArrayElements(env, bridge, NULL);
        if (!source) return NULL;
        jsize length = (*env)->GetArrayLength(env, bridge);
        status = luaL_loadbuffer(lua, (const char *) source, (size_t) length, "@android/ui_compat.lua");
        (*env)->ReleaseByteArrayElements(env, bridge, source, JNI_ABORT);
    } else {
        lua_getglobal(lua, "android_step");
    }
    if (!status) {
        const char *name = (*env)->GetStringUTFChars(env, operation, NULL);
        if (!name) return NULL;
        lua_pushstring(lua, name);
        (*env)->ReleaseStringUTFChars(env, operation, name);
        lua_pushinteger(lua, id);
        if (text) {
            jbyte *data = (*env)->GetByteArrayElements(env, text, NULL);
            if (!data) return NULL;
            lua_pushlstring(lua, (const char *) data, (size_t) (*env)->GetArrayLength(env, text));
            (*env)->ReleaseByteArrayElements(env, text, data, JNI_ABORT);
        } else {
            lua_pushnil(lua);
        }
        status = lua_pcall(lua, 3, 1, 1);
    }
    if ((*env)->ExceptionCheck(env)) return NULL;
    size_t length = 0;
    const char *value = lua_tolstring(lua, -1, &length);
    if (!value) {
        value = "Lua render command did not return a frame";
        length = strlen(value);
        status = 1;
    }
    if (length > 1024 * 1024) return NULL;
    jbyteArray response = (*env)->NewByteArray(env, (jsize) length + 1);
    jbyte failed = status != 0;
    if (response) {
        (*env)->SetByteArrayRegion(env, response, 0, 1, &failed);
        (*env)->SetByteArrayRegion(env, response, 1, (jsize) length, (const jbyte *) value);
    }
    lua_settop(lua, 0);
    return response;
}

JNIEXPORT void JNICALL Java_org_avatarstar_android_ScriptUi_nativeClose(
        JNIEnv *env, jclass type, jlong handle) {
    (void) type;
    destroy(env, (Host *)(intptr_t) handle);
}
