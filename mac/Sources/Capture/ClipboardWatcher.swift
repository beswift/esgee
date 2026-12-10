import AppKit
import CryptoKit

/// Rides whatever already puts an image on the pasteboard (⌘⇧⌃4 above all) —
/// zero new muscle memory, and everything downstream (save, shelf, drag-out)
/// is identical to what esgee's own hotkeys feed. NSPasteboard has no change
/// notification, so this polls changeCount every 500 ms; the compare is an
/// Int read and effectively free.
@MainActor
final class ClipboardWatcher {
    /// Fired on the main actor with encoded PNG bytes, the pixel size, and
    /// the moment the pasteboard changed.
    var onImage: (@MainActor (Data, PixelSize, Date) -> Void)?

    /// Same bound as the Windows watcher's KnownHashCapacity.
    private static let knownCapacity = 64

    private let pasteboard: NSPasteboard
    private var timer: Timer?
    private var lastChangeCount: Int
    private var ignoreUntil = Date.distantPast
    private var known = Set<String>()
    private var knownOrder: [String] = []

    /// `pasteboard` is injectable only so a harness can drive a private named
    /// pasteboard; the app always watches `.general`.
    init(pasteboard: NSPasteboard = .general) {
        self.pasteboard = pasteboard
        // Whatever is on the pasteboard at launch predates us; capturing it
        // would resurrect something the user copied hours ago.
        lastChangeCount = pasteboard.changeCount

        let timer = Timer(timeInterval: 0.5, repeats: true) { [weak self] _ in
            // The timer is scheduled on the main run loop, so the block runs
            // on the main thread; assumeIsolated states that, it doesn't hop.
            MainActor.assumeIsolated { self?.poll() }
        }
        timer.tolerance = 0.1
        // .common so polling keeps running while a menu or drag is tracking.
        RunLoop.main.add(timer, forMode: .common)
        self.timer = timer
    }

    /// Call immediately BEFORE esgee writes the pasteboard. Window-based
    /// (750 ms), deliberately not consumed on first hit: one write bumps
    /// changeCount more than once (clearContents and writeObjects each
    /// count), and a bare consume-once flag turned the second bump into a
    /// phantom duplicate capture on Windows. If the write throws and no
    /// change ever lands, the window just expires instead of swallowing the
    /// user's next real capture.
    func ignoreNextChange() {
        ignoreUntil = Date().addingTimeInterval(0.75)
    }

    /// Remembers the SHA-256 (hex) of an image esgee has already archived or
    /// written to the pasteboard itself. Unlike the time window above, this
    /// never expires — it only evicts oldest-first past `knownCapacity`.
    /// Dictation tools (Wispr Flow on blackbook) save the pasteboard, paste
    /// their own text, then RESTORE the saved image on every insertion,
    /// seconds to hours after the original copy; the restore bumps
    /// changeCount with bytes we already archived, and only content identity
    /// recognizes it (docs/NOTES.md). Main actor only, like poll().
    func noteKnownContent(_ sha256: String) {
        let sha = sha256.uppercased()
        guard !sha.isEmpty, known.insert(sha).inserted else { return }
        knownOrder.append(sha)
        while knownOrder.count > Self.knownCapacity {
            known.remove(knownOrder.removeFirst())
        }
    }

    func stop() {
        timer?.invalidate()
        timer = nil
    }

    private func poll() {
        let count = pasteboard.changeCount
        guard count != lastChangeCount else { return }
        lastChangeCount = count

        if Date() < ignoreUntil {
            // esgee's own write. ShotPasteboard puts the archived file's
            // exact bytes under .png, so their hash is the shot's sha256:
            // learn it, so a later restore of this copy is recognized. Raw
            // bytes only — no decode for our own write.
            if let png = pasteboard.data(forType: .png), !png.isEmpty {
                noteKnownContent(Self.sha256Hex(png))
            }
            return
        }

        guard let (png, size) = Self.readImage(pasteboard) else { return }

        // Content esgee already knows, coming back: a pasteboard save/restore
        // by another app (dictation tools do it on every insertion), or the
        // extra changeCount bumps one copy makes as the source app publishes
        // each format. Not a capture, no matter how much later it arrives.
        let hash = Self.sha256Hex(png)
        if known.contains(hash) {
            Log.info("clipboard: ignoring image esgee already captured (re-published or echoed)")
            return
        }
        noteKnownContent(hash)

        onImage?(png, size, Date())
    }

    /// Uppercase, like ShotStore's — the seeded shot hashes must compare equal.
    private static func sha256Hex(_ data: Data) -> String {
        SHA256.hash(data: data).map { String(format: "%02X", $0) }.joined()
    }

    /// Prefers real PNG bytes — no re-encode, no color-space drift. TIFF is
    /// the fallback every AppKit image producer writes.
    private static func readImage(_ pasteboard: NSPasteboard) -> (Data, PixelSize)? {
        if let png = pasteboard.data(forType: .png), !png.isEmpty,
           let rep = NSBitmapImageRep(data: png) {
            return (png, PixelSize(width: rep.pixelsWide, height: rep.pixelsHigh))
        }
        if let tiff = pasteboard.data(forType: .tiff),
           let rep = NSBitmapImageRep(data: tiff),
           let png = rep.representation(using: .png, properties: [:]) {
            return (png, PixelSize(width: rep.pixelsWide, height: rep.pixelsHigh))
        }
        return nil // The pasteboard holds something, but not an image.
    }
}
