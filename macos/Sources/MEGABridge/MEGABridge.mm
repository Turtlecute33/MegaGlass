#import "MEGABridge.h"
#import "MEGASdk+init.h"
#import "MEGANode+init.h"
#import "MEGATransfer+init.h"
#import "MGGfxProcessor.h"
#import <SystemConfiguration/SystemConfiguration.h>

#include "megaapi.h"
#include <chrono>
#include <cryptopp/aes.h>
#include <cryptopp/cpu.h>
#include <cryptopp/cbcmac.h>
#include <cryptopp/modes.h>
#include <memory>
#include <string>
#include <vector>

using namespace mega;

@interface MEGASdk (MGBridgePrivate)
- (void)setMegaApi:(nullable MegaApi *)megaApi;
// patches/mega-sdk-engine-delete-off-thread.patch: released after the engine is deleted.
- (void)setKeptWithEngine:(nullable id)object;
@end

// The engine keeps a raw pointer to the processor, so the processor goes with the engine
// (keptWithEngine), on the background queue that deletes it. Each engine gets its own mutable
// graphics processor; SDK graphics threads must never share a bitmap or output buffer with
// another engine.
@interface MGGraphicsOwner : NSObject {
@public
    std::unique_ptr<MGGfxProcessor> processor;
}
@end
@implementation MGGraphicsOwner
- (instancetype)init {
    if ((self = [super init])) processor = std::make_unique<MGGfxProcessor>();
    return self;
}
@end

namespace {

/// One-shot request listener that runs a block and deletes itself.
class BlockRequestListener final : public MegaRequestListener
{
public:
    explicit BlockRequestListener(void (^block)(MegaRequest *, MegaError *)) : mBlock([block copy]) {}

    void onRequestFinish(MegaApi *, MegaRequest *request, MegaError *error) override
    {
        mBlock(request, error);
        delete this;
    }

private:
    void (^mBlock)(MegaRequest *, MegaError *);
};

NSString *string(const char *value)
{
    return value ? [NSString stringWithUTF8String:value] ?: @"" : @"";
}

/// For SDK strings that the caller owns (delete[]).
NSString *ownedString(const char *value)
{
    std::unique_ptr<const char[]> owned(value);
    return string(value);
}

NSString *(^folderDownloadNameFilter)(NSString *);

std::string folderDownloadName(const std::string &name)
{
    @autoreleasepool {
        // A name that is not valid UTF-8 is read as Latin-1: the filter must always run.
        NSString *value = [[NSString alloc] initWithBytes:name.data() length:name.size() encoding:NSUTF8StringEncoding]
            ?: [[NSString alloc] initWithBytes:name.data() length:name.size() encoding:NSISOLatin1StringEncoding];
        NSString *filtered = value ? folderDownloadNameFilter(value) : nil;
        return filtered.length ? std::string(filtered.UTF8String) : std::string("Untitled");
    }
}

MegaRequestListener *completionListener(MGRequestCompletion completion)
{
    MGRequestCompletion done = [completion copy];
    return new BlockRequestListener(^(MegaRequest *request, MegaError *error) {
        NSInteger code = error->getErrorCode();
        int syncError = error->getSyncError();
        NSString *message = syncError != MegaSync::NO_SYNC_ERROR
            ? ownedString(MegaSync::getMegaSyncErrorCode(syncError))
            : (code == MegaError::API_OK ? nil : string(error->getErrorString()));
        dispatch_async(dispatch_get_main_queue(), ^{
            done(code, message);
        });
    });
}

} // namespace

#pragma mark - MEGASdk (MGBridge)

@implementation MEGASdk (MGBridge)

