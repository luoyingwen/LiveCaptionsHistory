import Foundation
import LiveCaptionsCore

var passed = 0
var failed = 0

func check<T: Equatable>(_ name: String, _ actual: T, _ expected: T) {
    if actual != expected {
        fputs("FAIL [\(name)]: expected [\(expected)], got [\(actual)]\n", stderr)
        failed += 1
    } else {
        passed += 1
    }
}

func checkTrue(_ name: String, _ cond: Bool) {
    if !cond {
        fputs("FAIL [\(name)]\n", stderr)
        failed += 1
    } else {
        passed += 1
    }
}

func feed(_ events: [(String, Bool)]) -> CaptionAccumulator {
    let buffer = CaptionAccumulator()
    for (text, isFinal) in events {
        buffer.observeRecognition(text, isFinal: isFinal)
    }
    return buffer
}

func runTranscriptAndLanguageTests() {
    check("partial extension", feed([("Hello", false), ("Hello world", false)]).text, "Hello world")
    check("partial recognition correction", feed([("The capital is pairs", false), ("The capital is Paris", false)]).text, "The capital is Paris")
    check("partial contraction", feed([("This is a test and extra", false), ("This is a test", false)]).text, "This is a test")
    check("unrelated partial replaces only current utterance", feed([("Earlier sentence.", true), ("incorrect words", false), ("correct result", false)]).text, "Earlier sentence.\ncorrect result")
    check("final corrects current utterance", feed([("识别中的文子", false), ("识别中的文字。", true)]).text, "识别中的文字。")
    check("new partial preserves previous final", feed([("第一句。", true), ("第二", false), ("第二句。", false)]).text, "第一句。\n第二句。")
    check("identical consecutive utterances are retained", feed([("谢谢。", false), ("谢谢。", true), ("谢谢。", false), ("谢谢。", true)]).text, "谢谢。\n谢谢。")
    check("final only events are retained", feed([("One.", true), ("Two.", true), ("Two.", true)]).text, "One.\nTwo.\nTwo.")
    check("accumulated text contains no blank lines", feed([("One.", true), ("Two.", false), ("Two.", true), ("Three.", false)]).text.contains("\n\n"), false)

    let unchanged = feed([("Same words.", false)])
    check("duplicate partial reports no display change", unchanged.observeRecognition("Same words.", isFinal: false), false)
    check("identical final reports no display change", unchanged.observeRecognition("Same words.", isFinal: true), false)
    unchanged.observeRecognition("Next sentence.", isFinal: false)
    check("identical final still creates an utterance boundary", unchanged.text, "Same words.\nNext sentence.")
    check("blank partial does not erase unfinished text", feed([("Keep these words.", false), ("", false), ("  ", false)]).text, "Keep these words.")
    check("blank final retains and commits unfinished text", feed([("Keep these words.", false), (" ", true), ("Next words.", false)]).text, "Keep these words.\nNext words.")
    check("empty events add no blank lines", feed([("", true), ("One.", true), ("", true), ("Two.", true)]).text, "One.\nTwo.")

    let pause = feed([("Completed.", true), ("Visible partial", false)])
    pause.pause()
    check("pause preserves visible text", pause.text, "Completed.\nVisible partial")
    check("pause changes recording state", pause.recording, false)
    check("paused partial is ignored", pause.observeRecognition("Paused speech", isFinal: false), false)
    check("paused final is ignored", pause.observeRecognition("Paused speech.", isFinal: true), false)
    pause.pause()
    check("repeated pause does not duplicate visible partial", pause.text, "Completed.\nVisible partial")
    pause.resume()
    check("resume changes recording state", pause.recording, true)
    pause.observeRecognition("Fresh speech.", isFinal: false)
    check("resume starts new utterance without backfill", pause.text, "Completed.\nVisible partial\nFresh speech.")

    let restart = feed([("Completed.", true), ("Preserved before close", false)])
    restart.sourceClosed()
    restart.sourceClosed()
    check("source close preserves current utterance once", restart.text, "Completed.\nPreserved before close")
    restart.observeRecognition("After reconnecting.", isFinal: true)
    check("reconnect keeps all previous text", restart.text, "Completed.\nPreserved before close\nAfter reconnecting.")
    restart.pause()
    restart.sourceClosed()
    check("source close does not resume paused recording", restart.recording, false)

    check("recognition whitespace is normalized", feed([("one\r\ntwo\u{00a0}three", true)]).text, "one two three")
    check("unicode recognition correction", feed([("字幕内容🙂正在识别", false), ("字幕内容🙂正在识别完成。", true)]).text, "字幕内容🙂正在识别完成。")
    check("common prefix never splits differing emoji", CaptionAccumulator.commonPrefix("字幕🙂旧", "字幕🙃新"), 2)
    check("common prefix retains complete matching emoji", CaptionAccumulator.commonPrefix("字幕🙂旧", "字幕🙂新"), 4)
    check("common prefix handles identical emoji", CaptionAccumulator.commonPrefix("🙂", "🙂"), 2)

    let paragraphs = (0..<1000).map { "Sentence \($0)." }
    let longHistory = feed(paragraphs.map { ($0, true) })
    longHistory.observeRecognition("Current unfinished sentence", isFinal: false)
    longHistory.observeRecognition("Current corrected sentence.", isFinal: true)
    check("long history survives partial revisions", longHistory.text, paragraphs.joined(separator: "\n") + "\nCurrent corrected sentence.")

    // Recognition language selection
    check("default prefers US English", try? RecognitionLanguageSelection.select(installed: ["zh-CN", "en-GB", "EN-us"], requested: nil), "EN-us")
    check("default accepts another installed English model", try? RecognitionLanguageSelection.select(installed: ["zh-CN", "en-GB"], requested: nil), "en-GB")
    check("default accepts generic English model", try? RecognitionLanguageSelection.select(installed: ["zh-CN", "en"], requested: nil), "en")
    check("without English keep system language", try? RecognitionLanguageSelection.select(installed: ["zh-CN"], requested: nil), nil as String?)
    check("explicit choice overrides default", try? RecognitionLanguageSelection.select(installed: ["en-US", "zh-CN"], requested: "ZH-cn"), "zh-CN")
    var rejected = false
    do { _ = try RecognitionLanguageSelection.select(installed: ["en-US"], requested: "zh-CN") } catch { rejected = true }
    check("explicit missing model rejected", rejected, true)
}

