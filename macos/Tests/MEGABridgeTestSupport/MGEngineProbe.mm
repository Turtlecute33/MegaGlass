#import "MGEngineProbe.h"
#import "MEGASdk.h"
#import "MEGASdk+init.h"

#include "megaapi.h"

using namespace mega;

@interface MEGASdk (MGEngineProbe)
// patches/mega-sdk-engine-delete-off-thread.patch
- (void)setKeptWithEngine:(nullable id)object;
@end

/// Runs a block when the engine releases it: after the engine is deleted.
@interface MGDeletionProbe : NSObject
@property (nonatomic, copy) void (^onRelease)(void);
@end
@implementation MGDeletionProbe
- (void)dealloc { if (_onRelease) _onRelease(); }
@end

namespace {

class LastReferenceListener final : public MegaRequestListener
{
public:
    LastReferenceListener(MEGASdk *sdk, dispatch_semaphore_t start, BOOL *wasLast)
        : mSdk(sdk), mStart(start), mWasLast(wasLast) {}

    void onRequestFinish(MegaApi *, MegaRequest *, MegaError *) override
    {
        // The caller has released its reference: this one is the last.
        dispatch_semaphore_wait(mStart, DISPATCH_TIME_FOREVER);
        __weak MEGASdk *weak = mSdk;
        mSdk = nil;
        *mWasLast = weak == nil;
        delete this;
    }

private:
    MEGASdk *mSdk;
    dispatch_semaphore_t mStart;
    BOOL *mWasLast;
};

} // namespace

void MGReleaseEngineOnItsThread(NSString *basePath, void (NS_SWIFT_SENDABLE ^done)(BOOL wasLast))
{
    dispatch_semaphore_t start = dispatch_semaphore_create(0);
    BOOL *wasLast = new BOOL(NO);
    @autoreleasepool {
        MEGASdk *sdk = [[MEGASdk alloc] initWithAppKey:@"" userAgent:@"MegaGlassTests" basePath:basePath];
        MGDeletionProbe *probe = [[MGDeletionProbe alloc] init];
        void (^finished)(BOOL) = [done copy];
        probe.onRelease = ^{
            BOOL value = *wasLast;
            delete wasLast;
            finished(value);
        };
        [sdk setKeptWithEngine:probe];
        [sdk getCPtr]->localLogout(new LastReferenceListener(sdk, start, wasLast));
        sdk = nil;
    }
    dispatch_semaphore_signal(start);
}
