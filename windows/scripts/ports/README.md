# Native security updates

The curl, OpenSSL, libsodium, and zlib overlay ports are copied from Microsoft vcpkg commit
`357b1a6f8343064ca982a20771e420fcecfe7efc` (MIT license), the same ports as in MegaGlass for macOS
and Android. They select curl 8.23.0, OpenSSL 3.6.5#1, libsodium 1.0.22#1, and zlib 1.3.2#2, with
the upstream download checksums and patches. The other dependencies (Crypto++ 8.9 with MEGA's
patch, ICU 74.2 with MEGA's data filter, libuv, SQLite, Zstandard) stay pinned by the MEGA SDK
manifest baseline and its overlay ports.

The SDK's original baseline selected curl 8.14.1, which has subsequently published security
advisories. curl 8.23.0 uses OpenSSL 3.6.5 for TLS (TLS 1.3 too). The SDK authenticates the MEGA
API by its pinned public key (`CURLOPT_PINNEDPUBLICKEY`, which OpenSSL supports); transfer
connections carry end-to-end encrypted data and are not certificate-checked. The triplet
(`scripts/triplets/x64-windows-megaglass.cmake`) builds static libraries with the static CRT and
turns off the curl protocols other than HTTP and WebSocket.

`scripts/build-deps.ps1` puts these ports before the SDK ports, checks the installed versions,
and rebuilds when a port, the triplet or the script changes. These are pinned versions: they do
not update by themselves. When a version or a library changes, run `scripts/make-notices.py` to
write THIRD-PARTY-NOTICES.txt again (the license texts come from
`Vendor/vcpkg/installed/x64-windows-megaglass/share/<port>/copyright`).

Sources: [vcpkg revision](https://github.com/microsoft/vcpkg/tree/357b1a6f8343064ca982a20771e420fcecfe7efc/ports),
[curl advisories](https://curl.se/docs/vuln-8.23.0.html),
[OpenSSL advisories](https://www.openssl-library.org/news/vulnerabilities/index.html),
[libsodium releases](https://github.com/jedisct1/libsodium/releases), and
[zlib releases](https://zlib.net/).