func runEarlyTranslationTests() {
    let mixed = CaptionSentenceBoundaries.split("Dr. Smith paid 3.14. Use e.g. a pen. \"Ready?\" Not done", final: false)
    check("sentence splitting preserves titles/decimals/abbrevs/quotes", mixed, [
        CaptionSentenceBoundaries.Part(text: "Dr. Smith paid 3.14.", ready: true),
        CaptionSentenceBoundaries.Part(text: "Use e.g. a pen.", ready: true),
        CaptionSentenceBoundaries.Part(text: "\"Ready?\"", ready: true),
        CaptionSentenceBoundaries.Part(text: "Not done", ready: false)
    ])

    for text in ["The number is 3.", "Wait...", "Use example.com", "Call J. R. R.", "Here is a clause,", "No punctuation"] {
        checkTrue("ambiguous stop fallback: \(text)",
                  CaptionSentenceBoundaries.split(text, final: false).allSatisfy { !$0.ready } &&
                  CaptionSentenceBoundaries.split(text, final: true).allSatisfy { $0.ready })
    }

    let captions = CaptionAccumulator()
    var requests: [CaptionTranslationRequest] = []
    let translator = EarlyCaptionTranslation(captions: captions) { work in
        requests.append(work)
        return true
    }
    let settle = EarlyCaptionTranslation.settleMilliseconds

    func feedEarly(_ text: String, time: Int64, final: Bool = false) {
        var line: FinalizedCaption?
        captions.observeRecognition(text, isFinal: final, finalized: &line)
        translator.observe(line ?? FinalizedCaption(index: captions.currentIndex, text: captions.currentText), final: final, now: time)
    }

    feedEarly("You need to remember. The", time: 0)
    translator.flush(now: settle - 1)
    check("punctuated sentence waits briefly", requests.count, 0)
    feedEarly("You need to remember. The next phrase", time: settle - 1)
    translator.flush(now: settle)
    check("evolving tail does not reset debounce", requests.count, 1)
    let first = requests[0]
    check("first sentence queued", first.caption.text, "You need to remember.")
    check("pending count is 1", translator.pendingCount, 1)
    checkTrue("early chinese displays before final", translator.complete(first, translation: "你需要记住。") && captions.displayText == "你需要记住。 The next phrase")
    check("raw english remains separate", captions.text, "You need to remember. The next phrase")

    feedEarly("You do not need to remember. The next phrase", time: 500)
    checkTrue("correction removes stale chinese", captions.displayText == captions.text && !translator.complete(first, translation: "过时"))
    translator.flush(now: 500 + settle)
    let changed = requests.last!
    feedEarly("You need to remember. The next phrase", time: 1000)
    checkTrue("replaced work canceled", changed.cancellation.isCancelled && !translator.complete(changed, translation: "过时"))
    translator.flush(now: 1000 + settle)
    let back = requests.last!
    checkTrue("A->B->A rejects original A", back.revision != first.revision && back.caption.text == first.caption.text && !translator.complete(first, translation: "过时"))
    _ = translator.complete(back, translation: "你需要记住。")

    let beforeFinal = requests.count
    feedEarly("You need to remember. The next phrase", time: 1500, final: true)
    let finalTail = requests.last!
    checkTrue("final sends only remainder", requests.count == beforeFinal + 1 && finalTail.caption.text == "The next phrase")

    feedEarly("New caption.", time: 1600)
    translator.flush(now: 1600 + settle)
    let newCaption = requests.last!
    feedEarly("New caption.", time: 2050, final: true)
    checkTrue("final reuses in-flight request", requests.last!.revision == newCaption.revision && translator.complete(newCaption, translation: "新字幕。"))
    _ = translator.complete(finalTail, translation: "下一个短语")
    check("late finals update archived lines", captions.displayText, "你需要记住。 下一个短语\n新字幕。")

    feedEarly("A temporary failure.", time: 2200)
    translator.flush(now: 2200 + settle)
    let failedReq = requests.last!
    _ = translator.complete(failedReq, translation: nil)
    feedEarly("A temporary failure.", time: 2700, final: true)
    checkTrue("final retries failed provisional", requests.last!.revision != failedReq.revision && requests.last!.caption == failedReq.caption)
    _ = translator.complete(requests.last!, translation: nil)
    check("failed final counted", translator.failedCount, 1)

    translator.stop()
}

