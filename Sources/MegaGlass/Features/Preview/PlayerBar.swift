import AVKit
import SwiftUI

/// The state of the player's bar, and what its controls do. The player has one bar, and it is
/// the app's: the controls of AVKit always show the time of the player, so they cannot show
/// the target of a held key before the player loads it.
@Observable
final class PlayerControls {
    /// A time that is not loaded yet: the target of a held skip key, or of a drag in the time
    /// line. The player goes to it at the release.
    struct Pending: Equatable {
        var target: Double
        /// The time before the first skip of this series, or before the drag.
        var start: Double
    }

    private(set) var time = 0.0
    private(set) var duration = Double.nan
    private(set) var isPlaying = false
    /// The player waits for data.
    private(set) var isWaiting = false
    private(set) var volume: Float = 1
    private(set) var isMuted = false
    private(set) var speed: Float = 1
    private(set) var isFullScreen = false
    private(set) var isVisible = false
    private(set) var pending: Pending?
    private(set) var subtitles: [AVMediaSelectionOption] = []
    private(set) var subtitle: AVMediaSelectionOption?
    private(set) var audioTracks: [AVMediaSelectionOption] = []
    private(set) var audioTrack: AVMediaSelectionOption?
    var isPointerOnBar = false

    static let speeds: [Float] = [0.5, 0.75, 1, 1.25, 1.5, 2]
    /// Seconds with no activity before the bar hides.
    private static let hideDelay = 2.5

    @ObservationIgnored private var player: AVPlayer?
    /// The view of the player: its window goes to full screen.
    @ObservationIgnored weak var view: NSView?
    /// An audio file has no picture: its bar stays.
    @ObservationIgnored private var isAudio = false
    @ObservationIgnored private var isPointerInVideo = false
    /// Reads the player and hides the bar. It runs only while the bar shows.
    @ObservationIgnored private var refresh: Task<Void, Never>?
    /// Shows the bar when the player stops or waits for data.
    @ObservationIgnored private var watch: NSKeyValueObservation?
    /// The last pointer move, key or click.
    @ObservationIgnored private var lastActivity = Date.distantPast
    /// The last skip with the keys. Quick presses add up from its target.
    @ObservationIgnored private var lastSkip: (time: Double, start: Double, at: Date)?
    @ObservationIgnored private var isHolding = false
    /// The number of jumps, and the jump that the player has not completed. Until then the
    /// player gives its old time: the bar must not go back to it.
    @ObservationIgnored private var seeks = 0
    @ObservationIgnored private var seekInProgress: Int?
    @ObservationIgnored private var holdEnd: Task<Void, Never>?
    @ObservationIgnored private var subtitleGroup: AVMediaSelectionGroup?
    @ObservationIgnored private var audioGroup: AVMediaSelectionGroup?

    func attach(_ player: AVPlayer, isAudio: Bool) {
        detach()
        self.player = player
        self.isAudio = isAudio
        read()
        // Also at the start: the bar shows while the file loads.
        watch = player.observe(\.timeControlStatus, options: [.initial, .new]) { [weak self] _, change in
            guard change.newValue != .playing else { return }
            Task { @MainActor in self?.show() }
        }
        Task { await loadTracks(of: player) }
    }

    func detach() {
        refresh?.cancel()
        refresh = nil
        watch?.invalidate()
        watch = nil
        holdEnd?.cancel()
        player = nil
        pending = nil
        lastSkip = nil
        isHolding = false
        seekInProgress = nil
        isVisible = false
        time = 0
        duration = .nan
        subtitles = []
        subtitle = nil
        audioTracks = []
        audioTrack = nil
        subtitleGroup = nil
        audioGroup = nil
    }

    // MARK: Show and hide

    /// Shows the bar. It hides again after a moment with no activity, when nothing keeps it.
    func show() {
        guard player != nil else { return }
        lastActivity = .now
        if !isVisible {
            read()
            isVisible = true
        }
        // Only while the bar shows: a hidden bar reads nothing from the player.
        guard refresh == nil else { return }
        refresh = Task { [weak self] in
            while !Task.isCancelled {
                try? await Task.sleep(for: .milliseconds(200))
                guard !Task.isCancelled, let self else { return }
                self.tick()
            }
        }
    }

    func pointer(inVideo: Bool) {
        isPointerInVideo = inVideo
        if inVideo { show() }
    }

    /// The bar stays for audio (no picture), under the pointer, for a target that is not loaded
    /// yet, while the player waits for data, and while it is paused with the pointer on the video.
    private var staysVisible: Bool {
        isAudio || isPointerOnBar || pending != nil || isWaiting || (!isPlaying && isPointerInVideo)
    }

