cmake_minimum_required(VERSION 3.20)
project(snapfind-plugin-host C)

set(CMAKE_C_STANDARD 11)
set(CMAKE_C_STANDARD_REQUIRED ON)

include(FetchContent)

# 固定版本 QuickJS-ng（如本地存在 third_party/quickjs-ng 则优先使用）
set(LOCAL_QJS_DIR "${CMAKE_CURRENT_SOURCE_DIR}/third_party/quickjs-ng")
if(EXISTS "${LOCAL_QJS_DIR}/CMakeLists.txt")
    add_subdirectory("${LOCAL_QJS_DIR}" "${CMAKE_BINARY_DIR}/quickjs-ng")
else()
    FetchContent_Declare(
        quickjs_ng
        GIT_REPOSITORY https://github.com/quickjs-ng/quickjs.git
        GIT_TAG v0.8.0
    )
    set(QJS_BUILD_EXAMPLES OFF CACHE BOOL "" FORCE)
    set(QJS_BUILD_CLI_WITH_MIMALLOC OFF CACHE BOOL "" FORCE)
    FetchContent_MakeAvailable(quickjs_ng)
endif()

add_executable(snapfind-plugin-host
    src/main.c
    src/rpc.c
    src/runtime.c
    src/host_bridge.c
)

target_include_directories(snapfind-plugin-host PRIVATE src)
target_link_libraries(snapfind-plugin-host PRIVATE qjs)

if(WIN32)
    target_compile_definitions(snapfind-plugin-host PRIVATE _CRT_SECURE_NO_WARNINGS)
endif()
