# Same as the SDK x64-windows-mega triplet, with three changes:
#  - release only (the app links only the release libraries);
#  - static CRT: MegaGlass.Native.dll carries its runtime, so the app needs no
#    Visual C++ Redistributable;
#  - the Visual Studio of the build machine (Build Tools are enough), found by vcpkg.
set(VCPKG_TARGET_ARCHITECTURE x64)
set(VCPKG_CRT_LINKAGE static)
set(VCPKG_LIBRARY_LINKAGE static)
set(VCPKG_BUILD_TYPE release)

# Windows 10 1809 is the oldest Windows that the app supports (Windows App SDK).
set(VCPKG_C_FLAGS "/D_WIN32_WINNT=0x0A00 /DWINVER=0x0A00")
set(VCPKG_CXX_FLAGS "/D_WIN32_WINNT=0x0A00 /DWINVER=0x0A00")

# HTTP and WebSocket only. The curl port has no switch for this, and the SDK does not limit the
# protocols of a URL. vcpkg_cmake_configure adds these options after the options of the port.
if(PORT STREQUAL "curl")
    set(VCPKG_CMAKE_CONFIGURE_OPTIONS
        -DCURL_DISABLE_DICT=ON -DCURL_DISABLE_FILE=ON -DCURL_DISABLE_FTP=ON
        -DCURL_DISABLE_GOPHER=ON -DCURL_DISABLE_IMAP=ON -DCURL_DISABLE_IPFS=ON
        -DCURL_DISABLE_MQTT=ON -DCURL_DISABLE_POP3=ON -DCURL_DISABLE_RTSP=ON
        -DCURL_DISABLE_SMTP=ON -DCURL_DISABLE_TELNET=ON -DCURL_DISABLE_TFTP=ON
        -DCURL_DISABLE_LDAP=ON -DCURL_DISABLE_LDAPS=ON -DCURL_DISABLE_SMB=ON)
endif()
