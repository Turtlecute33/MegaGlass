# Native security updates

The curl, OpenSSL, libsodium, and zlib overlay ports are copied from Microsoft vcpkg commit
`357b1a6f8343064ca982a20771e420fcecfe7efc` (MIT license), the same ports as in `android/scripts/ports`.
They select curl 8.23.0, OpenSSL 3.6.5#1, libsodium 1.0.22#1, and zlib 1.3.2#2, with the
upstream download checksums and patches. One change: `openssl/unix/portfile.cmake` sets
ENGINESDIR and MODULESDIR to system folders, so libcrypto does not contain the install folder
of the build machine. The remaining dependencies stay pinned by the SDK manifest baseline.

SQLite is not a port: it is SQLite3 Multiple Ciphers 2.7.1 (SQLite 3.54.1 with page
encryption), for the app lock. `scripts/bootstrap.sh` downloads the release source file,
checks its pinned SHA-256 and puts it in `Vendor/sqlite3mc`. `Package.swift` builds it with only
the ChaCha20-Poly1305 cipher. For an update, change the version and the SHA-256 in
`bootstrap.sh` and the version in `Resources/ThirdPartyNotices.txt`.

The SDK's original baseline selected curl 8.14.1 with Apple Secure Transport. curl 8.14.1 has
subsequently published security advisories, and curl 8.15.0 removed Secure Transport. curl 8.23.0
uses OpenSSL 3.6.5 for TLS (TLS 1.3 too). The SDK authenticates the MEGA API by its pinned public
key (`CURLOPT_PINNEDPUBLICKEY`, which OpenSSL supports); transfer connections carry end-to-end
encrypted data and are not certificate-checked. The triplet (`scripts/triplets`) turns off the
curl protocols other than HTTP and WebSocket, and `scripts/build-deps.sh` checks that libcurl has
none of them.

`scripts/build-deps.sh` puts these ports before the SDK ports, checks the installed versions,
and rebuilds when a port changes. These are pinned versions: they do not update by themselves.
When a version or a library changes, update `Resources/ThirdPartyNotices.txt` (the license texts
are in `Vendor/vcpkg/installed/arm64-osx-megaglass/share/<port>/copyright`).

Sources: [vcpkg revision](https://github.com/microsoft/vcpkg/tree/357b1a6f8343064ca982a20771e420fcecfe7efc/ports),
[curl advisories](https://curl.se/docs/vuln-8.23.0.html),
[OpenSSL advisories](https://www.openssl-library.org/news/vulnerabilities/index.html),
[libsodium releases](https://github.com/jedisct1/libsodium/releases), and
[zlib releases](https://zlib.net/).
