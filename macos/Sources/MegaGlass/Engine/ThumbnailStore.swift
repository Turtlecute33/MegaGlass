import CoreGraphics
import Foundation
import ImageIO
@preconcurrency import MEGASdk
import UniformTypeIdentifiers

/// Thumbnails (240 px) and previews (1000 px) that MEGA stores encrypted next to each file.
/// Two cache levels: decoded images in memory, decrypted JPEG files on disk.
/// Requests for the same image share one download.
/// With the app lock on, the files on disk are sealed. The engine writes each image to a
/// file first: that file is sealed and removed as soon as the engine completes it.
nonisolated final class ThumbnailStore: @unchecked Sendable {
    private final class Box {
        let image: CGImage
        init(_ image: CGImage) { self.image = image }
    }

    private let sdk: MEGASdk
    private final class Generation: @unchecked Sendable {
        let id: UUID
        let directory: URL
        private let lock = NSLock()
        private var retired = false
        init(root: URL, id: UUID = UUID()) {
            self.id = id
            directory = AppPaths.ensure(root.appending(path: id.uuidString))
        }
        func retire() { lock.withLock { retired = true } }
        deinit {
            if retired {
                let directory = directory
                DispatchQueue.global(qos: .utility).async { AppPaths.removeAll(at: directory) }
            }
        }
    }
    /// One shared download. `waiters` changes only under `lock`.
    private final class Entry: @unchecked Sendable {
        let id = UUID()
        let task: Task<CGImage?, Never>
        var waiters = 1
        init(task: Task<CGImage?, Never>) { self.task = task }
    }
    /// One caller of `load`; it leaves its entry once (finish or cancel). Changes under `lock`.
    private final class Waiter: @unchecked Sendable {
        var left = false
    }
    /// The engine cancel stops every fetch of the image, also a newer one for the same cell.
    /// Only a fetch that started its request sends it, and only after the start. A cancel
    /// before the start skips the request.
    private final class AttributeRequest: @unchecked Sendable {
        private let lock = NSLock()
        private var started = false
        private var cancelled = false
        func start(_ body: () -> Void) { lock.withLock { guard !cancelled else { return }; started = true; body() } }
        func cancel(_ body: () -> Void) { lock.withLock { cancelled = true; if started { body() } } }
    }
    private let directory: URL
    private let vault: Vault
    private let fetchAttribute: (@Sendable (UInt64, MEGANode?, Bool, URL) async throws -> Void)?
    private var generation: Generation
    private let memory = NSCache<NSNumber, Box>()
    private let lock = NSLock()
    private var inflight: [String: Entry] = [:]

    init(sdk: MEGASdk, directory: URL, vault: Vault = .shared,
         fetchAttribute: (@Sendable (UInt64, MEGANode?, Bool, URL) async throws -> Void)? = nil) {
        self.sdk = sdk
        self.vault = vault
        self.directory = AppPaths.ensure(directory)
        self.fetchAttribute = fetchAttribute
        let marker = directory.appending(path: "generation")
        let saved = (try? String(contentsOf: marker, encoding: .utf8)).flatMap(UUID.init(uuidString:))
        let current = Generation(root: directory, id: saved ?? UUID())
        generation = current
        try? Data(current.id.uuidString.utf8).write(to: marker, options: .atomic)
        // Only one store owns each engine scope. Remove crash leftovers and the old
        // pre-generation cache before any new SDK attribute writers are started.
        for file in (try? FileManager.default.contentsOfDirectory(at: directory, includingPropertiesForKeys: nil)) ?? []
        where file.lastPathComponent != current.id.uuidString && file.lastPathComponent != "generation" {
            AppPaths.removeAll(at: file)
        }
        // Also the images of the other kind: clear files with the app lock on, sealed files
        // (which cannot open) with it off.
        let stale = vault.state == .off ? "sealed" : "jpg"
        for file in (try? FileManager.default.contentsOfDirectory(at: current.directory, includingPropertiesForKeys: nil)) ?? []
        where file.pathExtension == "partial" || file.pathExtension == stale { AppPaths.removeAll(at: file) }
        memory.countLimit = 1000
        memory.totalCostLimit = 96 * 1024 * 1024
    }

    /// Synchronous memory lookup, so a cell can draw a known thumbnail in its first frame.
    func cached(_ handle: UInt64) -> CGImage? {
        memory.object(forKey: NSNumber(value: handle))?.image
    }

    @concurrent func thumbnail(_ handle: UInt64, node: MEGANode? = nil) async -> CGImage? {
        if let image = cached(handle) { return image }
        return await load(handle, node: node, preview: false)
    }

    @concurrent func preview(_ handle: UInt64, node: MEGANode? = nil) async -> CGImage? {
        await load(handle, node: node, preview: true)
    }

    func clear() {
        let next = Generation(root: directory)
        try? Data(next.id.uuidString.utf8).write(to: directory.appending(path: "generation"), options: .atomic)
        let old = lock.withLock {
            memory.removeAllObjects()
            let old = generation
            generation = next
            return old
        }
        old.retire()
        // Old generations stay alive until their SDK writes finish, then remove themselves.
    }

    private func load(_ handle: UInt64, node: MEGANode?, preview: Bool) async -> CGImage? {
        let key = (preview ? "p" : "t") + String(handle, radix: 16)
        let (cacheKey, entry) = lock.withLock { () -> (String, Entry) in
            let current = generation
            let cacheKey = current.id.uuidString + key
            if let running = inflight[cacheKey] {
                running.waiters += 1
                return (cacheKey, running)
            }
            let entry = Entry(task: Task.detached(priority: .utility) { [self, current] in
                await fetch(handle, key: key, node: node, preview: preview, generation: current)
            })
            inflight[cacheKey] = entry
            return (cacheKey, entry)
        }
        let waiter = Waiter()
        // A cell that scrolls away, or an inspector that changes item, stops waiting. When
        // nobody waits, the download stops too, and visible images do not queue behind it.
        let image = await withTaskCancellationHandler {
            await entry.task.value
        } onCancel: {
            self.leave(entry, waiter, cacheKey: cacheKey, cancelled: true)
        }
        leave(entry, waiter, cacheKey: cacheKey, cancelled: false)
        let current = lock.withLock { cacheKey.hasPrefix(generation.id.uuidString) }
        return Task.isCancelled || !current ? nil : image
    }

    private func leave(_ entry: Entry, _ waiter: Waiter, cacheKey: String, cancelled: Bool) {
        let stop = lock.withLock { () -> Bool in
            guard !waiter.left else { return false }
            waiter.left = true
            entry.waiters -= 1
            // A finished download leaves the table at once; a cancelled one when it has no waiter.
            guard !cancelled || entry.waiters == 0 else { return false }
            if inflight[cacheKey]?.id == entry.id { inflight[cacheKey] = nil }
            return cancelled
        }
        if stop { entry.task.cancel() }
    }

    private func fetch(_ handle: UInt64, key: String, node: MEGANode?, preview: Bool, generation: Generation) async -> CGImage? {
        // The name binds a sealed image to its place: it does not open as another image.
        let sealName = vault.state == .off ? nil : "thumbnail/\(directory.lastPathComponent)/\(key)"
        let file = generation.directory.appending(path: key + (sealName == nil ? ".jpg" : ".sealed"))
        if FileManager.default.fileExists(atPath: file.path),
           let image = cachedImage(file, sealName: sealName, preview: preview) {
            return lock.withLock {
                guard generation === self.generation else { return nil }
                if !preview { memory.setObject(Box(image), forKey: NSNumber(value: handle), cost: image.bytesPerRow * image.height) }
                return image
            }
        }
        let staging = generation.directory.appending(path: UUID().uuidString + ".partial")
        let sdk = self.sdk
        let image: CGImage?
        do {
            if let fetchAttribute {
                try await fetchAttribute(handle, node, preview, staging)
            } else {
                var found = node
                if found == nil { found = await sdk.loadNode(handle) }
                guard let node = found else { return nil }
                let request = AttributeRequest()
                _ = try await withTaskCancellationHandler {
                    try await sdk.request { delegate in
                        request.start {
                            if preview {
                                sdk.getPreviewNode(node, destinationFilePath: staging.path, delegate: delegate)
                            } else {
                                sdk.getThumbnailNode(node, destinationFilePath: staging.path, delegate: delegate)
                            }
                        }
                    }
                } onCancel: {
                    request.cancel {
                        if preview { sdk.cancelGetPreviewNode(node) } else { sdk.cancelGetThumbnailNode(node) }
                    }
                }
            }
            // Publish a disk-cache entry only after SDK success. A crash or a failed
            // attribute download leaves a staging file that is never used as a cache hit.
            AppPaths.removeAll(at: file)
            if let sealName {
                defer { AppPaths.removeAll(at: staging) }
                let data = try Data(contentsOf: staging)
                image = Self.decodeAttribute(data, preview: preview)
                if image != nil { try vault.seal(data, name: sealName).write(to: file, options: .atomic) }
            } else {
                try FileManager.default.moveItem(at: staging, to: file)
                image = Self.decodeAttribute(file, preview: preview)
                if image == nil { AppPaths.removeAll(at: file) }
            }
        } catch {
            AppPaths.removeAll(at: staging)
            return nil
        }
        guard let image else { return nil }
        return lock.withLock {
            guard generation === self.generation else { return nil }
            if !preview {
                memory.setObject(Box(image), forKey: NSNumber(value: handle), cost: image.bytesPerRow * image.height)
            }
            return image
        }
    }

    private func cachedImage(_ file: URL, sealName: String?, preview: Bool) -> CGImage? {
        guard let sealName else { return Self.decodeAttribute(file, preview: preview) }
        guard let sealed = try? Data(contentsOf: file), let data = try? vault.open(sealed, name: sealName) else { return nil }
        return Self.decodeAttribute(data, preview: preview)
    }

    /// The image types that MEGA apps write for thumbnails and previews: JPEG or PNG (the SDK
    /// and MGGfxProcessor write only these).
    static let attributeTypes: Set<String> = [UTType.jpeg.identifier, UTType.png.identifier]

    /// The uploader of a file sets its thumbnail and preview, so these files can come from
    /// anybody. Only the types that MEGA apps write are decoded, and the size is checked
    /// before the pixels are decoded.
    static func decodeAttribute(_ url: URL, preview: Bool) -> CGImage? {
        CGImageSourceCreateWithURL(url as CFURL, nil).flatMap { decodeAttribute($0, preview: preview) }
    }

    static func decodeAttribute(_ data: Data, preview: Bool) -> CGImage? {
        CGImageSourceCreateWithData(data as CFData, nil).flatMap { decodeAttribute($0, preview: preview) }
    }

    private static func decodeAttribute(_ source: CGImageSource, preview: Bool) -> CGImage? {
        guard let type = CGImageSourceGetType(source) as String?, attributeTypes.contains(type),
              let properties = CGImageSourceCopyPropertiesAtIndex(source, 0, nil) as? [CFString: Any],
              let width = properties[kCGImagePropertyPixelWidth] as? Int,
              let height = properties[kCGImagePropertyPixelHeight] as? Int,
              width > 0, height > 0, max(width, height) <= (preview ? 4096 : 1024)
        else { return nil }
        return thumbnail(of: source, maxPixelSize: preview ? 2048 : 480)
    }

    static func decode(_ url: URL, maxPixelSize: Int) -> CGImage? {
        guard let source = CGImageSourceCreateWithURL(url as CFURL, nil) else { return nil }
        return thumbnail(of: source, maxPixelSize: maxPixelSize)
    }

    /// Decodes now (not at first draw), so the main thread never decodes JPEG data.
    private static func thumbnail(of source: CGImageSource, maxPixelSize: Int) -> CGImage? {
        let options: [CFString: Any] = [
            kCGImageSourceCreateThumbnailFromImageAlways: true,
            kCGImageSourceCreateThumbnailWithTransform: true,
            kCGImageSourceShouldCacheImmediately: true,
            kCGImageSourceThumbnailMaxPixelSize: maxPixelSize,
        ]
        return CGImageSourceCreateThumbnailAtIndex(source, 0, options as CFDictionary)
    }
}
