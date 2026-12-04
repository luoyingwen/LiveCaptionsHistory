import Foundation

public struct CaptionReading: Equatable, Sendable {
    public let state: String
    public let text: String?
    public let sourceClosed: Bool
    public let isFinal: Bool
    public let languages: [String]?
    public let language: String?
    public let generation: Int64

    public init(
        state: String,
        text: String? = nil,
        sourceClosed: Bool = false,
        isFinal: Bool = false,
        languages: [String]? = nil,
        language: String? = nil,
        generation: Int64 = 0
    ) {
        self.state = state
        self.text = text
        self.sourceClosed = sourceClosed
        self.isFinal = isFinal
        self.languages = languages
        self.language = language
        self.generation = generation
    }
}

/// Manages the lifecycle and JSON-line stdin/stdout protocol of the SpeechBackendHost child process.
public final class CaptionReader: @unchecked Sendable {
    private struct RequestSettings {
        let generation: Int64
        let paused: Bool
        let language: String?
    }

    private let lock = NSLock()
    private let hostPath: String
    private let extraArguments: [String]
    private var generation: Int64 = 0
    private var paused = false
    private var started = false
    private var disposed = false
    private var language: String?

    private var activeProcess: Process?
    private var activeStdin: FileHandle?
    private var activeTask: Task<Void, Never>?
    private var disposeTask: Task<Void, Never>?

    public var onReading: (@Sendable (CaptionReading) -> Void)?

    public static func defaultHostPath() -> String {
        let execURL = URL(fileURLWithPath: Bundle.main.executablePath ?? CommandLine.arguments[0]).deletingLastPathComponent()
        return execURL.appendingPathComponent("engine/SpeechBackendHost").path
    }

    public init(hostPath: String = CaptionReader.defaultHostPath(), extraArguments: [String] = []) {
        signal(SIGPIPE, SIG_IGN)
        self.hostPath = hostPath
        self.extraArguments = extraArguments
    }

    public func start() {
        lock.lock()
        guard !started && !disposed else {
            lock.unlock()
            return
        }
        started = true
        let settings = nextSettingsLocked()
        lock.unlock()
        launchSession(settings)
    }

    public func pause() {
        lock.lock()
        guard !disposed else {
            lock.unlock()
            return
        }
        paused = true
        let settings = nextSettingsLocked()
        lock.unlock()
        launchSession(settings)
    }

    public func resume() {
        lock.lock()
        guard !disposed else {
            lock.unlock()
            return
        }
        paused = false
        let settings = nextSettingsLocked()
        lock.unlock()
        launchSession(settings)
    }

    public func restart() {
        lock.lock()
        guard !disposed else {
            lock.unlock()
            return
        }
        let settings = nextSettingsLocked()
        lock.unlock()
        launchSession(settings)
    }

    public func setLanguage(_ newLanguage: String) {
        lock.lock()
        guard !disposed else {
            lock.unlock()
            return
        }
        if let cur = language, cur.caseInsensitiveCompare(newLanguage) == .orderedSame {
            lock.unlock()
            return
        }
        language = newLanguage
        let settings = nextSettingsLocked()
        lock.unlock()
        launchSession(settings)
    }

    public func isCurrent(_ reading: CaptionReading) -> Bool {
        lock.lock()
        defer { lock.unlock() }
        return !disposed && reading.generation == generation
    }

    /// Non-blocking disposal request: returns immediately and shares a single cleanup task across repeated calls.
    public func disposeAsync() -> Task<Void, Never> {
        lock.lock()
        if let existing = disposeTask {
            lock.unlock()
            return existing
        }
        disposed = true
        generation += 1
        let prevTask = activeTask
        let prevProc = activeProcess
        let prevStdin = activeStdin
        activeTask = nil
        activeProcess = nil
        activeStdin = nil

        let task = Task.detached(priority: .userInitiated) {
            prevTask?.cancel()
            if let proc = prevProc {
                await Self.stopOwnedProcess(proc, stdin: prevStdin)
            }
            await prevTask?.value
        }
        disposeTask = task
        lock.unlock()
        return task
    }

    private func nextSettingsLocked() -> RequestSettings {
        generation += 1
        let settings = RequestSettings(generation: generation, paused: paused, language: language)
        let state = paused ? "已暂停，识别引擎正在停止…" : "正在连接本机识别引擎…"
        let callback = onReading
        DispatchQueue.global(qos: .userInitiated).async {
            callback?(CaptionReading(state: state, sourceClosed: true, generation: settings.generation))
        }
        return settings
    }

    private func publish(_ settings: RequestSettings, _ reading: CaptionReading) {
        lock.lock()
        guard !disposed && settings.generation == generation else {
            lock.unlock()
            return
        }
        let callback = onReading
        lock.unlock()
        callback?(CaptionReading(
            state: reading.state,
            text: reading.text,
            sourceClosed: reading.sourceClosed,
            isFinal: reading.isFinal,
            languages: reading.languages,
            language: reading.language,
            generation: settings.generation
        ))
    }

    private func launchSession(_ settings: RequestSettings) {
        lock.lock()
        let prevTask = activeTask
        let prevProc = activeProcess
        let prevStdin = activeStdin
        activeProcess = nil
        activeStdin = nil

        let newTask = Task.detached(priority: .userInitiated) { [weak self] in
            prevTask?.cancel()
            if let proc = prevProc {
                await Self.stopOwnedProcess(proc, stdin: prevStdin)
            }
            await prevTask?.value

            guard let self else { return }
            if Task.isCancelled { return }
            if settings.paused {
                self.publish(settings, CaptionReading(state: "已暂停，音频采集已停止", sourceClosed: true))
                return
            }
            await self.runSession(settings)
        }
        activeTask = newTask
        lock.unlock()
    }

