// Claude Pace — a small card that appears when the Claude app launches and
// tells you whether your weekly usage is on pace for the next reset.
//
// Usage numbers come from the official `claude` CLI (`claude -p /usage`),
// which handles sign-in itself. This app never reads your login.
//
//   ClaudePace            watch for Claude launches (what the LaunchAgent runs)
//   ClaudePace --show     show the card once now, then quit
//   ClaudePace --demo 70  show the card with a pretend usage of 70%
//   ClaudePace --print    print the numbers in Terminal, no UI
//   add --keep to --show/--demo to keep the card open until you close it

import AppKit
import SwiftUI

let claudeBundleID = "com.anthropic.claudefordesktop"
/// Which app to watch. Overridable with CLAUDE_PACE_WATCH=<bundle id> for testing.
let watchedBundleID = ProcessInfo.processInfo.environment["CLAUDE_PACE_WATCH"] ?? claudeBundleID

func log(_ message: String) {
    let stamp = ISO8601DateFormatter().string(from: Date())
    FileHandle.standardError.write(Data("[\(stamp)] \(message)\n".utf8))
}
let week: TimeInterval = 7 * 24 * 3600
let oneDay: TimeInterval = 24 * 3600

// MARK: - Storage

enum Paths {
    static let home = FileManager.default.homeDirectoryForCurrentUser
    static let support: URL = {
        let url = home.appendingPathComponent("Library/Application Support/ClaudePace", isDirectory: true)
        try? FileManager.default.createDirectory(at: url, withIntermediateDirectories: true)
        return url
    }()
    static let cache = support.appendingPathComponent("last-usage.json")
}

// MARK: - Usage data

struct UsageSnapshot: Codable {
    var weeklyPercent: Double
    var sessionPercent: Double?
    var resetsAt: Date
    var timeZoneID: String
    var fetchedAt: Date
    var sessionResetsAt: Date? = nil

    var timeZone: TimeZone { TimeZone(identifier: timeZoneID) ?? .current }

    /// 5-hour window usage that still applies now (0 once that window has reset).
    func sessionUsed(now: Date) -> Double? {
        guard let percent = sessionPercent else { return nil }
        if let reset = sessionResetsAt, reset <= now { return 0 }
        return percent
    }

    /// The reset moved forward into the current week (a cached value may be from an older week).
    func currentReset(now: Date) -> Date {
        var reset = resetsAt
        while reset <= now { reset += week }
        return reset
    }

    /// True while the percentage still belongs to the running week.
    func isSameWeek(now: Date) -> Bool { resetsAt > now }

    static func load() -> UsageSnapshot? {
        guard let data = try? Data(contentsOf: Paths.cache) else { return nil }
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .iso8601
        return try? decoder.decode(UsageSnapshot.self, from: data)
    }

    func save() {
        let encoder = JSONEncoder()
        encoder.dateEncodingStrategy = .iso8601
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        try? encoder.encode(self).write(to: Paths.cache, options: .atomic)
    }
}

/// Where you "should" be if you spread the weekly limit evenly.
struct Pace {
    let reset: Date
    let target: Double    // percent you'd have used by now at an even pace
    let day: Int          // 1...7
    let daysLeft: Double

    init(reset: Date, now: Date) {
        self.reset = reset
        let elapsed = min(max(now.timeIntervalSince(reset - week), 0), week)
        target = elapsed / week * 100
        self.day = min(Int(elapsed / oneDay) + 1, 7)
        daysLeft = (week - elapsed) / oneDay
    }
}

/// Where you are in the rolling 5-hour window.
struct SessionPace {
    static let window: TimeInterval = 5 * 3600

    let used: Double
    let reset: Date?     // nil when the window has run out (a new one starts with your next message)
    let target: Double?  // percent of the window's time that has passed

    init?(snapshot: UsageSnapshot, now: Date) {
        guard let used = snapshot.sessionUsed(now: now) else { return nil }
        self.used = used
        if let reset = snapshot.sessionResetsAt, reset > now {
            self.reset = reset
            let elapsed = min(max(now.timeIntervalSince(reset - Self.window), 0), Self.window)
            target = elapsed / Self.window * 100
        } else {
            reset = nil
            target = nil
        }
    }

    var color: Color {
        if used >= 90 { return .red }
        if let target, used - target > 15 { return .orange }
        return .green
    }

    func resetText(now: Date) -> String {
        guard let reset else { return "starts with your next message" }
        let f = DateComponentsFormatter()
        f.allowedUnits = reset.timeIntervalSince(now) >= 3600 ? [.hour, .minute] : [.minute]
        f.unitsStyle = .abbreviated
        return "resets in \(f.string(from: max(60, reset.timeIntervalSince(now))) ?? "")"
    }
}

// MARK: - Reading usage from the claude CLI

enum FetchError: Error {
    case claudeNotFound
    case timedOut
    case notSignedIn(String)
    case unreadable(String)

    var message: String {
        switch self {
        case .claudeNotFound: return "Couldn't find the claude command."
        case .timedOut: return "Claude Code took too long to answer."
        case .notSignedIn(let text), .unreadable(let text): return text
        }
    }

    var hint: String? {
        switch self {
        case .claudeNotFound: return "Install Claude Code, then reopen Claude."
        case .notSignedIn: return "Run `claude auth login` in Terminal, then reopen Claude."
        default: return nil
        }
    }
}

enum UsageFetcher {
    static func claudeExecutable() -> URL? {
        let home = Paths.home.path
        let candidates = [
            "\(home)/.local/bin/claude",
            "/opt/homebrew/bin/claude",
            "/usr/local/bin/claude",
            "\(home)/.claude/local/claude",
        ]
        return candidates.first { FileManager.default.isExecutableFile(atPath: $0) }
            .map { URL(fileURLWithPath: $0) }
    }

    static func fetch(now: Date = Date()) -> Result<UsageSnapshot, FetchError> {
        guard let exe = claudeExecutable() else { return .failure(.claudeNotFound) }

        let process = Process()
        process.executableURL = exe
        // /usage is answered locally by the CLI: no model call, no usage spent.
        process.arguments = ["-p", "/usage", "--no-session-persistence", "--output-format", "json"]
        process.currentDirectoryURL = Paths.support
        let home = Paths.home.path
        var env: [String: String] = [
            "HOME": home,
            "USER": NSUserName(),
            "LANG": "en_US.UTF-8",
            "PATH": "\(home)/.local/bin:/opt/homebrew/bin:/usr/local/bin:/usr/bin:/bin:/usr/sbin:/sbin",
        ]
        if let tmp = ProcessInfo.processInfo.environment["TMPDIR"] { env["TMPDIR"] = tmp }
        process.environment = env

        let out = Pipe()
        process.standardOutput = out
        process.standardError = FileHandle.nullDevice
        process.standardInput = FileHandle.nullDevice

        do { try process.run() } catch {
            return .failure(.unreadable("Couldn't start claude: \(error.localizedDescription)"))
        }

        var data = Data()
        let finished = DispatchSemaphore(value: 0)
        DispatchQueue.global(qos: .userInitiated).async {
            data = out.fileHandleForReading.readDataToEndOfFile()
            finished.signal()
        }
        if finished.wait(timeout: .now() + 45) == .timedOut {
            process.terminate()
            return .failure(.timedOut)
        }
        process.waitUntilExit()
        return interpret(data, now: now)
    }

    static func interpret(_ data: Data, now: Date) -> Result<UsageSnapshot, FetchError> {
        var text = String(decoding: data, as: UTF8.self)
        var isError = false
        if let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any] {
            text = json["result"] as? String ?? ""
            isError = json["is_error"] as? Bool ?? false
        }
        if let snapshot = parse(text, now: now) { return .success(snapshot) }