    private func tick() {
        read()
        if staysVisible { lastActivity = .now }
        guard Date.now.timeIntervalSince(lastActivity) >= Self.hideDelay else { return }
        isVisible = false
        refresh?.cancel()
        refresh = nil
        // As the system players do in full screen.
        if isPointerInVideo, isFullScreen { NSCursor.setHiddenUntilMouseMoves(true) }
    }

    private func read() {
        guard let player else { return }
        let now = player.currentTime().seconds
        if now.isFinite, seekInProgress == nil { time = now }
        duration = player.currentItem?.duration.seconds ?? .nan
        isPlaying = player.timeControlStatus != .paused
        isWaiting = player.timeControlStatus == .waitingToPlayAtSpecifiedRate
        volume = player.volume
        isMuted = player.isMuted
        speed = player.defaultRate
        isFullScreen = view?.window?.styleMask.contains(.fullScreen) ?? false
    }

    // MARK: Controls

    func togglePlay() {
        guard let player else { return }
        if player.timeControlStatus == .paused {
            // At the end, the video plays again from the start.
            if let item = player.currentItem, item.duration.isNumeric, player.currentTime() >= item.duration {
                seek(to: 0)
            }
            player.play()
        } else {
            player.pause()
        }
        read()
        show()
    }

    func setVolume(_ value: Float) {
        guard let player else { return }
        player.volume = value
        player.isMuted = false
        read()
        show()
    }

    func toggleMute() {
        guard let player else { return }
        player.isMuted.toggle()
        read()
        show()
    }

    func setSpeed(_ value: Float) {
        guard let player else { return }
        player.defaultRate = value
        if player.rate != 0 { player.rate = value }
        read()
    }

    func toggleFullScreen() {
        view?.window?.toggleFullScreen(nil)
    }

    /// Ends full screen. False when the window is not in full screen.
    func exitFullScreen() -> Bool {
        guard let window = view?.window, window.styleMask.contains(.fullScreen) else { return false }
        window.toggleFullScreen(nil)
        return true
    }

    func select(subtitle option: AVMediaSelectionOption?) {
        guard let subtitleGroup, let item = player?.currentItem else { return }
        item.select(option, in: subtitleGroup)
        subtitle = option
    }

    func select(audioTrack option: AVMediaSelectionOption) {
        guard let audioGroup, let item = player?.currentItem else { return }
        item.select(option, in: audioGroup)
        audioTrack = option
    }

    private func loadTracks(of player: AVPlayer) async {
        guard let item = player.currentItem else { return }
        let legible = try? await item.asset.loadMediaSelectionGroup(for: .legible)
        let audible = try? await item.asset.loadMediaSelectionGroup(for: .audible)
        guard self.player === player else { return }
        subtitleGroup = legible
        subtitles = legible?.options.filter { !$0.hasMediaCharacteristic(.containsOnlyForcedSubtitles) } ?? []
        subtitle = legible.flatMap { item.currentMediaSelection.selectedMediaOption(in: $0) }
        audioGroup = audible
        audioTracks = audible?.options ?? []
        audioTrack = audible.flatMap { item.currentMediaSelection.selectedMediaOption(in: $0) }
    }

    // MARK: Skip and seek

    /// Skips with a key or a button. A press skips at once. A held key (`isRepeat`) only moves
    /// the target in the bar: each skip in a stream loads data, so the player goes to the
    /// target one time, when you release the key.
    func skip(by seconds: Double, isRepeat: Bool) {
        guard let player, let item = player.currentItem else { return }
        let now = Date()
        let current = player.currentTime().seconds
        // Quick presses add up from the last target: the player can still be on its way there.
        let last = lastSkip.flatMap { now.timeIntervalSince($0.at) < 1.6 ? $0 : nil }
        let held = isHolding ? pending : nil
        let base = held?.target ?? last.map { $0.time + now.timeIntervalSince($0.at) * Double(player.rate) } ?? current
        let length = item.duration.seconds
        var target = base + seconds
        if length.isFinite { target = min(target, max(0, length - 0.5)) }
        target = max(0, target)
        let start = held?.start ?? last?.start ?? current
        if isRepeat || isHolding {
            isHolding = true
            pending = Pending(target: target, start: start)
            // The release of the key can go to another window: then the hold ends after the last repeat.
            holdEnd?.cancel()
            holdEnd = Task {
                try? await Task.sleep(for: .seconds(0.5))
                guard !Task.isCancelled else { return }
                endSkip()
            }
        } else {
            seek(to: target)
            lastSkip = (target, start, now)
        }
        show()
    }

