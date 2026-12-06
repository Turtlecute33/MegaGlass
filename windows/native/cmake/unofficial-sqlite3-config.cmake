# SPDX-License-Identifier: GPL-3.0-only
#
# The MEGA SDK asks for the SQLite of vcpkg with find_package(unofficial-sqlite3). MegaGlass
# gives it SQLite3 Multiple Ciphers: native/CMakeLists.txt builds that library and makes the
# target unofficial::sqlite3::sqlite3 before it adds the SDK.
if(NOT TARGET unofficial::sqlite3::sqlite3)
    message(FATAL_ERROR "native/CMakeLists.txt must make the target unofficial::sqlite3::sqlite3 before the MEGA SDK.")
endif()
set(unofficial-sqlite3_FOUND TRUE)
