// SPDX-License-Identifier: GPL-3.0-only
//
// The native parts of the app lock: the key derivation (Argon2id of libsodium) and the key of
// the SDK databases (SQLite3 Multiple Ciphers). The same logic as MGVault.mm of MegaGlass for
// macOS.

#include "bridge.h"

#include <cstring>
#include <mutex>

#include <sodium.h>
#include <sqlite3.h>

// SQLite3 Multiple Ciphers; sqlite3.h has only the SQLite API.
extern "C" int sqlite3_key_v2(sqlite3* db, const char* zDbName, const void* pKey, int nKey);

namespace {

constexpr size_t keyBytes = 32;
constexpr char rawPrefix[] = "raw:bin:";
constexpr size_t rawPrefixBytes = sizeof(rawPrefix) - 1;

std::mutex vaultMutex;
// Refused until the app lock says what applies: no database is made in clear text by accident.
int32_t databaseAccess = MG_DATABASE_REFUSED;
// From sodium_malloc: locked in memory, with guard pages, set to zero when it is freed.
unsigned char* databaseKey = nullptr;

// SQLite calls this for each new connection, before it reads a page.
int keyDatabase(sqlite3* db, char**, const void*)
{
    std::lock_guard<std::mutex> lock(vaultMutex);
    switch (databaseAccess)
    {
        case MG_DATABASE_PLAIN:
            return SQLITE_OK;
        case MG_DATABASE_KEYED:
        {
            if (!databaseKey) return SQLITE_AUTH;
            // "raw:bin:" gives the key bytes to the cipher with no password derivation.
            unsigned char raw[rawPrefixBytes + keyBytes];
            std::memcpy(raw, rawPrefix, rawPrefixBytes);
            std::memcpy(raw + rawPrefixBytes, databaseKey, keyBytes);
            int result = sqlite3_key_v2(db, "main", raw, static_cast<int>(sizeof(raw)));
            sodium_memzero(raw, sizeof(raw));
            return result;
        }
        default:
            return SQLITE_AUTH;
    }
}

bool prepare()
{
    static bool ready = false;
    static std::once_flag once;
    std::call_once(once, [] {
        if (sodium_init() < 0) return;
        ready = sqlite3_auto_extension(reinterpret_cast<void (*)(void)>(keyDatabase)) == SQLITE_OK;
    });
    return ready;
}

} // namespace

namespace megaglass {

void prepareVault() { prepare(); }

} // namespace megaglass

extern "C" {

MG_API int32_t mg_vault_argon2id(uint8_t* key, int32_t keyLength, const uint8_t* password, int32_t passwordLength,
                                 const uint8_t* salt, uint64_t operations, uint64_t memoryBytes)
{
    if (!prepare() || !key || !password || !salt || passwordLength < 0) return 0;
    if (keyLength < static_cast<int32_t>(crypto_pwhash_BYTES_MIN) || keyLength > 64) return 0;
    if (operations < crypto_pwhash_OPSLIMIT_MIN || operations > crypto_pwhash_OPSLIMIT_MAX) return 0;
    if (memoryBytes < crypto_pwhash_MEMLIMIT_MIN || memoryBytes > crypto_pwhash_MEMLIMIT_MAX) return 0;

    int result = crypto_pwhash(key, static_cast<unsigned long long>(keyLength),
                               reinterpret_cast<const char*>(password), static_cast<unsigned long long>(passwordLength),
                               salt, operations, static_cast<size_t>(memoryBytes), crypto_pwhash_ALG_ARGON2ID13);
    if (result != 0)
    {
        sodium_memzero(key, static_cast<size_t>(keyLength));
        return 0;
    }
    return 1;
}

MG_API int32_t mg_vault_set_database_access(int32_t access, const uint8_t* key, int32_t keyLength)
{
    bool prepared = prepare();
    std::lock_guard<std::mutex> lock(vaultMutex);
    if (databaseKey)
    {
        sodium_free(databaseKey);
        databaseKey = nullptr;
    }
    databaseAccess = MG_DATABASE_REFUSED;
    if (!prepared) return 0;
    switch (access)
    {
        case MG_DATABASE_PLAIN:
            databaseAccess = MG_DATABASE_PLAIN;
            return 1;
        case MG_DATABASE_KEYED:
            if (!key || keyLength != static_cast<int32_t>(keyBytes)) return 0;
            databaseKey = static_cast<unsigned char*>(sodium_malloc(keyBytes));
            if (!databaseKey) return 0;
            std::memcpy(databaseKey, key, keyBytes);
            databaseAccess = MG_DATABASE_KEYED;
            return 1;
        default:
            return access == MG_DATABASE_REFUSED ? 1 : 0;
    }
}

MG_API int32_t mg_vault_database_access(void)
{
    std::lock_guard<std::mutex> lock(vaultMutex);
    return databaseAccess;
}

} // extern "C"