+ (MEGASdk *)mg_sdkWithUserAgent:(NSString *)userAgent
                        basePath:(NSString *)basePath
                   workerThreads:(NSUInteger)workerThreads
                uploadThumbnails:(BOOL)uploadThumbnails
{
    // Before the engine exists: it must not open a database without the app lock decision.
    [MGVault prepare];
    MEGASdk *sdk = [[MEGASdk alloc] initWithAppKey:@"" userAgent:userAgent basePath:basePath];
    if (!sdk) return nil;

    // The bindings create the engine with one worker thread and no graphics provider.
    // Replace it before any listener or session is attached.
    std::unique_ptr<MegaGfxProvider> provider;
    if (uploadThumbnails)
    {
        // The engine keeps a raw pointer to the processor for its whole life.
        MGGraphicsOwner *owner = [[MGGraphicsOwner alloc] init];
        [sdk setKeptWithEngine:owner];
        provider.reset(MegaGfxProvider::createExternalInstance(owner->processor.get()));
    }
    MegaApi *stock = [sdk getCPtr];
    MegaApi *api = new MegaApi(nullptr,
                               provider.get(),
                               basePath.UTF8String,
                               userAgent.UTF8String,
                               (unsigned)MIN(MAX(workerThreads, 1), 8),
                               MegaApi::CLIENT_TYPE_DEFAULT);
    // The engine keeps the parts of streamed media on disk, and by default it never removes
    // them. With a threshold, it removes the files that were not read for 3 days (its default
    // age). The first check comes a minute after login, not 30 minutes: also in a short session.
    std::unique_ptr<MegaFileServiceReclaimOptions> reclaim(api->fileServiceGetReclaimOptions());
    reclaim->setReclaimThreshold(0);
    reclaim->setReclaimTarget(0);
    reclaim->setDelay(60);
    api->fileServiceSetReclaimOptions(reclaim.get());
    [sdk setMegaApi:api];
    delete stock;
    return sdk;
}

- (void)mg_clearStreamCache
{
    MegaApi *api = [self getCPtr];
    if (!api) return;
    std::unique_ptr<MegaFileServiceReclaimOptions> all(MegaFileServiceReclaimOptions::create());
    all->setAgeThreshold(0);
    all->setReclaimThreshold(0);
    all->setReclaimTarget(0);
    api->fileServiceReclaim(all.get(), nullptr);
}

- (MEGANode *)mg_vaultNode
{
    MegaApi *api = [self getCPtr];
    MegaNode *node = api ? api->getVaultNode() : nullptr;
    return node ? [[MEGANode alloc] initWithMegaNode:node cMemoryOwn:YES] : nil;
}

- (NSInteger)mg_currentDownloadSpeed
{
    MegaApi *api = [self getCPtr];
    return api ? api->getCurrentDownloadSpeed() : 0;
}

- (NSInteger)mg_currentUploadSpeed
{
    MegaApi *api = [self getCPtr];
    return api ? api->getCurrentUploadSpeed() : 0;
}

- (void)mg_setMaxDownloadSpeed:(long long)bytesPerSecond
{
    if (MegaApi *api = [self getCPtr]) api->setMaxDownloadSpeed(bytesPerSecond);
}

- (void)mg_setMaxUploadSpeed:(long long)bytesPerSecond
{
    if (MegaApi *api = [self getCPtr]) api->setMaxUploadSpeed(bytesPerSecond);
}

+ (void)mg_setFolderDownloadNameFilter:(NSString * (NS_SWIFT_SENDABLE ^)(NSString *))filter
{
    // The block first: an engine thread that sees the function also sees the block.
    folderDownloadNameFilter = [filter copy];
    mega::setFolderDownloadNameFilter(folderDownloadName);
}

+ (NSArray<NSString *> *)mg_thumbnailExtensions
{
    MGGfxProcessor processor;
    NSArray<NSString *> *parts = [@(processor.supportedImageFormats()) componentsSeparatedByString:@"."];
    return [parts filteredArrayUsingPredicate:[NSPredicate predicateWithFormat:@"length > 0"]];
}

@end

#pragma mark - Value objects

@implementation MGSyncInfo

- (instancetype)initWithSync:(const MegaSync *)sync
{
    if ((self = [super init]))
    {
        _backupId = sync->getBackupId();
        _remoteHandle = sync->getMegaHandle();
        _name = string(sync->getName());
        _localPath = string(sync->getLocalFolder());
        _remotePath = string(sync->getLastKnownMegaFolder());
        _type = (MGSyncType)sync->getType();
        _runState = (MGSyncRunState)sync->getRunState();
        _error = sync->getError();
        _errorDescription = _error ? ownedString(MegaSync::getMegaSyncErrorCode(sync->getError())) : @"";
    }
    return self;
}