func runLlmTranslationTests() async throws {
    let tempSettings = FileManager.default.temporaryDirectory.appendingPathComponent("caption-settings-\(UUID().uuidString).json").path
    defer { try? FileManager.default.removeItem(atPath: tempSettings) }

    final class Box: @unchecked Sendable {
        let lock = NSLock()
        var callCount = 0
        var lastBody: [String: Any]?
        var lastAuth: String?
        var responses: [(Int, String, String?)] = []
    }
    let box = Box()
    let transport: CaptionLlmTransport = { request in
        let (status, body, retryAfter) = box.lock.withLock { () -> (Int, String, String?) in
            box.callCount += 1
            box.lastAuth = request.value(forHTTPHeaderField: "Authorization")
            if let data = request.httpBody, let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any] {
                box.lastBody = obj
            }
            return box.responses.isEmpty ? (200, "{}", nil) : box.responses.removeFirst()
        }
        var headers: [String: String] = ["Content-Type": "application/json"]
        if let retryAfter { headers["Retry-After"] = retryAfter }
        let http = HTTPURLResponse(url: request.url!, statusCode: status, httpVersion: nil, headerFields: headers)!
        return (Data(body.utf8), http)
    }

    checkTrue("missing config disables translation", CaptionLlmClient.load(endpoint: nil, model: nil, apiKey: nil, settingsPath: tempSettings, transport: transport) == nil)
    try "not json".write(toFile: tempSettings, atomically: true, encoding: .utf8)
    checkTrue("malformed config disables translation", CaptionLlmClient.load(endpoint: nil, model: nil, apiKey: nil, settingsPath: tempSettings, transport: transport) == nil)
    try #"{"endpoint":"http://127.0.0.1:1/v1/chat/completions","model":"local"}"#.write(toFile: tempSettings, atomically: true, encoding: .utf8)
    checkTrue("invalid explicit config does not fall through", CaptionLlmClient.load(endpoint: "ftp://example.com", model: "invalid", apiKey: nil, settingsPath: tempSettings, transport: transport) == nil)

    let client = CaptionLlmClient.load(endpoint: "https://api.deepseek.com/chat/completions", model: "cloud", apiKey: "test-key", settingsPath: tempSettings, transport: transport)!
    box.responses = [(200, #"{"choices":[{"message":{"content":"这是重复的句子。"}}]}"#, nil)]
    let translated = await client.translate("This sentence repeats.")
    check("deepseek translation", translated, "这是重复的句子。")
    check("deepseek thinking disabled", (box.lastBody?["thinking"] as? [String: String])?["type"], "disabled")
    check("auth header set", box.lastAuth, "Bearer test-key")

    // Retry once on brief 429
    box.responses = [
        (429, "{}", "0"),
        (200, #"{"choices":[{"message":{"content":"再试一次。"}}]}"#, nil)
    ]
    let retried = await client.translate("Try once more.")
    check("brief 429 retries and recovers", retried, "再试一次。")

    // Reject finish_reason=length
    box.responses = [(200, #"{"choices":[{"finish_reason":"length","message":{"content":"截断"}}]}"#, nil)]
    checkTrue("finish_reason length rejected", await client.translate("Truncated.") == nil)

    // CaptionTranslationRun concurrent execution & stop
    box.responses = [
        (200, #"{"choices":[{"message":{"content":"第一条。"}}]}"#, nil),
        (200, #"{"choices":[{"message":{"content":"第二条。"}}]}"#, nil)
    ]
    final class ResultsBox: @unchecked Sendable {
        let lock = NSLock()
        var items: [(FinalizedCaption, String?)] = []
    }
    let resultsBox = ResultsBox()
    let run = CaptionTranslationRun(client: client) { _, req, text in
        resultsBox.lock.withLock { resultsBox.items.append((req.caption, text)) }
    }
    let acc = CaptionAccumulator()
    var f1: FinalizedCaption?
    acc.observeRecognition("First.", isFinal: true, finalized: &f1)
    checkTrue("non-english not queued", !run.tryQueue(caption: f1, language: "zh-CN"))
    checkTrue("english queued", run.tryQueue(caption: f1, language: "en-US"))
    let deadline = Date().addingTimeInterval(3)
    while resultsBox.lock.withLock({ resultsBox.items.isEmpty }) && Date() < deadline {
        try await Task.sleep(nanoseconds: 20_000_000)
    }
    let items = resultsBox.lock.withLock { resultsBox.items }
    check("translation run delivered result", items.first?.1, "第一条。")
    await run.stop()
}

func runLifecycleAndRealSpeechTests(hostPath: String) async throws {
    // 1. Real child-process lifecycle tests (clean, hang, startup)
    for mode in ["clean", "hang", "startup"] {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("CaptionLifecycle-\(UUID().uuidString)").path
        try FileManager.default.createDirectory(atPath: folder, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(atPath: folder) }
        setenv("CAPTION_LIFECYCLE_TEST", folder, 1)

        let reader = CaptionReader(hostPath: hostPath, extraArguments: ["--test-lifecycle-mode", mode])
        final class ReadyBox: @unchecked Sendable {
            let lock = NSLock()
            var isReady = false
        }
        let readyBox = ReadyBox()
        reader.onReading = { reading in
            if reading.languages != nil {
                readyBox.lock.withLock { readyBox.isReady = true }
            }
        }
        reader.start()

        let pidFile = (folder as NSString).appendingPathComponent("pid")
        let waitDeadline = Date().addingTimeInterval(8)
        while Date() < waitDeadline {
            let done = mode == "startup"
                ? FileManager.default.fileExists(atPath: pidFile)
                : (readyBox.lock.withLock { readyBox.isReady } && FileManager.default.fileExists(atPath: pidFile))
            if done { break }
            try await Task.sleep(nanoseconds: 20_000_000)
        }
        checkTrue("lifecycle \(mode) started child", FileManager.default.fileExists(atPath: pidFile))
        let pidStr = try String(contentsOfFile: pidFile, encoding: .utf8).trimmingCharacters(in: .whitespacesAndNewlines)
        let childPid = pid_t(pidStr) ?? 0
        checkTrue("lifecycle \(mode) valid pid", childPid > 0)

        let t0 = Date()
        let stopTask = reader.disposeAsync()
        let reqMs = Date().timeIntervalSince(t0) * 1000
        checkTrue("lifecycle \(mode) disposeAsync non-blocking (\(Int(reqMs))ms)", reqMs < 200)
        await stopTask.value
        checkTrue("lifecycle \(mode) child exited", kill(childPid, 0) != 0)
        let stopFile = (folder as NSString).appendingPathComponent("stop-received")
        checkTrue("lifecycle \(mode) received stop command", FileManager.default.fileExists(atPath: stopFile))
        unsetenv("CAPTION_LIFECYCLE_TEST")
    }

    // 2. Real end-to-end macOS on-device SpeechBackendHost transcription test!
    // Synthesize real speech with macOS `say`, run SpeechBackendHost --language zh-CN --audio-file, feed through CaptionReader + CaptionAccumulator.
    let audioPath = FileManager.default.temporaryDirectory.appendingPathComponent("e2e-speech-\(UUID().uuidString).aiff").path
    defer { try? FileManager.default.removeItem(atPath: audioPath) }

    let sayProc = Process()
    sayProc.executableURL = URL(fileURLWithPath: "/usr/bin/say")
    sayProc.arguments = ["-v", "Tingting", "-o", audioPath, "你好，这是实时字幕端到端测试。"]
    try sayProc.run()
    sayProc.waitUntilExit()
    check("say generated audio", sayProc.terminationStatus, 0)

    final class E2EBox: @unchecked Sendable {
        let lock = NSLock()
        let accumulator = CaptionAccumulator()
        var sawReady = false
        var sawFinal = false
        var sawError: String?
        var languages: [String] = []
    }
    let e2e = E2EBox()
    let reader = CaptionReader(hostPath: hostPath, extraArguments: ["--audio-file", audioPath])
    reader.setLanguage("zh-CN")
    reader.onReading = { reading in
        e2e.lock.withLock {
            if let langs = reading.languages {
                e2e.sawReady = true
                e2e.languages = langs
            }
            if let text = reading.text {
                e2e.accumulator.observeRecognition(text, isFinal: reading.isFinal)
                if reading.isFinal { e2e.sawFinal = true }
            }
            if reading.sourceClosed && reading.state.contains("错误") {
                e2e.sawError = reading.state
            }
        }
    }
    reader.start()

    let e2eDeadline = Date().addingTimeInterval(20)
    while Date() < e2eDeadline {
        let done = e2e.lock.withLock { e2e.sawFinal || e2e.sawError != nil }
        if done { break }
        try await Task.sleep(nanoseconds: 50_000_000)
    }
    await reader.disposeAsync().value

    let (ready, finalSeen, recognized, langs) = e2e.lock.withLock {
        (e2e.sawReady, e2e.sawFinal, e2e.accumulator.text, e2e.languages)
    }
    checkTrue("e2e backend ready", ready)
    checkTrue("e2e discovered local models (\(langs))", !langs.isEmpty)
    checkTrue("e2e received final transcription", finalSeen)
    checkTrue("e2e recognized non-empty speech: [\(recognized)]", !recognized.isEmpty)
    print("E2E real on-device macOS transcription: [\(recognized)] (models: \(langs.joined(separator: ", ")))")
}

let args = Array(CommandLine.arguments.dropFirst())
var hostPath: String?
if let idx = args.firstIndex(of: "--host"), idx + 1 < args.count {
    hostPath = args[idx + 1]
}

let sem = DispatchSemaphore(value: 0)
Task {
    do {
        runTranscriptAndLanguageTests()
        runEarlyTranslationTests()
        try await runLlmTranslationTests()
        if let hostPath {
            try await runLifecycleAndRealSpeechTests(hostPath: hostPath)
        }
    } catch {
        fputs("UNCAUGHT ERROR: \(error)\n", stderr)
        failed += 1
    }
    sem.signal()
}
sem.wait()

print("LiveCaptionsTests: \(passed) passed, \(failed) failed.")
exit(failed == 0 ? 0 : 1)
