import Foundation
@preconcurrency import Speech
import ScreenCaptureKit
@preconcurrency import AVFoundation
import CoreMedia
import LiveCaptionsCore

// Ensure unbuffered stdout for JSON-line IPC and ignore SIGPIPE on parent exit.
signal(SIGPIPE, SIG_IGN)
setbuf(stdout, nil)

private let emitLock = NSLock()

func emitJSON(_ object: [String: Any]) {
    guard let data = try? JSONSerialization.data(withJSONObject: object, options: []),
          var str = String(data: data, encoding: .utf8) else { return }
    str.append("\n")
    emitLock.lock()
    fputs(str, stdout)
    fflush(stdout)
    emitLock.unlock()
}

func emitReady(languages: [String], language: String) {
    emitJSON(["kind": "ready", "languages": languages, "language": language])
}

func emitCaption(text: String, isFinal: Bool) {
    emitJSON(["kind": "caption", "text": text, "final": isFinal])
}

func emitError(_ message: String) {
    emitJSON(["kind": "error", "message": message])
}

func canonicalLocale(_ id: String) -> String {
    id.replacingOccurrences(of: "_", with: "-")
}

// MARK: - CLI Argument Parsing

let rawArgs = Array(CommandLine.arguments.dropFirst())
var parentPid: pid_t = 0
var requestedLanguage: String?
var audioFilePath: String?
var lifecycleTestMode: String?

var argIndex = 0
while argIndex < rawArgs.count {
    switch rawArgs[argIndex] {
    case "--parent":
        if argIndex + 1 < rawArgs.count, let pid = Int32(rawArgs[argIndex + 1]) {
            parentPid = pid
            argIndex += 2
        } else { argIndex += 1 }
    case "--language":
        if argIndex + 1 < rawArgs.count {
            requestedLanguage = rawArgs[argIndex + 1]
            argIndex += 2
        } else { argIndex += 1 }
    case "--audio-file":
        if argIndex + 1 < rawArgs.count {
            audioFilePath = rawArgs[argIndex + 1]
            argIndex += 2
        } else { argIndex += 1 }
    case "--test-lifecycle-mode":
        if argIndex + 1 < rawArgs.count {
            lifecycleTestMode = rawArgs[argIndex + 1]
            argIndex += 2
        } else { argIndex += 1 }
    default:
        argIndex += 1
    }
}

// MARK: - Lifecycle Test Harness Mode (mirrors Windows LiveCaptionsHistory.LifecycleTests)

if let mode = lifecycleTestMode {
    let folder = ProcessInfo.processInfo.environment["CAPTION_LIFECYCLE_TEST"] ?? ""
    try? "\(ProcessInfo.processInfo.processIdentifier)".write(
        toFile: (folder as NSString).appendingPathComponent("pid"),
        atomically: true,
        encoding: .utf8
    )
    if mode != "startup" {
        emitReady(languages: ["en-US"], language: "en-US")
    }
    _ = readLine()
    try? "yes".write(
        toFile: (folder as NSString).appendingPathComponent("stop-received"),
        atomically: true,
        encoding: .utf8
    )
    if mode == "hang" {
        while true { Thread.sleep(forTimeInterval: 60) }
    }
    exit(0)
}

// MARK: - Parent Process Watchdog & Stdin Stop Listener

final class StopCoordinator: @unchecked Sendable {
    private let lock = NSLock()
    private var stopped = false
    private var callbacks: [() -> Void] = []

    var isStopped: Bool {
        lock.withLock { stopped }
    }

    func onStop(_ cb: @escaping () -> Void) {
        let already = lock.withLock { () -> Bool in
            if stopped { return true }
            callbacks.append(cb)
            return false
        }
        if already { cb() }
    }

    func triggerStop() {
        let cbs = lock.withLock { () -> [() -> Void] in
            if stopped { return [] }
            stopped = true
            let list = callbacks
            callbacks.removeAll()
            return list
        }
        for cb in cbs { cb() }
    }
}

let stopCoordinator = StopCoordinator()

if parentPid > 0 {
    DispatchQueue.global(qos: .utility).async {
        while true {
            if kill(parentPid, 0) != 0 && errno == ESRCH {
                _exit(0)
            }
            Thread.sleep(forTimeInterval: 0.25)
        }
    }
}

DispatchQueue.global(qos: .userInitiated).async {
    while let line = readLine() {
        if line.contains("stop") {
            stopCoordinator.triggerStop()
            return
        }
    }
    // EOF on stdin (only trigger stop in live mode; audio-file mode exits naturally on completion)
    if audioFilePath == nil {
        stopCoordinator.triggerStop()
    }
}

// MARK: - System Audio Capture via ScreenCaptureKit