    private func runSession(_ settings: RequestSettings) async {
        guard FileManager.default.isExecutableFile(atPath: hostPath) else {
            publish(settings, CaptionReading(state: "找不到本机识别引擎，请重新构建或完整解压应用。", sourceClosed: true))
            return
        }

        let process = Process()
        process.executableURL = URL(fileURLWithPath: hostPath)
        process.currentDirectoryURL = URL(fileURLWithPath: hostPath).deletingLastPathComponent()

        var args = ["--parent", "\(ProcessInfo.processInfo.processIdentifier)"]
        if let lang = settings.language {
            args.append(contentsOf: ["--language", lang])
        }
        args.append(contentsOf: extraArguments)
        process.arguments = args

        let stdinPipe = Pipe()
        let stdoutPipe = Pipe()
        let stderrPipe = Pipe()
        process.standardInput = stdinPipe
        process.standardOutput = stdoutPipe
        process.standardError = stderrPipe

        do {
            try process.run()
        } catch {
            publish(settings, CaptionReading(state: "无法连接识别引擎：\(error.localizedDescription)", sourceClosed: true))
            return
        }

        let accepted = lock.withLock { () -> Bool in
            if disposed || settings.generation != generation {
                return false
            }
            activeProcess = process
            activeStdin = stdinPipe.fileHandleForWriting
            return true
        }
        if !accepted {
            await Self.stopOwnedProcess(process, stdin: stdinPipe.fileHandleForWriting)
            return
        }

        var reportedError = false
        let stdoutHandle = stdoutPipe.fileHandleForReading

        // Read lines from stdout until EOF or cancellation.
        await withTaskCancellationHandler {
            var buffer = Data()
            while !Task.isCancelled {
                let chunk = stdoutHandle.availableData
                if chunk.isEmpty { break }
                buffer.append(chunk)
                while let nlIndex = buffer.firstIndex(of: 0x0A) {
                    let lineData = buffer[..<nlIndex]
                    buffer.removeSubrange(...nlIndex)
                    guard let line = String(data: lineData, encoding: .utf8)?
                        .trimmingCharacters(in: .whitespacesAndNewlines),
                          !line.isEmpty else { continue }
                    if handleMessageLine(line, settings: settings, reportedError: &reportedError) {
                        return
                    }
                }
            }
        } onCancel: {
            Task.detached {
                await Self.stopOwnedProcess(process, stdin: stdinPipe.fileHandleForWriting)
            }
        }

        await Self.stopOwnedProcess(process, stdin: stdinPipe.fileHandleForWriting)
        if !Task.isCancelled && !reportedError {
            publish(settings, CaptionReading(state: "识别引擎已退出，已有记录已保留；点击重新连接可重试。", sourceClosed: true))
        }
    }

    private func handleMessageLine(_ line: String, settings: RequestSettings, reportedError: inout Bool) -> Bool {
        guard let data = line.data(using: .utf8),
              let root = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let kind = root["kind"] as? String else {
            return false
        }
        switch kind {
        case "ready":
            let lang = root["language"] as? String
            let langs = root["languages"] as? [String] ?? []
            lock.lock()
            if settings.generation == generation { language = lang }
            lock.unlock()
            publish(settings, CaptionReading(
                state: "已连接本机引擎，等待系统声音…",
                languages: langs,
                language: lang
            ))
            return false
        case "caption":
            let text = root["text"] as? String
            let isFinal = root["final"] as? Bool ?? false
            publish(settings, CaptionReading(
                state: "已连接本机引擎 · 正在转写",
                text: text,
                isFinal: isFinal
            ))
            return false
        case "error":
            reportedError = true
            let msg = root["message"] as? String ?? "识别引擎发生错误"
            publish(settings, CaptionReading(state: msg, sourceClosed: true))
            return true
        default:
            return false
        }
    }

    /// Graceful stop budget: 1 second after sending {"command":"stop"}, then SIGKILL with bounded confirmation.
    static func stopOwnedProcess(_ process: Process, stdin: FileHandle?) async {
        signal(SIGPIPE, SIG_IGN)
        if let stdin {
            if process.isRunning, let data = "{\"command\":\"stop\"}\n".data(using: .utf8) {
                try? stdin.write(contentsOf: data)
            }
            try? stdin.close()
        }

        let deadline = Date().addingTimeInterval(1.0)
        while process.isRunning && Date() < deadline {
            try? await Task.sleep(nanoseconds: 20_000_000)
        }

        if process.isRunning {
            kill(process.processIdentifier, SIGKILL)
            let killDeadline = Date().addingTimeInterval(0.4)
            while process.isRunning && Date() < killDeadline {
                try? await Task.sleep(nanoseconds: 20_000_000)
            }
        }
    }
}

public final class SessionStore {
    public static var sessionsDirectory: URL {
        let base = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask).first
            ?? FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent("Library/Application Support", isDirectory: true)
        return base.appendingPathComponent("LiveCaptionsHistory/Sessions", isDirectory: true)
    }

    public let fileURL: URL
    private var lastSavedText: String = ""

    public init(directory: URL = SessionStore.sessionsDirectory) {
        let f = DateFormatter()
        f.dateFormat = "yyyy-MM-dd_HH-mm-ss"
        self.fileURL = directory.appendingPathComponent("captions-\(f.string(from: Date())).txt")
    }

    @discardableResult
    public func saveIfChanged(_ text: String) throws -> Bool {
        guard !text.isEmpty, text != lastSavedText else { return false }
        try FileManager.default.createDirectory(at: fileURL.deletingLastPathComponent(), withIntermediateDirectories: true)
        try text.write(to: fileURL, atomically: true, encoding: .utf8)
        lastSavedText = text
        return true
    }
}