        let firstLine = text.split(separator: "\n").first.map(String.init) ?? "Claude Code returned nothing."
        let lower = text.lowercased()
        if isError || lower.contains("log in") || lower.contains("login") || lower.contains("not logged") {
            return .failure(.notSignedIn(firstLine))
        }
        return .failure(.unreadable(firstLine))
    }

    /// Reads lines like:
    ///   Current session: 8% used · resets Nov 22 at 3:59am (Africa/Casablanca)
    ///   Current week (all models): 37% used · resets Nov 25 at 7:59am (Africa/Casablanca)
    static func parse(_ text: String, now: Date) -> UsageSnapshot? {
        let lines = text.components(separatedBy: .newlines)
        let weekLines = lines.filter { $0.range(of: "current week", options: .caseInsensitive) != nil }
        guard let weekLine = weekLines.first(where: { $0.range(of: "all models", options: .caseInsensitive) != nil })
                ?? weekLines.first,
              let weekly = percent(in: weekLine)
        else { return nil }

        let sessionLine = lines.first { $0.range(of: "current session", options: .caseInsensitive) != nil }
        let session = sessionLine.flatMap(percent(in:))

        let (parsedReset, tz) = resetDate(in: weekLine, now: now)
        guard let resetsAt = parsedReset ?? UsageSnapshot.load()?.currentReset(now: now) else { return nil }
        let sessionReset = sessionLine.flatMap { resetDate(in: $0, now: now).0 }

        return UsageSnapshot(weeklyPercent: weekly, sessionPercent: session,
                             resetsAt: resetsAt, timeZoneID: tz.identifier, fetchedAt: now,
                             sessionResetsAt: sessionReset)
    }

    private static func groups(_ pattern: String, in s: String) -> [String?]? {
        guard let re = try? NSRegularExpression(pattern: pattern, options: [.caseInsensitive]),
              let m = re.firstMatch(in: s, range: NSRange(s.startIndex..., in: s))
        else { return nil }
        return (0..<m.numberOfRanges).map { i in Range(m.range(at: i), in: s).map { String(s[$0]) } }
    }

    static func percent(in line: String) -> Double? {
        groups(#"(\d+(?:\.\d+)?)\s*%\s*used"#, in: line)?[1].flatMap(Double.init)
    }

    private static let months = ["jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec"]

    /// "resets Nov 25 at 7:59am (Africa/Casablanca)" or "resets 7:59am (…)" for later today.
    static func resetDate(in line: String, now: Date) -> (Date?, TimeZone) {
        let tz = groups(#"\(([A-Za-z_]+(?:/[A-Za-z0-9_+\-]+)+|UTC|GMT)\)"#, in: line)?[1]
            .flatMap { TimeZone(identifier: $0) } ?? .current
        var cal = Calendar(identifier: .gregorian)
        cal.timeZone = tz

        let pattern = #"resets\s+(?:([A-Za-z]{3,})\.?\s+(\d{1,2})(?:,\s*(\d{4}))?\s+at\s+)?(\d{1,2})(?::(\d{2}))?\s*(am|pm)"#
        guard let g = groups(pattern, in: line) else { return (nil, tz) }

        var hour = Int(g[4] ?? "") ?? 0
        let minute = Int(g[5] ?? "") ?? 0
        if hour == 12 { hour = 0 }
        if (g[6] ?? "").lowercased() == "pm" { hour += 12 }

        var comps = cal.dateComponents([.year, .month, .day], from: now)
        let hasDate = g[1] != nil
        if hasDate {
            guard let idx = months.firstIndex(of: String((g[1] ?? "").lowercased().prefix(3))),
                  let dayOfMonth = Int(g[2] ?? "")
            else { return (nil, tz) }
            comps.month = idx + 1
            comps.day = dayOfMonth
            if let year = g[3].flatMap({ Int($0) }) { comps.year = year }
        }
        comps.hour = hour
        comps.minute = minute
        comps.second = 0

        guard var date = cal.date(from: comps) else { return (nil, tz) }
        if !hasDate && date < now { date = cal.date(byAdding: .day, value: 1, to: date) ?? date }
        if hasDate && g[3] == nil && date < now - 2 * oneDay {      // "Jan 2" seen in late December
            date = cal.date(byAdding: .year, value: 1, to: date) ?? date
        }
        return (date, tz)
    }
}

// MARK: - Shared usage state

extension Notification.Name {
    static let usageRefreshStarted = Notification.Name("ClaudePaceUsageRefreshStarted")
    static let usageDidChange = Notification.Name("ClaudePaceUsageDidChange")
}

/// The one place that runs `claude -p /usage`, so the card and the menu bar never fetch twice at once.
final class UsageStore {
    static let shared = UsageStore()

    private(set) var latest: UsageSnapshot? = UsageSnapshot.load()
    private(set) var lastResult: Result<UsageSnapshot, FetchError>?
    private(set) var isRefreshing = false
    private var waiting: [(Result<UsageSnapshot, FetchError>) -> Void] = []

    var lastError: FetchError? {
        if case .failure(let error) = lastResult { return error }
        return nil
    }

    /// True if the data is less than a minute old.
    var isFresh: Bool { latest.map { Date().timeIntervalSince($0.fetchedAt) < 60 } ?? false }

    func refresh(then completion: ((Result<UsageSnapshot, FetchError>) -> Void)? = nil) {
        if let completion { waiting.append(completion) }
        guard !isRefreshing else { return }
        isRefreshing = true
        NotificationCenter.default.post(name: .usageRefreshStarted, object: nil)
        DispatchQueue.global(qos: .userInitiated).async {
            let result = UsageFetcher.fetch()
            DispatchQueue.main.async { self.finish(result) }
        }
    }

    private func finish(_ result: Result<UsageSnapshot, FetchError>) {
        isRefreshing = false
        lastResult = result
        switch result {
        case .success(let snapshot):
            latest = snapshot
            snapshot.save()
        case .failure(let error):
            log("usage fetch failed: \(error.message)")
        }
        NotificationCenter.default.post(name: .usageDidChange, object: nil)
        let callbacks = waiting
        waiting = []
        callbacks.forEach { $0(result) }
    }
}

// MARK: - Card state

final class CardModel: ObservableObject {
    @Published var snapshot: UsageSnapshot?
    @Published var isFresh = false
    @Published var loading = true
    @Published var error: FetchError?
    @Published var hovering = false
    @Published var scale: CGFloat = 1
    @Published var resizing = false
    @Published var locked = false
    @Published var optionHeld = false      // ⌥ held while locked: the card is clickable for now
    @Published var showLockHint = false
    @Published var tick = Date()            // bumped every minute so "target by now" keeps moving

    /// While locked, clicks pass through unless ⌥ is held.
    var clickThrough: Bool { locked && !optionHeld }

    /// The weekly % to show, if we have one that belongs to this week.
    func used(now: Date) -> Double? {
        guard let s = snapshot else { return nil }
        return (isFresh || s.isSameWeek(now: now)) ? s.weeklyPercent : nil
    }

    func apply(_ result: Result<UsageSnapshot, FetchError>) {
        loading = false
        switch result {
        case .success(let s):
            snapshot = s
            isFresh = true
            error = nil
        case .failure(let e):
            error = e
            isFresh = false
        }
    }
}

/// Position, size and lock, remembered between launches.
struct CardSettings: Codable {
    var scale: Double = 1
    var topLeft: CGPoint?
    var locked = false

    static let url = Paths.support.appendingPathComponent("card.json")
    static let scaleRange: ClosedRange<CGFloat> = 0.8...1.8

    /// Back to the default size and the top-right corner of Claude's screen.
    static func resetPlacement() {
        var settings = load()
        settings.topLeft = nil
        settings.scale = 1
        settings.save()
    }

    static func load() -> CardSettings {
        guard let data = try? Data(contentsOf: url),
              let settings = try? JSONDecoder().decode(CardSettings.self, from: data) else { return CardSettings() }
        return settings
    }

    func save() {
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        try? encoder.encode(self).write(to: Self.url, options: .atomic)
    }
}

/// What the card's buttons and gestures do. Filled in by CardController.
final class CardActions {
    var close: () -> Void = {}
    var toggleLock: () -> Void = {}
    var moveChanged: () -> Void = {}
    var moveEnded: () -> Void = {}
    var resizeChanged: () -> Void = {}
    var resizeEnded: () -> Void = {}
}

struct Verdict {
    enum Level { case under, onPace, over, wayOver, almostOut }
    let level: Level
    let color: Color
    let symbol: String
    let text: String

    /// Menu bar tint: none while you're fine, orange or red when you're burning too fast.
    var menuBarTint: NSColor? {
        switch level {
        case .under, .onPace: return nil
        case .over: return .systemOrange
        case .wayOver, .almostOut: return .systemRed
        }
    }

    init(used: Double, pace: Pace, resetDay: String) {
        let diff = used - pace.target
        let points = Int(abs(diff).rounded())
        switch true {
        case used >= 95:
            (level, color, symbol, text) = (.almostOut, .red, "exclamationmark.octagon.fill", "Almost out. Resets \(resetDay).")
        case diff > 15:
            (level, color, symbol, text) = (.wayOver, .red, "flame.fill", "\(points)% over pace. Slow down until \(resetDay).")
        case diff > 5:
            (level, color, symbol, text) = (.over, .orange, "tortoise.fill", "\(points)% over pace. Maybe ease off a little.")
        case diff >= -5:
            (level, color, symbol, text) = (.onPace, .blue, "checkmark.circle.fill", "Right on pace. Keep it steady.")
        default:
            (level, color, symbol, text) = (.under, .green, "leaf.fill", "\(points)% under pace. Plenty of room.")
        }
    }
}

// MARK: - Card view

struct CardView: View {
    @ObservedObject var model: CardModel
    let actions: CardActions

    static let claudeOrange = Color(red: 0.851, green: 0.467, blue: 0.341)

    /// Every size in the card is multiplied by this, so text stays sharp at any size.
    private var s: CGFloat { model.scale }
    private var showControls: Bool { (model.hovering || model.resizing) && !model.clickThrough }

    var body: some View {
        let now = Date()  // body re-runs every minute via model.tick
        let snap = model.snapshot
        let pace = snap.map { Pace(reset: $0.currentReset(now: now), now: now) }
        let used = model.used(now: now)
        let shape = RoundedRectangle(cornerRadius: 22 * s, style: .continuous)

        VStack(alignment: .leading, spacing: 12 * s) {
            header(pace: pace)

            if let pace, let snap {
                numbers(used: used, pace: pace, now: now)
                PaceBar(used: used, target: pace.target, scale: s,
                        color: used.map { Verdict(used: $0, pace: pace, resetDay: resetDay(snap, pace)).color } ?? .secondary)
                statusRow(used: used, pace: pace, snap: snap)
                if let session = SessionPace(snapshot: snap, now: now) {
                    sessionRow(session, now: now)
                }
                if model.showLockHint {
                    lockHint
                } else {
                    Text(footer(used: used, pace: pace, snap: snap))
                        .font(.system(size: 11 * s))
                        .foregroundStyle(.secondary)
                }
            } else if model.loading {
                HStack(spacing: 8 * s) {
                    ProgressView().controlSize(.small)
                    Text("Checking your usage…").font(.system(size: 13 * s)).foregroundStyle(.secondary)
                }
            } else {
                errorRow
            }
        }
        .padding(16 * s)
        .frame(width: 340 * s, alignment: .leading)
        .modifier(CardBackground(shape: shape))
        .overlay {
            // Orange ring while ⌥ makes a locked card clickable.
            if model.locked && model.optionHeld {
                shape.strokeBorder(Self.claudeOrange.opacity(0.85), lineWidth: 2)
            }
        }
        .overlay(alignment: .bottomTrailing) { resizeGrip }
        .overlay(alignment: .topLeading) { closeButton }
        .padding(10) // room for the close button and the shadow
        .contentShape(Rectangle())
        .onHover { model.hovering = $0 }
        .gesture(
            DragGesture(minimumDistance: 2)
                .onChanged { _ in actions.moveChanged() }
                .onEnded { _ in actions.moveEnded() }
        )
        .animation(.smooth(duration: 0.25), value: model.loading)
        .animation(.easeOut(duration: 0.15), value: showControls)
        .animation(.easeOut(duration: 0.2), value: model.showLockHint)
    }

    private func header(pace: Pace?) -> some View {
        HStack(spacing: 7 * s) {
            SparkIcon(spinning: model.loading, size: 15 * s)
            Text("Claude usage")
                .font(.system(size: 13 * s, weight: .semibold))
            Spacer(minLength: 8 * s)
            if let pace {
                Text("Day \(pace.day) of 7")
                    .font(.system(size: 11 * s, weight: .medium))
                    .foregroundStyle(.secondary)
                    .padding(.horizontal, 8 * s)
                    .padding(.vertical, 3 * s)
                    .background(Color.primary.opacity(0.07), in: Capsule())
            }
            lockButton
        }
    }

    private var lockButton: some View {
        Button(action: actions.toggleLock) {
            Image(systemName: model.locked ? "lock.fill" : "lock.open")
                .font(.system(size: 11 * s, weight: .semibold))
                .foregroundStyle(model.locked ? AnyShapeStyle(Self.claudeOrange) : AnyShapeStyle(.secondary))
                .frame(width: 22 * s, height: 22 * s)
                .background(Color.primary.opacity(showControls ? 0.07 : 0), in: Circle())
                .contentShape(Circle())
        }
        .buttonStyle(.plain)
        .help(model.locked ? "Unlock the card" : "Lock: keep the card on screen and let clicks pass through")
    }

    private var lockHint: some View {
        HStack(alignment: .firstTextBaseline, spacing: 5 * s) {
            Image(systemName: "lock.fill").foregroundStyle(Self.claudeOrange)
            Text("Locked. Clicks pass through. Hold ⌥ Option to move, unlock or close it.")
                .foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)
        }
        .font(.system(size: 11 * s))
        .transition(.opacity)
    }

    private func numbers(used: Double?, pace: Pace, now: Date) -> some View {
        HStack(alignment: .lastTextBaseline) {
            VStack(alignment: .leading, spacing: 1 * s) {
                Text(used.map { "\(Int($0.rounded()))%" } ?? "–")
                    .font(.system(size: 34 * s, weight: .semibold, design: .rounded))
                    .monospacedDigit()
                    .contentTransition(.numericText())
                Text(usedCaption(used: used, now: now))
                    .font(.system(size: 11 * s))
                    .foregroundStyle(.secondary)
            }
            Spacer()
            VStack(alignment: .trailing, spacing: 1 * s) {
                Text("\(Int(pace.target.rounded()))%")
                    .font(.system(size: 22 * s, weight: .semibold, design: .rounded))
                    .monospacedDigit()
                    .foregroundStyle(.secondary)
                Text("target by now")
                    .font(.system(size: 11 * s))
                    .foregroundStyle(.secondary)
            }
        }
    }

    private func sessionRow(_ session: SessionPace, now: Date) -> some View {
        VStack(alignment: .leading, spacing: 6 * s) {
            HStack(alignment: .firstTextBaseline, spacing: 5 * s) {
                Image(systemName: "clock")
                    .foregroundStyle(.secondary)
                Text("5-hour limit")
                    .fontWeight(.medium)
                Text("· \(session.resetText(now: now))")
                    .foregroundStyle(.secondary)
                Spacer(minLength: 4 * s)
                Text("\(Int(session.used.rounded()))%")
                    .font(.system(size: 15 * s, weight: .semibold, design: .rounded))
                    .monospacedDigit()
            }
            .font(.system(size: 12 * s))
            PaceBar(used: session.used, target: session.target, scale: s * 0.7, color: session.color)
        }
        .padding(.top, 2 * s)
    }

    private func usedCaption(used: Double?, now: Date) -> String {
        if model.isFresh || used == nil { return "used this week" }
        guard let fetched = model.snapshot?.fetchedAt else { return "used this week" }
        let rel = RelativeDateTimeFormatter()
        rel.unitsStyle = .short
        return "used · as of \(rel.localizedString(for: fetched, relativeTo: now))"
    }

    @ViewBuilder
    private func statusRow(used: Double?, pace: Pace, snap: UsageSnapshot) -> some View {
        if let used {
            let verdict = Verdict(used: used, pace: pace, resetDay: resetDay(snap, pace))
            HStack(spacing: 6 * s) {
                Image(systemName: verdict.symbol).foregroundStyle(verdict.color)
                Text(verdict.text).foregroundStyle(.primary)
            }
            .font(.system(size: 12 * s, weight: .medium))
        } else if model.loading {
            HStack(spacing: 6 * s) {
                ProgressView().controlSize(.mini)
                Text("Checking your usage…").foregroundStyle(.secondary)
            }
            .font(.system(size: 12 * s))
        } else {
            errorRow
        }
    }

    private var errorRow: some View {
        VStack(alignment: .leading, spacing: 3 * s) {
            HStack(alignment: .firstTextBaseline, spacing: 6 * s) {
                Image(systemName: "exclamationmark.triangle.fill").foregroundStyle(.yellow)
                Text(model.error?.message ?? "Couldn't read your usage.")
            }
            .font(.system(size: 12 * s, weight: .medium))
            if let hint = model.error?.hint {
                Text(.init(hint)).font(.system(size: 11 * s)).foregroundStyle(.secondary)
            }
        }
    }

    private func resetDay(_ snap: UsageSnapshot, _ pace: Pace) -> String {
        let f = DateFormatter()
        f.timeZone = snap.timeZone
        f.dateFormat = "EEEE"
        return f.string(from: pace.reset)
    }

    private func footer(used: Double?, pace: Pace, snap: UsageSnapshot) -> String {
        let f = DateFormatter()
        f.timeZone = snap.timeZone
        f.dateFormat = "EEE h:mm a"
        var parts = ["Resets \(f.string(from: pace.reset))"]
        if let used {
            let left = max(0, 100 - used)
            if pace.daysLeft >= 1 {
                parts.append("≈\(Int((left / pace.daysLeft).rounded()))% a day left")
            } else {
                parts.append("\(Int(left.rounded()))% left")
            }
        }
        return parts.joined(separator: "  ·  ")
    }

    @ViewBuilder
    private var closeButton: some View {
        if showControls {
            Button(action: actions.close) {
                Image(systemName: "xmark")
                    .font(.system(size: 9, weight: .bold))
                    .foregroundStyle(.secondary)
                    .frame(width: 20, height: 20)
                    .background(.regularMaterial, in: Circle())
                    .overlay(Circle().strokeBorder(Color.primary.opacity(0.12)))
            }
            .buttonStyle(.plain)
            .offset(x: -7, y: -7)
            .transition(.opacity)
        }
    }

    @ViewBuilder
    private var resizeGrip: some View {
        if showControls {
            ResizeGrip()
                .stroke(Color.secondary.opacity(0.9), style: StrokeStyle(lineWidth: 1.3, lineCap: .round))
                .frame(width: 9, height: 9)
                .padding(7)
                .contentShape(Rectangle())
                .padding(4 * s)
                .gesture(
                    DragGesture(minimumDistance: 1)
                        .onChanged { _ in actions.resizeChanged() }
                        .onEnded { _ in actions.resizeEnded() }
                )
                .help("Drag to resize")
                .transition(.opacity)
        }
    }
}