    /// A skip key is released: after a hold, the player goes to the target. False when no
    /// key was held.
    @discardableResult
    func endSkip() -> Bool {
        holdEnd?.cancel()
        holdEnd = nil
        guard isHolding else { return false }
        isHolding = false
        if let pending {
            seek(to: pending.target)
            lastSkip = (pending.target, pending.start, Date())
        }
        pending = nil
        show()
        return true
    }

    /// A drag in the time line, as a part of the length (0 to 1).
    func scrub(to fraction: Double) {
        guard !isHolding, duration.isFinite, duration > 0 else { return }
        let target = min(max(0, fraction) * duration, max(0, duration - 0.5))
        pending = Pending(target: target, start: pending?.start ?? time)
        show()
    }

    func endScrub() {
        guard !isHolding, let pending else { return }
        seek(to: pending.target)
        self.pending = nil
        show()
    }

    private func seek(to seconds: Double) {
        guard let player else { return }
        // The bar shows the new time at once; the picture comes when the player has it.
        time = seconds
        seeks += 1
        let serial = seeks
        seekInProgress = serial
        let tolerance = CMTime(seconds: 0.25, preferredTimescale: 600)
        player.seek(to: CMTime(seconds: seconds, preferredTimescale: 600),
                    toleranceBefore: tolerance, toleranceAfter: tolerance) { [weak self] _ in
            // A newer jump stops this one: only the last jump lets the bar read the player again.
            Task { @MainActor in
                guard let self, self.seekInProgress == serial else { return }
                self.seekInProgress = nil
            }
        }
    }
}

/// The bar of the player: volume, skip and play, full screen, and the time line. It shows for
/// the pointer and for the keys, and it shows the target while a skip key is held.
struct PlayerBar: View {
    let controls: PlayerControls

    private var shownTime: Double { controls.pending?.target ?? controls.time }

    private var fraction: Double {
        guard controls.duration.isFinite, controls.duration > 0 else { return 0 }
        return min(1, max(0, shownTime / controls.duration))
    }

    /// How far the target is from the start: "+10 s", "−1:05".
    private var moved: String? {
        guard let pending = controls.pending else { return nil }
        let delta = pending.target - pending.start
        guard delta.isFinite, abs(delta) < 1e9 else { return nil }
        let amount = abs(delta) >= 60 ? Format.playtime(abs(delta)) : "\(Int(abs(delta).rounded())) s"
        return (delta < 0 ? "−" : "+") + amount
    }

    var body: some View {
        VStack(spacing: 8) {
            HStack(spacing: 0) {
                HStack(spacing: 8) {
                    button(controls.isMuted || controls.volume == 0 ? "speaker.slash.fill" : "speaker.wave.2.fill",
                           controls.isMuted ? "Sound On" : "Mute") { controls.toggleMute() }
                    BarSlider(value: controls.isMuted ? 0 : Double(controls.volume)) { controls.setVolume(Float($0)) }
                        .frame(width: 70)
                        .accessibilityLabel("Volume")
                        .accessibilityValue((controls.isMuted ? 0 : Double(controls.volume)).formatted(.percent.precision(.fractionLength(0))))
                }
                .frame(width: 120, alignment: .leading)
                Spacer(minLength: 8)
                HStack(spacing: 18) {
                    button("gobackward.10", "Back 10 Seconds (←)", font: .title3) {
                        controls.skip(by: -MediaPlayerView.skipSeconds, isRepeat: false)
                    }
                    Button { controls.togglePlay() } label: {
                        ZStack {
                            if controls.isWaiting {
                                ProgressView().controlSize(.small)
                            } else {
                                Image(systemName: controls.isPlaying ? "pause.fill" : "play.fill").font(.title2)
                            }
                        }
                        .frame(width: 30, height: 28)
                        .contentShape(Rectangle())
                    }
                    .buttonStyle(.plain)
                    .help(controls.isPlaying ? "Pause (Space)" : "Play (Space)")
                    .accessibilityLabel(controls.isPlaying ? "Pause" : "Play")
                    button("goforward.10", "Forward 10 Seconds (→)", font: .title3) {
                        controls.skip(by: MediaPlayerView.skipSeconds, isRepeat: false)
                    }
                }
                Spacer(minLength: 8)
                HStack(spacing: 14) {
                    button(controls.isFullScreen ? "arrow.down.right.and.arrow.up.left" : "arrow.up.left.and.arrow.down.right",
                           controls.isFullScreen ? "Exit Full Screen (Esc)" : "Full Screen") { controls.toggleFullScreen() }
                    menu
                }
                .frame(width: 120, alignment: .trailing)
            }
            HStack(spacing: 10) {
                Text(Format.playtime(shownTime, longest: controls.duration))
                    .frame(minWidth: 52, alignment: .leading)
                // The note is above the panel, so that it covers no control.
                BarSlider(value: fraction, step: MediaPlayerView.skipSeconds / controls.duration, tip: moved, tipOffset: -68,
                          onChange: { controls.scrub(to: $0) }, onEnd: { controls.endScrub() })
                    .accessibilityLabel("Time")
                    .accessibilityValue(Format.playtime(shownTime, longest: controls.duration))
                Text(Format.playtime(controls.duration))
                    .frame(minWidth: 52, alignment: .trailing)
                    .foregroundStyle(.secondary)
            }
        }
        .font(.callout.weight(.medium).monospacedDigit())
        .padding(.horizontal, 18)
        .padding(.vertical, 12)
        .frame(maxWidth: 480)
        .glassPanel(cornerRadius: 22)
        .environment(\.colorScheme, .dark)
        .onHover { controls.isPointerOnBar = $0 }
        .opacity(controls.isVisible ? 1 : 0)
        .allowsHitTesting(controls.isVisible)
        .animation(.easeOut(duration: 0.2), value: controls.isVisible)
    }