@end

@implementation MGSyncStats

- (instancetype)initWithStats:(const MegaSyncStats *)stats
{
    if ((self = [super init]))
    {
        _backupId = stats->getBackupId();
        _scanning = stats->isScanning();
        _syncing = stats->isSyncing();
        _uploadCount = stats->getUploadCount();
        _downloadCount = stats->getDownloadCount();
    }
    return self;
}

@end

@implementation MGSyncStall

- (instancetype)initWithStall:(const MegaSyncStall *)stall
{
    if ((self = [super init]))
    {
        _reason = stall->reason();
        // path() can be NULL; empty and repeated paths are not listed.
        // pathProblem() is -1 or NoProblem when the path has no problem.
        NSMutableArray<NSNumber *> *problems = [NSMutableArray array];
        NSMutableOrderedSet *local = [NSMutableOrderedSet orderedSet];
        for (unsigned i = 0; i < stall->pathCount(false); i++)
        {
            if (const char *path = stall->path(false, (int)i); path && *path) [local addObject:string(path)];
            if (int problem = stall->pathProblem(false, (int)i); problem > 0) [problems addObject:@(problem)];
        }
        NSMutableOrderedSet *cloud = [NSMutableOrderedSet orderedSet];
        for (unsigned i = 0; i < stall->pathCount(true); i++)
        {
            if (const char *path = stall->path(true, (int)i); path && *path) [cloud addObject:string(path)];
            if (int problem = stall->pathProblem(true, (int)i); problem > 0) [problems addObject:@(problem)];
        }
        _pathProblems = [problems copy];
        _localPaths = local.array;
        _cloudPaths = cloud.array;
    }
    return self;
}

@end

#pragma mark - MEGATransfer

@implementation MEGATransfer (MGBridge)

- (BOOL)mg_isSyncTransfer
{
    MegaTransfer *transfer = [self getCPtr];
    return transfer && (transfer->isSyncTransfer() || transfer->isBackupTransfer());
}

@end

#pragma mark - MGSyncController

@class MGSyncController;

namespace {

/// Forwards the sync callbacks to the controller delegate on the main queue.
/// The SDK sends many other events to a MegaListener; the defaults ignore them.
class SyncListener final : public MegaListener
{
public:
    explicit SyncListener(MGSyncController *controller) : mController(controller) {}

    void onSyncAdded(MegaApi *, MegaSync *) override { syncsChanged(); }
    void onSyncDeleted(MegaApi *, MegaSync *) override { syncsChanged(); }
    void onSyncStateChanged(MegaApi *, MegaSync *) override { syncsChanged(); }
    void onSyncRemoteRootChanged(MegaApi *, MegaSync *) override { syncsChanged(); }

    void onSyncStatsUpdated(MegaApi *, MegaSyncStats *stats) override
    {
        MGSyncStats *value = [[MGSyncStats alloc] initWithStats:stats];
        __weak MGSyncController *controller = mController;
        dispatch_async(dispatch_get_main_queue(), ^{
            [controller.delegate syncControllerDidUpdateStats:value];
        });
    }

    void onGlobalSyncStateChanged(MegaApi *) override
    {
        __weak MGSyncController *controller = mController;
        dispatch_async(dispatch_get_main_queue(), ^{
            [controller.delegate syncControllerDidChangeGlobalState];
        });
    }

private:
    void syncsChanged()
    {
        __weak MGSyncController *controller = mController;
        dispatch_async(dispatch_get_main_queue(), ^{
            [controller.delegate syncControllerDidChangeSyncs];
        });
    }

    __weak MGSyncController *mController;
};

} // namespace

@implementation MGSyncController
{
    MEGASdk *_sdk;
    std::unique_ptr<SyncListener> _listener;
}