// MARK: - Spark (Claude-style icon, drawn here)

enum Spark {
    /// Ten rounded rays, long and short alternating. The shape repeats every 72°.
    static let period = 2 * Double.pi / 5

    static func path(in rect: CGRect, rotation: Double = 0) -> CGPath {
        let path = CGMutablePath()
        let radius = min(rect.width, rect.height) / 2
        let rays = 10
        let width = radius * 0.2
        let inner = -width / 2  // rays start past the centre so their rounded ends fill it
        for i in 0..<rays {
            let length = (i % 2 == 0 ? 1.0 : 0.74) * radius
            let ray = CGRect(x: inner, y: -width / 2, width: length - inner, height: width)
            let angle = CGFloat(rotation) + CGFloat(i) * 2 * .pi / CGFloat(rays) + .pi / 2
            let transform = CGAffineTransform(translationX: rect.midX, y: rect.midY).rotated(by: angle)
            path.addRoundedRect(in: ray, cornerWidth: width / 2, cornerHeight: width / 2, transform: transform)
        }
        return path
    }
}

struct SparkShape: Shape {
    var rotation: Double
    var animatableData: Double {
        get { rotation }
        set { rotation = newValue }
    }
    func path(in rect: CGRect) -> Path { Path(Spark.path(in: rect, rotation: rotation)) }
}