    private func button(_ symbol: String, _ title: String, font: Font = .body, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            Image(systemName: symbol)
                .font(font)
                .frame(width: 26, height: 26)
                .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .help(title)
        .accessibilityLabel(title)
    }

    private var menu: some View {
        Menu {
            Picker("Speed", selection: Binding(get: { controls.speed }, set: { controls.setSpeed($0) })) {
                ForEach(PlayerControls.speeds, id: \.self) { speed in
                    Text(speed == 1 ? "Normal" : "\(speed.formatted())×").tag(speed)
                }
            }
            if !controls.subtitles.isEmpty {
                Picker("Subtitles", selection: Binding(get: { controls.subtitle }, set: { controls.select(subtitle: $0) })) {
                    Text("Off").tag(AVMediaSelectionOption?.none)
                    ForEach(controls.subtitles, id: \.self) { option in
                        Text(option.displayName).tag(AVMediaSelectionOption?.some(option))
                    }
                }
            }
            if controls.audioTracks.count > 1 {
                Picker("Audio", selection: Binding(get: { controls.audioTrack }, set: { if let track = $0 { controls.select(audioTrack: track) } })) {
                    ForEach(controls.audioTracks, id: \.self) { option in
                        Text(option.displayName).tag(AVMediaSelectionOption?.some(option))
                    }
                }
            }
        } label: {
            Image(systemName: "ellipsis")
                .frame(width: 26, height: 26)
                .contentShape(Rectangle())
        }
        .menuStyle(.button)
        .buttonStyle(.plain)
        .menuIndicator(.hidden)
        .fixedSize()
        .help("Speed, Subtitles and Audio")
        .accessibilityLabel("More")
    }
}

/// A thin slider with no keyboard focus: the keys stay with the player.
private struct BarSlider: View {
    /// 0 to 1.
    let value: Double
    /// One step of VoiceOver.
    var step = 0.1
    /// A note above the thumb, at `tipOffset` from the top of the slider.
    var tip: String?
    var tipOffset: CGFloat = -13
    let onChange: (Double) -> Void
    var onEnd: () -> Void = {}

    var body: some View {
        GeometryReader { proxy in
            let width = proxy.size.width
            let x = min(1, max(0, value)) * width
            ZStack(alignment: .leading) {
                Capsule().fill(.white.opacity(0.25)).frame(height: 4)
                Capsule().fill(.white).frame(width: max(4, x), height: 4)
                Circle().fill(.white).frame(width: 12, height: 12)
                    .offset(x: min(max(0, x - 6), max(0, width - 12)))
            }
            .frame(maxHeight: .infinity)
            .contentShape(Rectangle())
            .gesture(DragGesture(minimumDistance: 0)
                .onChanged { onChange(min(1, max(0, $0.location.x / max(1, width)))) }
                .onEnded { _ in onEnd() })
            .overlay(alignment: .topLeading) {
                if let tip {
                    Text(tip)
                        .fixedSize()
                        .padding(.horizontal, 8)
                        .padding(.vertical, 3)
                        .background(.black.opacity(0.75), in: .capsule)
                        .position(x: min(max(x, 28), max(28, width - 28)), y: tipOffset)
                        .allowsHitTesting(false)
                }
            }
        }
        .frame(height: 16)
        .accessibilityElement()
        .accessibilityAdjustableAction { direction in
            guard step.isFinite, step > 0 else { return }
            onChange(min(1, max(0, value + (direction == .increment ? step : -step))))
            onEnd()
        }
    }
}