final class SystemAudioCapture: NSObject, SCStreamOutput, SCStreamDelegate, @unchecked Sendable {
    private let queue = DispatchQueue(label: "LiveCaptionsHistory.SystemAudio", qos: .userInitiated)
    private var stream: SCStream?
    private let onSampleBuffer: (CMSampleBuffer) -> Void
    private let onError: (String) -> Void

    init(onSampleBuffer: @escaping (CMSampleBuffer) -> Void, onError: @escaping (String) -> Void) {
        self.onSampleBuffer = onSampleBuffer
        self.onError = onError
    }

    func start() async throws {
        let content: SCShareableContent
        do {
            content = try await SCShareableContent.excludingDesktopWindows(false, onScreenWindowsOnly: false)
        } catch {
            throw NSError(
                domain: "LiveCaptionsHistory",
                code: 1001,
                userInfo: [NSLocalizedDescriptionKey: "需要「屏幕与系统音频录制」权限才能采集电脑播放的声音。请在「系统设置 → 隐私与安全性 → 屏幕与系统音频录制」中允许 LiveCaptionsHistory，然后点击「重新连接」。"]
            )
        }
        guard let display = content.displays.first else {
            throw NSError(
                domain: "LiveCaptionsHistory",
                code: 1002,
                userInfo: [NSLocalizedDescriptionKey: "未检测到可用的显示器以启动系统音频采集。"]
            )
        }

        let filter = SCContentFilter(display: display, excludingWindows: [])
        let config = SCStreamConfiguration()
        config.capturesAudio = true
        config.excludesCurrentProcessAudio = true
        config.sampleRate = 48000
        config.channelCount = 2
        // Minimal video frame configuration to keep overhead near zero while capturing system audio.
        config.width = 2
        config.height = 2
        config.minimumFrameInterval = CMTime(value: 1, timescale: 1)

        let scStream = SCStream(filter: filter, configuration: config, delegate: self)
        try scStream.addStreamOutput(self, type: .audio, sampleHandlerQueue: queue)
        try await scStream.startCapture()
        self.stream = scStream
    }

    func stop() async {
        guard let stream else { return }
        self.stream = nil
        try? await stream.stopCapture()
    }

    func stream(_ stream: SCStream, didOutputSampleBuffer sampleBuffer: CMSampleBuffer, of outputType: SCStreamOutputType) {
        guard outputType == .audio, sampleBuffer.isValid else { return }
        onSampleBuffer(sampleBuffer)
    }

    func stream(_ stream: SCStream, didStopWithError error: Error) {
        if !stopCoordinator.isStopped {
            onError("系统音频采集已中断：\(error.localizedDescription)")
        }
    }
}

// MARK: - CMSampleBuffer -> AVAudioPCMBuffer Helper

func makePCMBuffer(from sampleBuffer: CMSampleBuffer) -> AVAudioPCMBuffer? {
    guard let formatDesc = CMSampleBufferGetFormatDescription(sampleBuffer),
          let asbd = CMAudioFormatDescriptionGetStreamBasicDescription(formatDesc) else {
        return nil
    }
    var mutableASBD = asbd.pointee
    guard let format = AVAudioFormat(streamDescription: &mutableASBD) else { return nil }
    let numSamples = CMSampleBufferGetNumSamples(sampleBuffer)
    guard numSamples > 0,
          let pcmBuffer = AVAudioPCMBuffer(pcmFormat: format, frameCapacity: AVAudioFrameCount(numSamples)) else {
        return nil
    }
    pcmBuffer.frameLength = AVAudioFrameCount(numSamples)

    let status = CMSampleBufferCopyPCMDataIntoAudioBufferList(
        sampleBuffer,
        at: 0,
        frameCount: Int32(numSamples),
        into: pcmBuffer.mutableAudioBufferList
    )
    return status == noErr ? pcmBuffer : nil
}

// MARK: - Locale Discovery

func discoverInstalledLocales() async -> (all: [String], transcriberInstalled: Set<String>) {
    var transcriberSet: Set<String> = []
    if #available(macOS 26.0, *) {
        let installed = await SpeechTranscriber.installedLocales
        for loc in installed {
            transcriberSet.insert(canonicalLocale(loc.identifier))
        }
    }

    // Check common on-device SFSpeechRecognizer locales without triggering noisy probes on obscure locales.
    var allSet = transcriberSet
    let candidates = ["en-US", "en-GB", "zh-CN", "zh-TW", "ja-JP", "ko-KR", "fr-FR", "de-DE", "es-ES"]
    for code in candidates {
        if let rec = SFSpeechRecognizer(locale: Locale(identifier: code)), rec.supportsOnDeviceRecognition {
            allSet.insert(code)
        }
    }
    let sorted = allSet.sorted()
    return (sorted, transcriberSet)
}