/// The card's header icon: pops in when the card appears, spins while usage is being checked.
struct SparkIcon: View {
    let spinning: Bool
    let size: CGFloat
    @State private var appeared = false

    var body: some View {
        TimelineView(.animation(minimumInterval: 1.0 / 60, paused: !spinning)) { context in
            let t = context.date.timeIntervalSinceReferenceDate
            let angle = spinning ? (t * 2.6).truncatingRemainder(dividingBy: Spark.period) : 0
            let pulse = spinning ? 1 + 0.08 * sin(t * 6) : 1
            SparkShape(rotation: angle)
                .fill(CardView.claudeOrange)
                .frame(width: size, height: size)
                .scaleEffect(pulse * (appeared ? 1 : 0.2))
                .rotationEffect(.degrees(appeared ? 0 : -150))
        }
        .animation(.easeOut(duration: 0.35), value: spinning)
        .onAppear {
            withAnimation(.spring(response: 0.7, dampingFraction: 0.55).delay(0.15)) { appeared = true }
        }
    }
}

/// The three diagonal lines of a classic resize corner.
struct ResizeGrip: Shape {
    func path(in r: CGRect) -> Path {
        var p = Path()
        for f in [0.0, 0.4, 0.8] as [CGFloat] {
            p.move(to: CGPoint(x: r.maxX, y: r.minY + r.height * f))
            p.addLine(to: CGPoint(x: r.minX + r.width * f, y: r.maxY))
        }
        return p
    }
}

struct PaceBar: View {
    let used: Double?
    let target: Double?
    let scale: CGFloat
    let color: Color