- (instancetype)initWithSdk:(MEGASdk *)sdk
{
    if ((self = [super init]))
    {
        _sdk = sdk;
        _listener = std::make_unique<SyncListener>(self);
        if (MegaApi *api = [sdk getCPtr]) api->addListener(_listener.get());
    }
    return self;
}

- (void)invalidate
{
    self.delegate = nil;
    if (_listener) {
        if (MegaApi *api = [_sdk getCPtr]) api->removeListener(_listener.get());
        _listener.reset();
    }
}

- (void)dealloc
{
    [self invalidate];
}

- (NSArray<MGSyncInfo *> *)syncs
{
    MegaApi *api = [_sdk getCPtr];
    if (!api) return @[];
    std::unique_ptr<MegaSyncList> list(api->getSyncs());
    if (!list) return @[];
    NSMutableArray *result = [NSMutableArray arrayWithCapacity:list->size()];
    for (int i = 0; i < list->size(); i++)
    {
        [result addObject:[[MGSyncInfo alloc] initWithSync:list->get(i)]];
    }
    return result;
}

- (BOOL)isSyncing
{
    MegaApi *api = [_sdk getCPtr];
    return api ? api->isSyncing() : NO;
}

- (BOOL)isStalled
{
    MegaApi *api = [_sdk getCPtr];
    return api ? api->isSyncStalled() : NO;
}

- (void)addSyncOfType:(MGSyncType)type
            localPath:(NSString *)localPath
                 name:(NSString *)name
         remoteHandle:(uint64_t)remoteHandle
           completion:(MGRequestCompletion)completion
{
    MegaApi *api = [_sdk getCPtr];
    if (!api) {
        dispatch_async(dispatch_get_main_queue(), ^{ completion(MegaError::API_EINTERNAL, @"The engine is unavailable."); });
        return;
    }
    MEGASdk *retainedSdk = _sdk;
    MGRequestCompletion done = ^(NSInteger code, NSString *message) {
        (void)[retainedSdk getCPtr];
        completion(code, message);
    };
    std::string local(localPath.fileSystemRepresentation);
    std::string label = name.length ? std::string(name.UTF8String) : std::string();

    void (^startSync)(void) = ^{
        api->syncFolder((MegaSync::SyncType)type,
                        local,
                        label,
                        type == MGSyncTypeBackup ? INVALID_HANDLE : remoteHandle,
                        std::string(),
                        completionListener(done));
    };

    // Backups go to Backups/<device name>/<folder>. The account needs the
    // "My backups" folder attribute first, as in the official clients.
    void (^prepareBackups)(void) = ^{
        if (type != MGSyncTypeBackup)
        {
            startSync();
            return;
        }
        api->getUserAttribute(MegaApi::USER_ATTR_MY_BACKUPS_FOLDER, new BlockRequestListener(^(MegaRequest *, MegaError *error) {
            if (error->getErrorCode() == MegaError::API_OK) { startSync(); return; }
            if (error->getErrorCode() != MegaError::API_ENOENT) {
                NSInteger code = error->getErrorCode();
                NSString *message = string(error->getErrorString());
                dispatch_async(dispatch_get_main_queue(), ^{ done(code, message); });
                return;
            }
            api->setMyBackupsFolder("My backups", new BlockRequestListener(^(MegaRequest *, MegaError *setError) {
                if (setError->getErrorCode() == MegaError::API_OK)
                {
                    startSync();
                }
                else
                {
                    NSString *message = string(setError->getErrorString());
                    NSInteger code = setError->getErrorCode();
                    dispatch_async(dispatch_get_main_queue(), ^{ done(code, message); });
                }
            }));
        }));
    };

    // Syncs and backups need a device name.
    api->getDeviceName(nullptr, new BlockRequestListener(^(MegaRequest *, MegaError *error) {
        if (error->getErrorCode() == MegaError::API_OK) { prepareBackups(); return; }
        if (error->getErrorCode() != MegaError::API_ENOENT) {
            NSInteger code = error->getErrorCode();
            NSString *message = string(error->getErrorString());
            dispatch_async(dispatch_get_main_queue(), ^{ done(code, message); });
            return;
        }
        // The SDK thread waits here: read the computer name, with no network name lookup (NSHost).
        NSString *deviceName = CFBridgingRelease(SCDynamicStoreCopyComputerName(NULL, NULL)) ?: @"Mac";
        api->setDeviceName(nullptr, deviceName.UTF8String, new BlockRequestListener(^(MegaRequest *, MegaError *error) {
            if (error->getErrorCode() == MegaError::API_OK) { prepareBackups(); return; }
            NSInteger code = error->getErrorCode();
            NSString *message = string(error->getErrorString());
            dispatch_async(dispatch_get_main_queue(), ^{ done(code, message); });
        }));
    }));
}

