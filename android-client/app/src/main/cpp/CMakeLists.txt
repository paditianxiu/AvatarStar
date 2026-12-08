cmake_minimum_required(VERSION 3.22)
project(avatarstar C CXX)

# This upstream development snapshot implements the game's opcode order and
# prototype layout and 0x51 header tag. Read lengths as 32-bit on every ABI.
set(lua_revision "0ac3d07ea64ce4bcb8b935fb80fbb2b72d6b8f43")
set(archive "${CMAKE_CURRENT_SOURCE_DIR}/../../../../third_party/lua-${lua_revision}.tar.gz")
file(SHA256 "${archive}" archive_hash)
if(NOT archive_hash STREQUAL "807d6e361161d4b266b91896cae8aad07c6c41c3df8a5c59b644fefdeda7ea7e")
    message(FATAL_ERROR "Unexpected Lua source archive checksum")
endif()
file(ARCHIVE_EXTRACT INPUT "${archive}" DESTINATION "${CMAKE_CURRENT_BINARY_DIR}")
set(lua "${CMAKE_CURRENT_BINARY_DIR}/lua-${lua_revision}")
file(READ "${lua}/lundump.c" undump)
string(REPLACE "#include <string.h>" "#include <string.h>\n#include <stdint.h>" undump "${undump}")
string(REPLACE " size_t size;" " uint32_t size;" undump "${undump}")
string(REPLACE "luaU_header(h);" "luaU_header(h);\n h[8]=4;" undump "${undump}")
file(WRITE "${CMAKE_CURRENT_BINARY_DIR}/lundump_pde.c" "${undump}")

# Lua stores string data after its string header. Bionic's fortified strchr
# treats that pointer as a zero-sized subobject, so use a bounded scanner here.
file(READ "${lua}/lgc.c" gc)
string(REPLACE "static void traversetable" [=[
static int weak_mode_has(const TValue *mode, char flag) {
  const char *data = svalue(mode);
  size_t limit = tsvalue(mode)->len;
  for (size_t i = 0; i < limit && data[i]; ++i) {
    if (data[i] == flag) return 1;
  }
  return 0;
}

static void traversetable]=] gc "${gc}")
string(REPLACE "strchr(svalue(mode), 'k') != NULL" "weak_mode_has(mode, 'k')" gc "${gc}")
string(REPLACE "strchr(svalue(mode), 'v') != NULL" "weak_mode_has(mode, 'v')" gc "${gc}")
file(WRITE "${CMAKE_CURRENT_BINARY_DIR}/lgc_android.c" "${gc}")

file(GLOB lua_sources "${lua}/*.c")
list(REMOVE_ITEM lua_sources "${lua}/lua.c" "${lua}/ltests.c" "${lua}/lundump.c" "${lua}/lgc.c"
    "${lua}/linit.c" "${lua}/liolib.c" "${lua}/ldblib.c")
add_library(avatarstar_lua SHARED lua_bridge.c ${lua_sources} "${CMAKE_CURRENT_BINARY_DIR}/lundump_pde.c" "${CMAKE_CURRENT_BINARY_DIR}/lgc_android.c")
target_include_directories(avatarstar_lua PRIVATE "${lua}")
target_compile_options(avatarstar_lua PRIVATE -fvisibility=hidden)
target_link_libraries(avatarstar_lua PRIVATE m)

# Cocos owns the on-screen scene and texture compositor. The custom PDE VM is
# built separately because the stock Cocos Lua/LuaJIT cannot load the PDE chunks.
# v4's official Android prebuilt dependencies cover ARM, but not x86_64.
# Keep the Canvas path available on x86_64 emulators.
if(ANDROID_ABI STREQUAL "x86_64")
    return()
endif()
set(COCOS2DX_ROOT_PATH "${CMAKE_CURRENT_SOURCE_DIR}/../../../../third_party/cocos2d-x")
if(NOT EXISTS "${COCOS2DX_ROOT_PATH}/external/CMakeLists.txt")
    message(FATAL_ERROR "Run android-client/setup-cocos.ps1 to install the pinned Cocos2d-x sources and dependencies")
endif()
list(APPEND CMAKE_MODULE_PATH "${COCOS2DX_ROOT_PATH}/cmake/Modules")
set(BUILD_LUA_LIBS OFF CACHE BOOL "" FORCE)
set(BUILD_EDITOR_COCOSTUDIO OFF CACHE BOOL "" FORCE)
set(BUILD_EXTENSIONS OFF CACHE BOOL "" FORCE)
include(CocosBuildSet)
add_subdirectory("${COCOS2DX_ROOT_PATH}/cocos" "${ENGINE_BINARY_PATH}/cocos")
add_library(avatarstar_cocos SHARED cocos_compositor.cpp)
target_compile_features(avatarstar_cocos PRIVATE cxx_std_17)
target_compile_options(avatarstar_cocos PRIVATE -fvisibility=hidden)

target_link_options(avatarstar_cocos PRIVATE "-Wl,-z,max-page-size=16384")
add_subdirectory("${COCOS2DX_ROOT_PATH}/cocos/platform/android" "${ENGINE_BINARY_PATH}/cocos/platform")
target_link_libraries(avatarstar_cocos -Wl,--whole-archive cpp_android_spec -Wl,--no-whole-archive cocos2d jnigraphics)