    var body: some View {
        let barHeight = 8 * scale
        let markerHeight = 16 * scale
        let markerWidth = max(2, 2 * scale)
        GeometryReader { geo in
            let w = geo.size.width
            ZStack(alignment: .leading) {
                Capsule().fill(Color.primary.opacity(0.10)).frame(height: barHeight)
                if let used, used > 0 {
                    Capsule().fill(color.gradient)
                        .frame(width: max(barHeight, w * min(used, 100) / 100), height: barHeight)
                }
                if let target {
                    RoundedRectangle(cornerRadius: markerWidth / 2)
                        .fill(Color.primary.opacity(0.7))
                        .frame(width: markerWidth, height: markerHeight)
                        .offset(x: min(max(w * target / 100 - markerWidth / 2, 0), w - markerWidth))
                }
            }
            .frame(height: markerHeight)
        }
        .frame(height: markerHeight)
    }
}

/// Liquid Glass on macOS 26+, frosted material before that. Follows light/dark mode.
struct CardBackground: ViewModifier {
    let shape: RoundedRectangle

    func body(content: Content) -> some View {
        if #available(macOS 26.0, *) {
            content.glassEffect(.regular, in: shape)
        } else {
            content
                .background(.regularMaterial, in: shape)
                .overlay(shape.strokeBorder(Color.primary.opacity(0.08)))
        }
    }
}

// MARK: - Window

final class FirstClickHostingView<Content: View>: NSHostingView<Content> {
    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }
}

final class CardController {
    let model = CardModel()
    let actions = CardActions()
    private let panel: NSPanel
    private let hosting: FirstClickHostingView<CardView>
    private var settings = CardSettings.load()
    private var screen: NSScreen?
    private var dismissGeneration = 0
    private var closing = false
    private var touched = false            // moved, resized or locked: no more auto-close
    private var moveStart: (mouse: NSPoint, origin: NSPoint)?
    private var resizeStart: (mouse: NSPoint, scale: CGFloat, topLeft: NSPoint)?
    private var timers: [Timer] = []
    private var optionPoll: Timer?
    private var refreshTimer: Timer?
    var onClosed: (() -> Void)?

    var isClosing: Bool { closing }

    init() {
        panel = NSPanel(contentRect: .zero, styleMask: [.borderless, .nonactivatingPanel],
                        backing: .buffered, defer: false)
        panel.isOpaque = false
        panel.backgroundColor = .clear
        panel.hasShadow = true
        panel.level = .floating
        panel.hidesOnDeactivate = false
        panel.isReleasedWhenClosed = false
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .stationary, .ignoresCycle]

        hosting = FirstClickHostingView(rootView: CardView(model: model, actions: actions))
        hosting.sizingOptions = [.intrinsicContentSize]  // [] would measure as 0x0
        panel.contentView = hosting

        actions.close = { [weak self] in self?.closeByUser() }
        actions.toggleLock = { [weak self] in self?.toggleLock() }
        actions.moveChanged = { [weak self] in self?.moveChanged() }
        actions.moveEnded = { [weak self] in self?.moveEnded() }
        actions.resizeChanged = { [weak self] in self?.resizeChanged() }
        actions.resizeEnded = { [weak self] in self?.resizeEnded() }