- (void)removeSync:(uint64_t)backupId completion:(MGRequestCompletion)completion
{
    if (MegaApi *api = [_sdk getCPtr]) api->removeSync(backupId, completionListener(completion));
    else dispatch_async(dispatch_get_main_queue(), ^{ completion(MegaError::API_EINTERNAL, @"The engine is unavailable."); });
}

- (void)setSync:(uint64_t)backupId running:(BOOL)running completion:(MGRequestCompletion)completion
{
    if (MegaApi *api = [_sdk getCPtr])
    {
        api->setSyncRunState(backupId,
                             running ? MegaSync::RUNSTATE_RUNNING : MegaSync::RUNSTATE_SUSPENDED,
                             completionListener(completion));
    }
    else dispatch_async(dispatch_get_main_queue(), ^{ completion(MegaError::API_EINTERNAL, @"The engine is unavailable."); });
}

- (void)rescanSync:(uint64_t)backupId
{
    if (MegaApi *api = [_sdk getCPtr]) api->rescanSync(backupId, false);
}

- (void)fetchStallsWithCompletion:(void (^)(NSArray<MGSyncStall *> *))completion
{
    MegaApi *api = [_sdk getCPtr];
    if (!api) { dispatch_async(dispatch_get_main_queue(), ^{ completion(@[]); }); return; }
    void (^done)(NSArray<MGSyncStall *> *) = [completion copy];
    api->getMegaSyncStallList(new BlockRequestListener(^(MegaRequest *request, MegaError *) {
        NSMutableArray *stalls = [NSMutableArray array];
        if (MegaSyncStallList *list = request->getMegaSyncStallList())
        {
            for (size_t i = 0; i < list->size(); i++)
            {
                [stalls addObject:[[MGSyncStall alloc] initWithStall:list->get(i)]];
            }
        }
        dispatch_async(dispatch_get_main_queue(), ^{
            done(stalls);
        });
    }));
}

@end

#pragma mark - MGDiagnostics

@implementation MGDiagnostics

+ (BOOL)hasHardwareAES
{
    return CryptoPP::HasAES();
}

+ (double)aesCTRThroughputWithMegabytes:(NSUInteger)megabytes
{
    std::vector<CryptoPP::byte> key(16, 0x42), iv(16, 0x24), buffer(1 << 20, 0x5a);
    CryptoPP::CTR_Mode<CryptoPP::AES>::Encryption cipher(key.data(), key.size(), iv.data());
    auto start = std::chrono::steady_clock::now();
    for (NSUInteger i = 0; i < megabytes; i++)
    {
        cipher.ProcessData(buffer.data(), buffer.data(), buffer.size());
    }
    std::chrono::duration<double> elapsed = std::chrono::steady_clock::now() - start;
    return megabytes / elapsed.count();
}

+ (double)cbcMACThroughputWithMegabytes:(NSUInteger)megabytes
{
    std::vector<CryptoPP::byte> key(16, 0x42), buffer(1 << 20, 0x5a), digest(16);
    CryptoPP::CBC_MAC<CryptoPP::AES> mac(key.data(), key.size());
    auto start = std::chrono::steady_clock::now();
    for (NSUInteger i = 0; i < megabytes; i++)
    {
        mac.Update(buffer.data(), buffer.size());
    }
    mac.Final(digest.data());
    std::chrono::duration<double> elapsed = std::chrono::steady_clock::now() - start;
    return megabytes / elapsed.count();
}

@end
