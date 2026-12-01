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

# SQLite3 Multiple Ciphers (Vendor/sqlite3mc, from scripts/bootstrap.ps1) in the place of the
# SQLite of vcpkg: the app lock encrypts the SDK databases, which keep file names in clear
# text. Only the ChaCha20-Poly1305 cipher; temporary data never goes to a file.
set(SQLITE3MC_DIR "${MEGAGLASS_ROOT}/Vendor/sqlite3mc")
if(NOT EXISTS "${SQLITE3MC_DIR}/sqlite3mc_amalgamation.c")
    message(FATAL_ERROR "Vendor/sqlite3mc is missing. Run scripts/bootstrap.ps1.")
endif()
add_library(megaglass_sqlite3mc STATIC "${SQLITE3MC_DIR}/sqlite3mc_amalgamation.c")
target_include_directories(megaglass_sqlite3mc PUBLIC "${SQLITE3MC_DIR}/include")
target_compile_definitions(megaglass_sqlite3mc PRIVATE
    SQLITE_THREADSAFE=1
    SQLITE_TEMP_STORE=3
    SQLITE_OMIT_LOAD_EXTENSION
    HAVE_CIPHER_AES_128_CBC=0
    HAVE_CIPHER_AES_256_CBC=0
    HAVE_CIPHER_SQLCIPHER=0
    HAVE_CIPHER_RC4=0
    HAVE_CIPHER_ASCON128=0
    HAVE_CIPHER_AEGIS=0)
# The ChaCha20 and Poly1305 code inside SQLite3 Multiple Ciphers comes from libsodium and keeps
# its global names. The DLL also links libsodium, so these names get a prefix: each library
# must call its own code. A name that is missing here stops the link with LNK2005.
foreach(symbol IN ITEMS
        crypto_onetimeauth_poly1305_donna_implementation
        crypto_onetimeauth_poly1305_sse2_implementation
        crypto_stream_chacha20_dolbeau_avx2_implementation
        crypto_stream_chacha20_dolbeau_avx512_implementation
        crypto_stream_chacha20_dolbeau_neon_implementation
        crypto_stream_chacha20_dolbeau_ssse3_implementation
        crypto_stream_chacha20_ietf_ext
        crypto_stream_chacha20_ietf_ext_xor_ic
        crypto_stream_chacha20_ietf_xor_ic
        crypto_stream_chacha20_pick_best_implementation
        crypto_stream_chacha20_ref_implementation
        crypto_stream_chacha20_xor_ic)
    target_compile_definitions(megaglass_sqlite3mc PRIVATE "${symbol}=sqlite3mc_${symbol}")
endforeach()
target_compile_options(megaglass_sqlite3mc PRIVATE /W0)
add_library(unofficial::sqlite3::sqlite3 ALIAS megaglass_sqlite3mc)
# find_package(unofficial-sqlite3) of the SDK finds native/cmake, not a vcpkg package.
set(unofficial-sqlite3_DIR "${CMAKE_CURRENT_SOURCE_DIR}/cmake" CACHE PATH "" FORCE)

add_subdirectory("${MEGAGLASS_ROOT}/Vendor/mega-sdk" sdk EXCLUDE_FROM_ALL)

add_library(MegaGlass.Native SHARED
    include/megaglass.h
    src/bridge.h
    src/gfx.h
    src/gfx_windows.cpp
    src/megaglass.cpp
    src/vault.cpp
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
# Named here too: src/vault.cpp calls libsodium (Argon2id) and SQLite itself.
find_package(unofficial-sodium REQUIRED)
target_link_libraries(MegaGlass.Native PRIVATE
    MEGA::SDKlib
    unofficial-sodium::sodium
    megaglass_sqlite3mc
    windowscodecs mfplat mfreadwrite mfuuid propsys shlwapi shcore ole32 windowsapp delayimp)
set_target_properties(MegaGlass.Native PROPERTIES OUTPUT_NAME "MegaGlass.Native")