        usageObserver = NotificationCenter.default.addObserver(
            forName: .usageDidChange, object: nil, queue: .main) { [weak self] _ in self?.usageDidChange() }
    }

    private var usageObserver: NSObjectProtocol?

    private func usageDidChange() {
        guard !closing, let result = UsageStore.shared.lastResult else { return }
        model.apply(result)
        DispatchQueue.main.async { [weak self] in self?.relayout(animated: true) }
    }

    // MARK: Used by the menu bar

    var isLocked: Bool { model.locked }

    func setLocked(_ locked: Bool) {
        if model.locked != locked { toggleLock() }
    }

    func resetPlacement() {
        settings.topLeft = nil
        settings.scale = 1
        settings.save()
        model.scale = 1
        screen = Screens.preferred()
        DispatchQueue.main.async { [weak self] in self?.relayout(animated: true) }
    }

    // MARK: Showing

    func present(demoPercent: Double? = nil) {
        screen = Screens.preferred()
        model.scale = clampScale(CGFloat(settings.scale))
        model.locked = settings.locked
        model.snapshot = UsageStore.shared.latest ?? UsageSnapshot.load()
        model.isFresh = false
        model.loading = true

        if let demo = demoPercent {
            let now = Date()
            var snap = model.snapshot ?? UsageSnapshot(weeklyPercent: 0, sessionPercent: nil,
                                                      resetsAt: now + 3 * oneDay,
                                                      timeZoneID: TimeZone.current.identifier, fetchedAt: now)
            snap.resetsAt = snap.currentReset(now: now)
            snap.weeklyPercent = demo
            snap.fetchedAt = now
            model.snapshot = snap
            model.isFresh = true
            model.loading = false
        } else if UsageStore.shared.isFresh, let latest = UsageStore.shared.latest {
            model.apply(.success(latest))  // the menu bar just checked; no need to ask again
            scheduleDismiss(after: 10)
        } else {
            fetch(dismissAfter: 10)
        }

        relayout()
        let final = panel.frame
        panel.setFrame(final.offsetBy(dx: 24, dy: 0), display: false)
        panel.alphaValue = 0
        panel.orderFrontRegardless()
        NSAnimationContext.runAnimationGroup { ctx in
            ctx.duration = 0.35
            ctx.timingFunction = CAMediaTimingFunction(controlPoints: 0.2, 0.9, 0.3, 1)
            panel.animator().setFrame(final, display: true)
            panel.animator().alphaValue = 1
        }

        // Keep "target by now" moving.
        addTimer(every: 60) { [weak self] in self?.model.tick = Date() }
        if model.locked { lockDidChange(showHint: false) }
        updateClickThrough()
        // Safety net in case the CLI hangs; real timing starts once data arrives.
        scheduleDismiss(after: demoPercent == nil ? 50 : 10)
    }

    /// Re-reads usage, e.g. when Claude is opened again while the card is still up.
    func refresh() {
        model.loading = true
        fetch(dismissAfter: nil)
    }

    private func fetch(dismissAfter seconds: TimeInterval?) {
        // The result reaches the card through .usageDidChange; this only times the auto-close.
        UsageStore.shared.refresh { [weak self] _ in
            guard let self, !self.closing, let seconds else { return }
            self.scheduleDismiss(after: seconds)
        }
    }

    // MARK: Layout

    private func relayout(animated: Bool = false) {
        hosting.layoutSubtreeIfNeeded()
        let size = hosting.fittingSize
        guard size.width > 0, size.height > 0 else { return }
        let topLeft = topLeftPoint(for: size)
        let frame = NSRect(x: topLeft.x, y: topLeft.y - size.height, width: size.width, height: size.height)
        if animated {
            NSAnimationContext.runAnimationGroup { ctx in
                ctx.duration = 0.25
                panel.animator().setFrame(frame, display: true)
            }
        } else {
            panel.setFrame(frame, display: true)
        }
        panel.invalidateShadow()
    }

    /// Where the card's top-left corner goes: where you left it, or the top-right of Claude's screen.
    private func topLeftPoint(for size: NSSize) -> NSPoint {
        if let saved = settings.topLeft {
            let grabArea = NSRect(x: saved.x, y: saved.y - 40, width: 80, height: 40)
            if NSScreen.screens.contains(where: { $0.frame.intersects(grabArea) }) { return saved }
        }
        let visible = (screen ?? NSScreen.main ?? NSScreen.screens.first)?.visibleFrame ?? .zero
        return NSPoint(x: visible.maxX - size.width - 4, y: visible.maxY - 4)
    }

    private func clampScale(_ value: CGFloat) -> CGFloat {
        min(max(value, CardSettings.scaleRange.lowerBound), CardSettings.scaleRange.upperBound)
    }

    // MARK: Move and resize

    private func moveChanged() {
        let mouse = NSEvent.mouseLocation
        if moveStart == nil {
            moveStart = (mouse, panel.frame.origin)
            noteTouched()
        }
        guard let start = moveStart else { return }
        panel.setFrameOrigin(NSPoint(x: start.origin.x + mouse.x - start.mouse.x,
                                     y: start.origin.y + mouse.y - start.mouse.y))
    }

    private func moveEnded() {
        moveStart = nil
        settings.topLeft = NSPoint(x: panel.frame.minX, y: panel.frame.maxY)
        settings.save()
        updateClickThrough()
    }

    private func resizeChanged() {
        let mouse = NSEvent.mouseLocation
        if resizeStart == nil {
            resizeStart = (mouse, model.scale, NSPoint(x: panel.frame.minX, y: panel.frame.maxY))
            model.resizing = true
            noteTouched()
        }
        guard let start = resizeStart else { return }
        // Dragging right or down grows the card; the top-left corner stays put.
        let delta = ((mouse.x - start.mouse.x) - (mouse.y - start.mouse.y)) / 2
        let newScale = clampScale((340 * start.scale + delta) / 340)
        guard abs(newScale - model.scale) > 0.002 else { return }
        settings.topLeft = start.topLeft
        model.scale = newScale
        relayout()
        DispatchQueue.main.async { [weak self] in self?.relayout() }
    }

    private func resizeEnded() {
        resizeStart = nil
        model.resizing = false
        settings.scale = Double(model.scale)
        settings.save()
        updateClickThrough()
    }

    // MARK: Lock (click-through)

    private func toggleLock() {
        model.locked.toggle()
        model.optionHeld = model.locked && NSEvent.modifierFlags.contains(.option)
        settings.locked = model.locked
        settings.save()
        noteTouched()
        lockDidChange(showHint: model.locked)
    }

    private func lockDidChange(showHint: Bool) {
        if model.locked {
            model.hovering = false
            startOptionPolling()
            startRefreshing()
            if showHint {
                model.showLockHint = true
                DispatchQueue.main.asyncAfter(deadline: .now() + 5) { [weak self] in
                    self?.model.showLockHint = false
                    DispatchQueue.main.async { self?.relayout() }
                }
            }
        } else {
            optionPoll?.invalidate()
            optionPoll = nil
            model.optionHeld = false
            model.showLockHint = false
        }
        updateClickThrough()
        DispatchQueue.main.async { [weak self] in self?.relayout() }
    }

    /// While locked, ⌥ Option makes the card clickable. Reading the modifier state needs no permissions.
    private func startOptionPolling() {
        guard optionPoll == nil else { return }
        let timer = Timer(timeInterval: 0.1, repeats: true) { [weak self] _ in
            guard let self else { return }
            let held = NSEvent.modifierFlags.contains(.option)
            // Don't drop the mouse in the middle of a drag.
            if !held && (self.moveStart != nil || self.resizeStart != nil) { return }
            if held != self.model.optionHeld {
                self.model.optionHeld = held
                if !held { self.model.hovering = false }
                self.updateClickThrough()
            }
        }
        RunLoop.main.add(timer, forMode: .common)
        optionPoll = timer
    }

    private func updateClickThrough() {
        panel.ignoresMouseEvents = model.clickThrough
    }

    // MARK: Staying open

    private func noteTouched() {
        touched = true
        dismissGeneration += 1  // cancels a pending auto-close
        startRefreshing()
    }

    /// A card that stays on screen re-reads usage every 5 minutes.
    private func startRefreshing() {
        guard refreshTimer == nil else { return }
        refreshTimer = addTimer(every: 300) { [weak self] in self?.refresh() }
    }

    @discardableResult
    private func addTimer(every seconds: TimeInterval, _ block: @escaping () -> Void) -> Timer {
        let timer = Timer(timeInterval: seconds, repeats: true) { _ in block() }
        RunLoop.main.add(timer, forMode: .common)
        timers.append(timer)
        return timer
    }

    private func scheduleDismiss(after seconds: TimeInterval) {
        if touched || model.locked || CommandLine.arguments.contains("--keep") { return }
        dismissGeneration += 1
        let generation = dismissGeneration
        DispatchQueue.main.asyncAfter(deadline: .now() + seconds) { [weak self] in
            guard let self, generation == self.dismissGeneration else { return }
            if self.model.hovering {
                self.scheduleDismiss(after: 2)
            } else {
                self.dismiss()
            }
        }
    }

    /// The ✕ button: closing a locked card also unlocks it, so it won't come back by itself.
    private func closeByUser() {
        if settings.locked {
            settings.locked = false
            settings.save()
        }
        dismiss()
    }

    func dismiss() {
        guard !closing else { return }
        closing = true
        timers.forEach { $0.invalidate() }
        if let usageObserver { NotificationCenter.default.removeObserver(usageObserver) }
        optionPoll?.invalidate()
        panel.ignoresMouseEvents = true
        NSAnimationContext.runAnimationGroup({ ctx in
            ctx.duration = 0.25
            panel.animator().alphaValue = 0
            panel.animator().setFrame(panel.frame.offsetBy(dx: 24, dy: 0), display: true)
        }, completionHandler: { [weak self] in
            self?.panel.orderOut(nil)
            self?.onClosed?()
        })
    }
}

// MARK: - Screens

enum Screens {
    /// Claude's largest visible window, in AppKit screen coordinates.
    static func claudeWindowFrame() -> NSRect? {
        guard let pid = NSRunningApplication.runningApplications(withBundleIdentifier: watchedBundleID)
                .first?.processIdentifier,
              let info = CGWindowListCopyWindowInfo([.optionOnScreenOnly, .excludeDesktopElements],
                                                    kCGNullWindowID) as? [[String: Any]]
        else { return nil }
        let primaryHeight = NSScreen.screens.first?.frame.maxY ?? 0
        let frames = info.compactMap { w -> NSRect? in
            guard (w[kCGWindowOwnerPID as String] as? NSNumber)?.int32Value == pid,
                  (w[kCGWindowLayer as String] as? NSNumber)?.intValue == 0,
                  let dict = w[kCGWindowBounds as String] as? NSDictionary,
                  let r = CGRect(dictionaryRepresentation: dict),
                  r.width > 200, r.height > 200
            else { return nil }
            // Window list uses top-left origin on the primary display; AppKit uses bottom-left.
            return NSRect(x: r.minX, y: primaryHeight - r.maxY, width: r.width, height: r.height)
        }
        return frames.max { $0.width * $0.height < $1.width * $1.height }
    }

    /// The screen Claude opened on; otherwise the one under the mouse.
    static func preferred() -> NSScreen? {
        if let window = claudeWindowFrame(),
           let screen = NSScreen.screens.first(where: { $0.frame.contains(NSPoint(x: window.midX, y: window.midY)) }) {
            return screen
        }
        let mouse = NSEvent.mouseLocation
        return NSScreen.screens.first { NSMouseInRect(mouse, $0.frame, false) }
            ?? NSScreen.main ?? NSScreen.screens.first
    }
}

// MARK: - Menu bar

/// The menu's top item: a small version of the card.
struct MenuSummaryView: View {
    let snapshot: UsageSnapshot?
    let error: FetchError?
    let refreshing: Bool