// MARK: - macOS 26+ SpeechAnalyzer Runner

@available(macOS 26.0, *)
func runSpeechAnalyzerFile(localeID: String, filePath: String) async throws {
    let locale = Locale(identifier: localeID)
    let transcriber = SpeechTranscriber(locale: locale, preset: .progressiveTranscription)
    let analyzer = SpeechAnalyzer(modules: [transcriber])
    let audioFile = try AVAudioFile(forReading: URL(fileURLWithPath: filePath))

    async let resultsTask: Void = {
        for try await result in transcriber.results {
            let text = String(result.text.characters).trimmingCharacters(in: .whitespacesAndNewlines)
            if !text.isEmpty {
                emitCaption(text: text, isFinal: result.isFinal)
            }
        }
    }()

    if let last = try await analyzer.analyzeSequence(from: audioFile) {
        try await analyzer.finalizeAndFinish(through: last)
    } else {
        await analyzer.cancelAndFinishNow()
    }
    try await resultsTask
}

@available(macOS 26.0, *)
func runSpeechAnalyzerLive(localeID: String) async throws {
    let locale = Locale(identifier: localeID)
    let transcriber = SpeechTranscriber(locale: locale, preset: .progressiveTranscription)
    let analyzer = SpeechAnalyzer(modules: [transcriber])
    let targetFormat = await SpeechAnalyzer.bestAvailableAudioFormat(compatibleWith: [transcriber])

    let (stream, continuation) = AsyncStream<AnalyzerInput>.makeStream()
    var converter: AVAudioConverter?
    var converterSourceFormat: AVAudioFormat?

    let capture = SystemAudioCapture(
        onSampleBuffer: { sampleBuffer in
            guard let pcm = makePCMBuffer(from: sampleBuffer) else { return }
            if let targetFormat, pcm.format != targetFormat {
                if converter == nil || converterSourceFormat != pcm.format {
                    converter = AVAudioConverter(from: pcm.format, to: targetFormat)
                    converterSourceFormat = pcm.format
                }
                guard let converter else { return }
                let ratio = targetFormat.sampleRate / pcm.format.sampleRate
                let outFrames = AVAudioFrameCount(Double(pcm.frameLength) * ratio) + 64
                guard let converted = AVAudioPCMBuffer(pcmFormat: targetFormat, frameCapacity: outFrames) else { return }
                var error: NSError?
                var provided = false
                converter.convert(to: converted, error: &error) { _, outStatus in
                    if provided {
                        outStatus.pointee = .noDataNow
                        return nil
                    }
                    provided = true
                    outStatus.pointee = .haveData
                    return pcm
                }
                if error == nil && converted.frameLength > 0 {
                    continuation.yield(AnalyzerInput(buffer: converted))
                }
            } else {
                continuation.yield(AnalyzerInput(buffer: pcm))
            }
        },
        onError: { msg in
            emitError(msg)
            continuation.finish()
        }
    )

    try await capture.start()
    try await analyzer.start(inputSequence: stream)

    stopCoordinator.onStop {
        continuation.finish()
        Task {
            await capture.stop()
            await analyzer.cancelAndFinishNow()
        }
    }

    for try await result in transcriber.results {
        if stopCoordinator.isStopped { break }
        let text = String(result.text.characters).trimmingCharacters(in: .whitespacesAndNewlines)
        if !text.isEmpty {
            emitCaption(text: text, isFinal: result.isFinal)
        }
    }

    await capture.stop()
}

// MARK: - SFSpeechRecognizer On-Device Runner (macOS 13+ & en-US fallback)

func ensureSpeechAuth() async -> Bool {
    let current = SFSpeechRecognizer.authorizationStatus()
    if current == .authorized { return true }
    if current == .denied || current == .restricted { return false }
    return await withCheckedContinuation { cont in
        SFSpeechRecognizer.requestAuthorization { status in
            cont.resume(returning: status == .authorized)
        }
    }
}

