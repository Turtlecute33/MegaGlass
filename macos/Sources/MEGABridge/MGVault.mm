#import "MEGABridge.h"

#include <mutex>
#include <sodium.h>
#include <sqlite3.h>

// SQLite3 Multiple Ciphers; sqlite3.h has only the SQLite API.
extern "C" int sqlite3_key_v2(sqlite3 *db, const char *zDbName, const void *pKey, int nKey);

namespace {

constexpr size_t kKeyBytes = 32;
constexpr char kRawPrefix[] = "raw:bin:";
constexpr size_t kRawPrefixBytes = sizeof(kRawPrefix) - 1;

std::mutex gMutex;
// Refused until the app lock says what applies: no database is made in clear text by accident.
MGDatabaseAccess gAccess = MGDatabaseAccessRefused;
// From sodium_malloc: locked in memory, with guard pages, set to zero when it is freed.
unsigned char *gKey = nullptr;

// SQLite calls this for each new connection, before it reads a page.
int MGKeyDatabase(sqlite3 *db, char **, const void *)
{
    std::lock_guard<std::mutex> lock(gMutex);
    switch (gAccess)
    {
        case MGDatabaseAccessPlain:
            return SQLITE_OK;
        case MGDatabaseAccessKeyed:
        {
            if (!gKey) return SQLITE_AUTH;
            // "raw:bin:" gives the key bytes to the cipher with no password derivation.
            unsigned char raw[kRawPrefixBytes + kKeyBytes];
            memcpy(raw, kRawPrefix, kRawPrefixBytes);
            memcpy(raw + kRawPrefixBytes, gKey, kKeyBytes);
            int result = sqlite3_key_v2(db, "main", raw, (int)sizeof(raw));
            sodium_memzero(raw, sizeof(raw));
            return result;
        }
        default:
            return SQLITE_AUTH;
    }
}

bool MGPrepare()
{
    static bool ready = false;
    static std::once_flag once;
    std::call_once(once, [] {
        if (sodium_init() < 0) return;
        ready = sqlite3_auto_extension((void (*)(void))MGKeyDatabase) == SQLITE_OK;
    });
    return ready;
}

} // namespace

@implementation MGVault

+ (BOOL)argon2idKey:(void *)key
             length:(NSUInteger)length
           password:(const void *)password
     passwordLength:(NSUInteger)passwordLength
               salt:(NSData *)salt
         operations:(uint64_t)operations
        memoryBytes:(uint64_t)memoryBytes
{
    if (!MGPrepare() || !key || !password) return NO;
    if (salt.length != crypto_pwhash_SALTBYTES) return NO;
    if (length < crypto_pwhash_BYTES_MIN || length > 64) return NO;
    if (operations < crypto_pwhash_OPSLIMIT_MIN || operations > crypto_pwhash_OPSLIMIT_MAX) return NO;
    if (memoryBytes < crypto_pwhash_MEMLIMIT_MIN || memoryBytes > crypto_pwhash_MEMLIMIT_MAX) return NO;

    int result = crypto_pwhash((unsigned char *)key, length, (const char *)password, passwordLength,
                               (const unsigned char *)salt.bytes,
                               operations, (size_t)memoryBytes, crypto_pwhash_ALG_ARGON2ID13);
    if (result != 0)
    {
        sodium_memzero(key, length);
        return NO;
    }
    return YES;
}

+ (BOOL)setDatabaseAccess:(MGDatabaseAccess)access key:(const void *)key length:(NSUInteger)length
{
    BOOL prepared = MGPrepare();
    std::lock_guard<std::mutex> lock(gMutex);
    if (gKey)
    {
        sodium_free(gKey);
        gKey = nullptr;
    }
    gAccess = MGDatabaseAccessRefused;
    if (!prepared) return NO;
    switch (access)
    {
        case MGDatabaseAccessPlain:
            gAccess = MGDatabaseAccessPlain;
            return YES;
        case MGDatabaseAccessKeyed:
            if (!key || length != kKeyBytes) return NO;
            gKey = (unsigned char *)sodium_malloc(kKeyBytes);
            if (!gKey) return NO;
            memcpy(gKey, key, kKeyBytes);
            gAccess = MGDatabaseAccessKeyed;
            return YES;
        default:
            return access == MGDatabaseAccessRefused;
    }
}

+ (MGDatabaseAccess)databaseAccess
{
    std::lock_guard<std::mutex> lock(gMutex);
    return gAccess;
}

+ (void)prepare
{
    MGPrepare();
}

+ (void)zero:(void *)bytes length:(NSUInteger)length
{
    if (bytes && length > 0) sodium_memzero(bytes, length);
}

@end