    var body: some View {
        let now = Date()
        VStack(alignment: .leading, spacing: 7) {
            if let snap = snapshot {
                let pace = Pace(reset: snap.currentReset(now: now), now: now)
                let used = snap.isSameWeek(now: now) ? snap.weeklyPercent : nil
                let verdict = used.map { Verdict(used: $0, pace: pace, resetDay: Self.format(pace.reset, snap, "EEEE")) }

                HStack(alignment: .firstTextBaseline, spacing: 5) {
                    Text("Weekly").font(.system(size: 12, weight: .semibold))
                    Text("day \(pace.day) of 7").font(.system(size: 11)).foregroundStyle(.secondary)
                    Spacer()
                    Text(used.map { "\(Int($0.rounded()))%" } ?? "–")
                        .font(.system(size: 15, weight: .semibold, design: .rounded)).monospacedDigit()
                    Text("/ \(Int(pace.target.rounded()))% target")
                        .font(.system(size: 11)).foregroundStyle(.secondary)
                }
                PaceBar(used: used, target: pace.target, scale: 0.75, color: verdict?.color ?? .secondary)
                if let verdict {
                    HStack(spacing: 5) {
                        Image(systemName: verdict.symbol).foregroundStyle(verdict.color)
                        Text(verdict.text)
                    }
                    .font(.system(size: 11, weight: .medium))
                }

                if let session = SessionPace(snapshot: snap, now: now) {
                    Divider().padding(.vertical, 2)
                    HStack(alignment: .firstTextBaseline, spacing: 5) {
                        Text("5-hour").font(.system(size: 12, weight: .semibold))
                        Text(session.resetText(now: now)).font(.system(size: 11)).foregroundStyle(.secondary)
                        Spacer()
                        Text("\(Int(session.used.rounded()))%")
                            .font(.system(size: 15, weight: .semibold, design: .rounded)).monospacedDigit()
                    }
                    PaceBar(used: session.used, target: session.target, scale: 0.75, color: session.color)
                }

                Text(footer(snap, pace: pace, now: now))
                    .font(.system(size: 10))
                    .foregroundStyle(.tertiary)
                    .padding(.top, 1)
            } else if refreshing {
                HStack(spacing: 8) {
                    ProgressView().controlSize(.small)
                    Text("Checking your usage…").font(.system(size: 12)).foregroundStyle(.secondary)
                }
            } else {
                Text(error?.message ?? "No usage data yet.").font(.system(size: 12))
            }
        }
        .padding(.horizontal, 14)
        .padding(.vertical, 8)
        .frame(width: 300, alignment: .leading)
    }

    private func footer(_ snap: UsageSnapshot, pace: Pace, now: Date) -> String {
        let week = "Week resets \(Self.format(pace.reset, snap, "EEE h:mm a"))"
        if refreshing { return "\(week)  ·  updating…" }
        if error != nil { return "\(week)  ·  couldn't refresh" }
        let rel = RelativeDateTimeFormatter()
        rel.unitsStyle = .short
        return "\(week)  ·  updated \(rel.localizedString(for: snap.fetchedAt, relativeTo: now))"
    }

    static func format(_ date: Date, _ snap: UsageSnapshot, _ pattern: String) -> String {
        let f = DateFormatter()
        f.timeZone = snap.timeZone
        f.dateFormat = pattern
        return f.string(from: date)
    }
}

final class StatusItemController: NSObject, NSMenuDelegate {
    enum BarText: String, CaseIterable {
        case weekly, session, both, iconOnly
        var title: String {
            switch self {
            case .weekly: return "Weekly %"
            case .session: return "5-Hour %"
            case .both: return "Both"
            case .iconOnly: return "Icon Only"
            }
        }
    }
    static let barTextKey = "menuBarText"

    private let item = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
    private let menu = NSMenu()
    private let summaryItem = NSMenuItem()
    private let lockItem = NSMenuItem()
    private let barTextMenu = NSMenu()
    private weak var app: AppDelegate?
    private var spinTimer: Timer?
    private var angle = 0.0
    private var minuteTimer: Timer?

    init(app: AppDelegate) {
        self.app = app
        super.init()
        UserDefaults.standard.register(defaults: [Self.barTextKey: BarText.weekly.rawValue])
        buildMenu()
        item.menu = menu
        item.button?.imagePosition = .imageLeading
        NotificationCenter.default.addObserver(self, selector: #selector(refreshStarted),
                                               name: .usageRefreshStarted, object: nil)
        NotificationCenter.default.addObserver(self, selector: #selector(usageChanged),
                                               name: .usageDidChange, object: nil)
        let timer = Timer(timeInterval: 60, repeats: true) { [weak self] _ in self?.updateButton() }
        RunLoop.main.add(timer, forMode: .common)
        minuteTimer = timer
        updateButton()
        updateSummary()
        DispatchQueue.main.asyncAfter(deadline: .now() + 2) { [weak self] in
            guard let self, let frame = self.item.button?.window?.frame else { return }
            log("menu bar icon \(self.item.isVisible ? "visible" : "hidden") at x=\(Int(frame.minX)) y=\(Int(frame.minY)) w=\(Int(frame.width))")
        }
    }

    private var barText: BarText {
        BarText(rawValue: UserDefaults.standard.string(forKey: Self.barTextKey) ?? "") ?? .weekly
    }