func runSFSpeechFile(localeID: String, filePath: String) async throws {
    guard await ensureSpeechAuth() else {
        throw NSError(domain: "LiveCaptionsHistory", code: 2001,
                      userInfo: [NSLocalizedDescriptionKey: "需要「语音识别」权限。请在「系统设置 → 隐私与安全性 → 语音识别」中允许 LiveCaptionsHistory。"])
    }
    guard let recognizer = SFSpeechRecognizer(locale: Locale(identifier: localeID)),
          recognizer.supportsOnDeviceRecognition else {
        throw NSError(domain: "LiveCaptionsHistory", code: 2002,
                      userInfo: [NSLocalizedDescriptionKey: "所选语言 (\(localeID)) 的本机离线模型不可用。"])
    }
    let request = SFSpeechURLRecognitionRequest(url: URL(fileURLWithPath: filePath))
    request.requiresOnDeviceRecognition = true
    request.shouldReportPartialResults = true
    request.addsPunctuation = true

    try await withCheckedThrowingContinuation { (cont: CheckedContinuation<Void, Error>) in
        var finished = false
        recognizer.recognitionTask(with: request) { result, error in
            if let result {
                let text = result.bestTranscription.formattedString.trimmingCharacters(in: .whitespacesAndNewlines)
                if !text.isEmpty {
                    emitCaption(text: text, isFinal: result.isFinal)
                }
                if result.isFinal && !finished {
                    finished = true
                    cont.resume()
                }
            }
            if let error, !finished {
                finished = true
                cont.resume(throwing: error)
            }
        }
    }
}

func runSFSpeechLive(localeID: String) async throws {
    guard await ensureSpeechAuth() else {
        throw NSError(domain: "LiveCaptionsHistory", code: 2001,
                      userInfo: [NSLocalizedDescriptionKey: "需要「语音识别」权限。请在「系统设置 → 隐私与安全性 → 语音识别」中允许 LiveCaptionsHistory。"])
    }
    guard let recognizer = SFSpeechRecognizer(locale: Locale(identifier: localeID)),
          recognizer.supportsOnDeviceRecognition else {
        throw NSError(domain: "LiveCaptionsHistory", code: 2002,
                      userInfo: [NSLocalizedDescriptionKey: "所选语言 (\(localeID)) 的本机离线模型不可用。"])
    }

    let requestLock = NSLock()
    var activeRequest: SFSpeechAudioBufferRecognitionRequest?
    var activeTask: SFSpeechRecognitionTask?

    func startNewSegment() {
        let req = SFSpeechAudioBufferRecognitionRequest()
        req.requiresOnDeviceRecognition = true
        req.shouldReportPartialResults = true
        req.addsPunctuation = true

        let task = recognizer.recognitionTask(with: req) { result, error in
            if let result {
                let text = result.bestTranscription.formattedString.trimmingCharacters(in: .whitespacesAndNewlines)
                if !text.isEmpty {
                    emitCaption(text: text, isFinal: result.isFinal)
                }
            }
            if error != nil && !stopCoordinator.isStopped {
                // Rotate seamlessly on segment end.
            }
        }
        requestLock.withLock {
            activeRequest?.endAudio()
            activeTask?.finish()
            activeRequest = req
            activeTask = task
        }
    }

    let capture = SystemAudioCapture(
        onSampleBuffer: { sampleBuffer in
            let req = requestLock.withLock { activeRequest }
            req?.appendAudioSampleBuffer(sampleBuffer)
        },
        onError: { msg in
            emitError(msg)
            stopCoordinator.triggerStop()
        }
    )

    startNewSegment()
    try await capture.start()

    // Rotate recognition request every 50 seconds to stay well within SFSpeechRecognizer segment limits.
    var elapsedSeconds = 0
    while !stopCoordinator.isStopped {
        try? await Task.sleep(nanoseconds: 500_000_000)
        elapsedSeconds += 1
        if elapsedSeconds >= 100 && !stopCoordinator.isStopped {
            elapsedSeconds = 0
            startNewSegment()
        }
    }

    await capture.stop()
    requestLock.withLock {
        activeRequest?.endAudio()
        activeTask?.cancel()
        activeRequest = nil
        activeTask = nil
    }
}

// MARK: - Main Async Entry

let doneSem = DispatchSemaphore(value: 0)

Task {
    defer { doneSem.signal() }
    do {
        let (installed, transcriberSet) = await discoverInstalledLocales()
        guard !installed.isEmpty else {
            emitError("未检测到已安装的 macOS 本机离线语音识别模型。")
            return
        }

        let selected: String
        if let chosen = try RecognitionLanguageSelection.select(installed: installed, requested: requestedLanguage) {
            selected = chosen
        } else {
            selected = installed[0]
        }

        emitReady(languages: installed, language: selected)

        if let filePath = audioFilePath {
            if #available(macOS 26.0, *), transcriberSet.contains(selected) {
                try await runSpeechAnalyzerFile(localeID: selected, filePath: filePath)
            } else {
                try await runSFSpeechFile(localeID: selected, filePath: filePath)
            }
        } else {
            if #available(macOS 26.0, *), transcriberSet.contains(selected) {
                try await runSpeechAnalyzerLive(localeID: selected)
            } else {
                try await runSFSpeechLive(localeID: selected)
            }
        }
    } catch {
        emitError(error.localizedDescription)
    }
}

doneSem.wait()
exit(0)
