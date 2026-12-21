#import <Foundation/Foundation.h>

NS_ASSUME_NONNULL_BEGIN

/// Test support (the tests only). Makes an engine at `basePath` with no session, and releases
/// its last reference on the engine thread, in the finish callback of a local logout. This is
/// how a link engine stopped the app on 2026-12-21.
/// `done` runs after the engine is deleted. `wasLast` is YES when the reference released on
/// the engine thread was the last one.
FOUNDATION_EXTERN void MGReleaseEngineOnItsThread(NSString *basePath, void (NS_SWIFT_SENDABLE ^done)(BOOL wasLast));

NS_ASSUME_NONNULL_END