    private func buildMenu() {
        menu.delegate = self
        menu.autoenablesItems = false
        menu.addItem(summaryItem)
        menu.addItem(.separator())
        menu.addItem(makeItem("Show Card", #selector(showCard)))
        lockItem.target = self
        lockItem.action = #selector(toggleLock)
        menu.addItem(lockItem)
        menu.addItem(makeItem("Reset Card Position & Size", #selector(resetCard)))
        menu.addItem(makeItem("Refresh Now", #selector(refreshNow)))
        menu.addItem(.separator())
        let barTextItem = NSMenuItem(title: "Show in Menu Bar", action: nil, keyEquivalent: "")
        for option in BarText.allCases {
            let choice = makeItem(option.title, #selector(chooseBarText(_:)))
            choice.representedObject = option.rawValue
            barTextMenu.addItem(choice)
        }
        barTextItem.submenu = barTextMenu
        menu.addItem(barTextItem)
        menu.addItem(.separator())
        menu.addItem(makeItem("Quit Claude Pace", #selector(quit)))
        updateLockItem()
    }

    private func makeItem(_ title: String, _ action: Selector) -> NSMenuItem {
        let menuItem = NSMenuItem(title: title, action: action, keyEquivalent: "")
        menuItem.target = self
        return menuItem
    }

    // MARK: Button

    func updateButton() {
        guard let button = item.button else { return }
        button.image = Self.sparkImage(angle: angle)
        let now = Date()
        let snap = UsageStore.shared.latest
        let weekly = snap.flatMap { $0.isSameWeek(now: now) ? $0.weeklyPercent : nil }
        let session = snap.flatMap { SessionPace(snapshot: $0, now: now) }
        func pct(_ value: Double?) -> String { value.map { "\(Int($0.rounded()))%" } ?? "–" }

        let text: String
        switch barText {
        case .weekly: text = pct(weekly)
        case .session: text = pct(session?.used)
        case .both: text = "\(pct(weekly)) · 5h \(pct(session?.used))"
        case .iconOnly: text = ""
        }
        button.title = text.isEmpty ? "" : " " + text
        button.font = .monospacedDigitSystemFont(ofSize: NSFont.systemFontSize, weight: .regular)

        var tint: NSColor?
        if let snap, let weekly {
            tint = Verdict(used: weekly, pace: Pace(reset: snap.currentReset(now: now), now: now), resetDay: "").menuBarTint
        }
        if let session, session.used >= 90 { tint = .systemRed }
        button.contentTintColor = tint
        button.toolTip = "Claude: \(pct(weekly)) of the weekly limit, \(pct(session?.used)) of the 5-hour limit"
    }

    /// The spark as a template image, so it follows the menu bar's light/dark look.
    static func sparkImage(angle: Double) -> NSImage {
        let image = NSImage(size: NSSize(width: 18, height: 18), flipped: false) { rect in
            guard let ctx = NSGraphicsContext.current?.cgContext else { return false }
            ctx.addPath(Spark.path(in: rect.insetBy(dx: 1.5, dy: 1.5), rotation: angle))
            ctx.setFillColor(NSColor.black.cgColor)
            ctx.fillPath()
            return true
        }
        image.isTemplate = true
        image.accessibilityDescription = "Claude Pace"
        return image
    }

    // MARK: Spinning while usage is checked

    @objc private func refreshStarted() {
        updateSummary()
        guard spinTimer == nil else { return }
        let timer = Timer(timeInterval: 1.0 / 30, repeats: true) { [weak self] _ in self?.spinStep() }
        RunLoop.main.add(timer, forMode: .common)
        spinTimer = timer
    }

    private func spinStep() {
        angle += 0.085
        if angle >= Spark.period {
            angle -= Spark.period
            // Stop on a resting pose (the spark looks the same every 72°).
            if !UsageStore.shared.isRefreshing {
                angle = 0
                spinTimer?.invalidate()
                spinTimer = nil
            }
        }
        item.button?.image = Self.sparkImage(angle: angle)
    }

    @objc private func usageChanged() {
        updateButton()
        updateSummary()
    }

    // MARK: Menu

    func menuWillOpen(_ menu: NSMenu) {
        guard menu === self.menu else { return }
        updateSummary()
        updateLockItem()
        for choice in barTextMenu.items {
            choice.state = (choice.representedObject as? String) == barText.rawValue ? .on : .off
        }
        if !UsageStore.shared.isFresh { UsageStore.shared.refresh() }
    }

    private func updateSummary() {
        let view = NSHostingView(rootView: MenuSummaryView(snapshot: UsageStore.shared.latest,
                                                           error: UsageStore.shared.lastError,
                                                           refreshing: UsageStore.shared.isRefreshing))
        view.frame = NSRect(origin: .zero, size: view.fittingSize)
        summaryItem.view = view
    }

    private func updateLockItem() {
        lockItem.title = (app?.visibleCard?.isLocked ?? false) ? "Unlock Card" : "Lock Card on Screen"
    }

    @objc private func showCard() { app?.showCardFromMenu() }
    @objc private func toggleLock() { app?.toggleLockFromMenu() }
    @objc private func resetCard() { app?.resetCardFromMenu() }
    @objc private func refreshNow() { UsageStore.shared.refresh() }
    @objc private func quit() { NSApp.terminate(nil) }

    @objc private func chooseBarText(_ sender: NSMenuItem) {
        guard let raw = sender.representedObject as? String else { return }
        UserDefaults.standard.set(raw, forKey: Self.barTextKey)
        updateButton()
    }
}

// MARK: - App

final class AppDelegate: NSObject, NSApplicationDelegate {
    enum Mode { case watch, once }
    var mode: Mode = .watch
    var demoPercent: Double?
    private var card: CardController?
    private var statusItem: StatusItemController?
    private var refreshTimer: Timer?

    /// The card on screen, if any.
    var visibleCard: CardController? {
        guard let card, !card.isClosing else { return nil }
        return card
    }

    func applicationDidFinishLaunching(_ notification: Notification) {
        switch mode {
        case .once:
            show { NSApp.terminate(nil) }
        case .watch:
            log("watching for \(watchedBundleID)")
            NSWorkspace.shared.notificationCenter.addObserver(
                self, selector: #selector(appDidLaunch(_:)),
                name: NSWorkspace.didLaunchApplicationNotification, object: nil)

            statusItem = StatusItemController(app: self)
            UsageStore.shared.refresh()
            // Keep the menu bar number current.
            let timer = Timer(timeInterval: 600, repeats: true) { _ in UsageStore.shared.refresh() }
            RunLoop.main.add(timer, forMode: .common)
            refreshTimer = timer

            // A locked card stays on screen, even after a restart.
            if CardSettings.load().locked {
                log("card is locked, showing it")
                show()
            }
        }
    }

    @objc private func appDidLaunch(_ note: Notification) {
        guard let app = note.userInfo?[NSWorkspace.applicationUserInfoKey] as? NSRunningApplication,
              app.bundleIdentifier == watchedBundleID else { return }
        log("\(watchedBundleID) launched")
        if let card = visibleCard {
            log("card already on screen, refreshing it")
            card.refresh()
            return
        }
        showWhenClaudeWindowAppears(attemptsLeft: 10)
    }

    /// Waits (up to ~5 s) for Claude's window so the card lands on the same screen, just after it.
    private func showWhenClaudeWindowAppears(attemptsLeft: Int) {
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.5) { [weak self] in
            guard let self else { return }
            if Screens.claudeWindowFrame() != nil || attemptsLeft <= 1 {
                log("showing card on \(Screens.preferred()?.localizedName ?? "unknown screen")")
                DispatchQueue.main.asyncAfter(deadline: .now() + 0.4) { self.show() }
            } else {
                self.showWhenClaudeWindowAppears(attemptsLeft: attemptsLeft - 1)
            }
        }
    }

    // MARK: Menu actions

    func showCardFromMenu() {
        if let card = visibleCard { card.refresh() } else { show() }
    }

    func toggleLockFromMenu() {
        if let card = visibleCard {
            card.setLocked(!card.isLocked)
        } else {
            var settings = CardSettings.load()
            settings.locked = true
            settings.save()
            show()
        }
    }

    func resetCardFromMenu() {
        if let card = visibleCard { card.resetPlacement() } else { CardSettings.resetPlacement() }
    }

    private func show(then done: (() -> Void)? = nil) {
        card?.dismiss()
        let controller = CardController()
        controller.onClosed = { [weak self, weak controller] in
            if self?.card === controller { self?.card = nil }
            done?()
        }
        card = controller
        controller.present(demoPercent: demoPercent)
    }
}

func printUsage() -> Int32 {
    switch UsageFetcher.fetch() {
    case .success(let snap):
        snap.save()
        let now = Date()
        let pace = Pace(reset: snap.currentReset(now: now), now: now)
        let f = DateFormatter()
        f.timeZone = snap.timeZone
        f.dateFormat = "EEE MMM d, h:mm a zzz"
        print("Weekly used : \(snap.weeklyPercent)%")
        print("Target now  : \(String(format: "%.1f", pace.target))%  (day \(pace.day) of 7)")
        print("Resets      : \(f.string(from: pace.reset))")
        print("Days left   : \(String(format: "%.2f", pace.daysLeft))")
        if let s = snap.sessionPercent { print("Session     : \(s)%") }
        return 0
    case .failure(let e):
        print("Error: \(e.message)")
        if let hint = e.hint { print(hint) }
        return 1
    }
}

@main
enum Main {
    static let delegate = AppDelegate()

    static func main() {
        let args = CommandLine.arguments
        if args.contains("--print") { exit(printUsage()) }

        if let i = args.firstIndex(of: "--demo") {
            delegate.demoPercent = (i + 1 < args.count ? Double(args[i + 1]) : nil) ?? 50
            delegate.mode = .once
        } else if args.contains("--show") {
            delegate.mode = .once
        }

        let app = NSApplication.shared
        app.setActivationPolicy(.accessory)
        app.delegate = delegate
        app.run()
    }
}
