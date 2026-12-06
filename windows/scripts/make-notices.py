# SPDX-License-Identifier: GPL-3.0-only
#
# Writes THIRD-PARTY-NOTICES.txt: the licenses of the software inside MegaGlass for Windows.
# The texts of the native libraries come from their vcpkg copyright files (build-deps.ps1 must
# have run); the SDK's bundled components from the MEGA SDK tree.
import os
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
SHARE = os.path.join(ROOT, "Vendor", "vcpkg", "installed", "x64-windows-megaglass", "share")
SDK = os.path.join(ROOT, "Vendor", "mega-sdk")
RULE = "=" * 78
# The versions of scripts/bootstrap.ps1.
SQLITE3MC_VERSION = "2.7.1"
SQLITE_VERSION = "3.54.1"


def read(*parts):
    with open(os.path.join(*parts), encoding="utf-8", errors="replace") as f:
        return f.read().strip()


def port_version(port):
    for line in read(SHARE, port, "vcpkg.spdx.json").splitlines():
        if '"versionInfo"' in line:
            return line.split(":", 1)[1].strip().strip('",').split('#')[0]
    return ""


def section(title, text):
    return f"{RULE}\n{title}\n{RULE}\n\n{text.strip()}\n\n"


def main():
    version = read(SDK, "include", "mega", "version.h")
    numbers = {}
    for line in version.splitlines():
        for key in ("MEGA_MAJOR_VERSION", "MEGA_MINOR_VERSION", "MEGA_MICRO_VERSION"):
            if line.startswith(f"#define {key}"):
                numbers[key] = line.split()[-1]
    sdk_version = ".".join(numbers.get(k, "?") for k in ("MEGA_MAJOR_VERSION", "MEGA_MINOR_VERSION", "MEGA_MICRO_VERSION"))

    out = [
        "MegaGlass for Windows: third-party notices\n\n"
        "MegaGlass is free software under the GNU General Public License, version 3 (the LICENSE file).\n"
        "Source code: https://github.com/Turtlecute33/MegaGlass-Windows\n\n"
        "MegaGlass contains the software below. Each part has its own license. MegaGlass also uses\n"
        "parts of Windows (Windows Imaging Component, Media Foundation, Windows.Data.Pdf, WebView2\n"
        "Runtime), which are not part of the app.\n\n"
    ]
    out.append(section(f"MEGA SDK {sdk_version} (BSD 2-Clause License)\nhttps://github.com/meganz/sdk", read(SDK, "LICENSE")))
    bundled = [
        ("utf8proc, part of the MEGA SDK (MIT License; Unicode data license)", ("third_party", "utf8proc", "LICENSE")),
        ("ccronexpr, part of the MEGA SDK (Apache License 2.0; full text under OpenSSL below)", ("third_party", "ccronexpr", "LICENSE")),
        ("http-parser, part of the MEGA SDK (MIT License)", ("third_party", "http_parser", "LICENSE-MIT")),
        ("zxcvbn-c, part of the MEGA SDK (MIT License)", ("third_party", "zxcvbn-c", "LICENSE.txt")),
        ("CSV for C++, part of the MEGA SDK (MIT License)", ("third_party", "csv", "LICENSE")),
        ("evt-tls, part of the MEGA SDK (MIT License)", ("third_party", "evt-tls", "LICENSE")),
    ]
    for title, path in bundled:
        full = os.path.join(SDK, *path)
        if os.path.exists(full):
            out.append(section(title, read(full)))
        else:
            print(f"warning: no license file at {full}", file=sys.stderr)

    ports = [
        ("cryptopp", "Crypto++", "Boost Software License 1.0"),
        ("curl", "curl", "curl License"),
        ("openssl", "OpenSSL", "Apache License 2.0"),
        ("libsodium", "libsodium", "ISC License"),
        ("libuv", "libuv", "MIT License"),
        ("icu", "ICU", "Unicode License V3"),
        ("zstd", "Zstandard", "BSD License; dual-licensed BSD or GPLv2, used under the BSD License"),
        ("zlib", "zlib", "zlib License"),
    ]
    for port, name, license_name in ports:
        copyright_file = os.path.join(SHARE, port, "copyright")
        if not os.path.exists(copyright_file):
            print(f"warning: {port} is not installed", file=sys.stderr)
            continue
        text = read(copyright_file)
        out.append(section(f"{name} {port_version(port)} ({license_name})", text))

    mit = (
        "Permission is hereby granted, free of charge, to any person obtaining a copy of this software and\n"
        "associated documentation files (the \"Software\"), to deal in the Software without restriction,\n"
        "including without limitation the rights to use, copy, modify, merge, publish, distribute,\n"
        "sublicense, and/or sell copies of the Software, and to permit persons to whom the Software is\n"
        "furnished to do so, subject to the following conditions:\n\n"
        "The above copyright notice and this permission notice shall be included in all copies or\n"
        "substantial portions of the Software.\n\n"
        "THE SOFTWARE IS PROVIDED \"AS IS\", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT\n"
        "NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND\n"
        "NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES\n"
        "OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN\n"
        "CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE."
    )
    # Not a vcpkg port: scripts/bootstrap.ps1 fetches it, native/CMakeLists.txt builds it.
    out.append(section(
        f"SQLite3 Multiple Ciphers {SQLITE3MC_VERSION} (MIT License), with SQLite {SQLITE_VERSION} (public domain)\n"
        "https://github.com/utelle/SQLite3MultipleCiphers",
        "The app lock encrypts the engine databases with this library. MegaGlass builds only its\n"
        "ChaCha20-Poly1305 cipher. That cipher code comes from libsodium (ISC License, above) and from\n"
        "the sqleet project (public domain). SQLite is in the public domain:\n"
        "https://sqlite.org/copyright.html\n\n"
        f"MIT License\n\nCopyright (c) 2019-2026 Ulrich Telle\n\n{mit}"))

    for title, holder in [
        (".NET runtime (MIT License)\nhttps://github.com/dotnet/runtime", "Copyright (c) .NET Foundation and Contributors"),
        ("Windows App SDK and WinUI 3 (MIT License)\nhttps://github.com/microsoft/WindowsAppSDK", "Copyright (c) Microsoft Corporation."),
        ("C#/WinRT (MIT License)\nhttps://github.com/microsoft/CsWinRT", "Copyright (c) Microsoft Corporation."),
        ("CommunityToolkit.Mvvm (MIT License)\nhttps://github.com/CommunityToolkit/dotnet", "Copyright (c) .NET Foundation and Contributors"),
        ("C++/WinRT (MIT License)\nhttps://github.com/microsoft/cppwinrt", "Copyright (c) Microsoft Corporation."),
    ]:
        out.append(section(title, f"{holder}\n\n{mit}"))
    out.append(section(
        "Microsoft WebView2 SDK (BSD-style license)\nhttps://www.nuget.org/packages/Microsoft.Web.WebView2",
        "Copyright (C) Microsoft Corporation. All rights reserved.\n\n"
        "Redistribution and use in source and binary forms, with or without modification, are permitted\n"
        "provided that the following conditions are met:\n\n"
        "* Redistributions of source code must retain the above copyright notice, this list of conditions\n"
        "  and the following disclaimer.\n"
        "* Redistributions in binary form must reproduce the above copyright notice, this list of\n"
        "  conditions and the following disclaimer in the documentation and/or other materials provided\n"
        "  with the distribution.\n"
        "* The name of Microsoft Corporation, or the names of its contributors may not be used to endorse\n"
        "  or promote products derived from this software without specific prior written permission.\n\n"
        "THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS \"AS IS\" AND ANY EXPRESS OR\n"
        "IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND\n"
        "FITNESS FOR A PARTICULAR PURPOSE ARE DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT OWNER OR\n"
        "CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL\n"
        "DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES; LOSS OF USE,\n"
        "DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER\n"
        "IN CONTRACT, STRICT LIABILITY, OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT\n"
        "OF THE USE OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE."))

    path = os.path.join(ROOT, "THIRD-PARTY-NOTICES.txt")
    with open(path, "w", encoding="utf-8", newline="\r\n") as f:
        f.write("".join(out))
    print("Wrote", path)


if __name__ == "__main__":
    main()
