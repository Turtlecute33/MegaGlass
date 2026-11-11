# SPDX-License-Identifier: GPL-3.0-only
#
# MegaGlass.Native.dll: the MEGA SDK (built from Vendor/mega-sdk) and the flat C interface of
# include/megaglass.h for the C# app. scripts/build-native.ps1 configures it with the vcpkg
# toolchain of Vendor/vcpkg and the x64-windows-megaglass triplet (scripts/build-deps.ps1).
cmake_minimum_required(VERSION 3.20)

project(MegaGlassNative LANGUAGES C CXX)

if(NOT MSVC)
    message(FATAL_ERROR "MegaGlass.Native builds with MSVC (Visual Studio 2022 or its Build Tools).")
endif()

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
# The static CRT, as the triplet: the DLL needs no Visual C++ Redistributable.
set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")

get_filename_component(MEGAGLASS_ROOT "${CMAKE_CURRENT_SOURCE_DIR}/.." ABSOLUTE)
file(TO_NATIVE_PATH "${MEGAGLASS_ROOT}/" MEGAGLASS_ROOT_NATIVE)
# The SDK log macros put __FILE__ in the binary: no build-machine path in it.
add_compile_options("/d1trimfile:${MEGAGLASS_ROOT_NATIVE}")

# SDK options. The SDK uses find_package for its dependencies when VCPKG_ROOT is set.
set(VCPKG_ROOT "${MEGAGLASS_ROOT}/Vendor/vcpkg" CACHE PATH "" FORCE)
set(ENABLE_SYNC ON CACHE BOOL "" FORCE)
set(ENABLE_CHAT OFF CACHE BOOL "" FORCE)
set(USE_OPENSSL ON CACHE BOOL "" FORCE)
set(USE_LIBUV ON CACHE BOOL "" FORCE)            # the local streaming server
set(USE_FREEIMAGE OFF CACHE BOOL "" FORCE)       # thumbnails: src/gfx_windows.cpp
set(USE_FFMPEG OFF CACHE BOOL "" FORCE)
set(USE_PDFIUM OFF CACHE BOOL "" FORCE)
set(USE_READLINE OFF CACHE BOOL "" FORCE)
set(ENABLE_ISOLATED_GFX OFF CACHE BOOL "" FORCE)
set(ENABLE_MEDIA_FILE_METADATA OFF CACHE BOOL "" FORCE)
set(ENABLE_DRIVE_NOTIFICATIONS OFF CACHE BOOL "" FORCE)
set(ENABLE_QT_BINDINGS OFF CACHE BOOL "" FORCE)
set(ENABLE_JAVA_BINDINGS OFF CACHE BOOL "" FORCE)
set(ENABLE_SDKLIB_EXAMPLES OFF CACHE BOOL "" FORCE)
set(ENABLE_SDKLIB_TESTS OFF CACHE BOOL "" FORCE)
set(ENABLE_SDKLIB_WERROR OFF CACHE BOOL "" FORCE)

add_subdirectory("${MEGAGLASS_ROOT}/Vendor/mega-sdk" sdk EXCLUDE_FROM_ALL)

add_library(MegaGlass.Native SHARED
    include/megaglass.h
    src/bridge.h
    src/gfx.h
    src/gfx_windows.cpp
    src/megaglass.cpp
    src/version.rc
)
target_include_directories(MegaGlass.Native PUBLIC include)
target_compile_definitions(MegaGlass.Native PRIVATE MEGAGLASS_NATIVE_BUILD UNICODE _UNICODE NOMINMAX)
target_compile_options(MegaGlass.Native PRIVATE /W4 /permissive- /Zc:__cplusplus /EHsc /bigobj /guard:cf)
target_link_options(MegaGlass.Native PRIVATE /guard:cf /DYNAMICBASE /HIGHENTROPYVA /NXCOMPAT /CETCOMPAT
                    $<$<CONFIG:Release>:/OPT:REF /OPT:ICF /DEBUG:FULL>)
# Media Foundation (video thumbnails only) is not part of the Windows N and KN editions without
# the Media Feature Pack. Its DLLs load at the first use (src/gfx_windows.cpp checks for them),
# not with MegaGlass.Native.dll: with a normal import the app could not start on those editions.
target_link_options(MegaGlass.Native PRIVATE /DELAYLOAD:mfplat.dll /DELAYLOAD:mfreadwrite.dll)
target_link_libraries(MegaGlass.Native PRIVATE
    MEGA::SDKlib
    windowscodecs mfplat mfreadwrite mfuuid propsys shlwapi shcore ole32 windowsapp delayimp)
set_target_properties(MegaGlass.Native PROPERTIES OUTPUT_NAME "MegaGlass.Native")
