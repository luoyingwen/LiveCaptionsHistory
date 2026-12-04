import Foundation

public final class CancellationFlag: @unchecked Sendable {
    private let lock = NSLock()
    private var cancelled = false
    private var handlers: [() -> Void] = []

    public init() {}

    public var isCancelled: Bool {
        lock.lock()
        defer { lock.unlock() }
        return cancelled
    }

    public func cancel() {
        lock.lock()
        if cancelled {
            lock.unlock()
            return
        }
        cancelled = true
        let toRun = handlers
        handlers.removeAll()
        lock.unlock()
        for h in toRun { h() }
    }

    public func onCancel(_ handler: @escaping () -> Void) {
        lock.lock()
        if cancelled {
            lock.unlock()
            handler()
            return
        }
        handlers.append(handler)
        lock.unlock()
    }
}

public struct CaptionTranslationRequest: @unchecked Sendable {
    public let caption: FinalizedCaption
    public let revision: Int64
    public let cancellation: CancellationFlag

    public init(caption: FinalizedCaption, revision: Int64 = 0, cancellation: CancellationFlag = CancellationFlag()) {
        self.caption = caption
        self.revision = revision
        self.cancellation = cancellation
    }
}

public final class EarlyCaptionTranslation {
    public static let settleMilliseconds: Int64 = 400

    private enum State { case waiting, pending, failed, translated }

    private final class Sentence {
        var due: Int64 = 0
        var revision: Int64 = 0
        var state: State = .waiting
        var cancellation: CancellationFlag?
        var translation: String?
    }

    private final class Utterance {
        let index: Int
        var final: Bool = false
        var parts: [CaptionSentenceBoundaries.Part] = []
        var sentences: [String: Sentence] = [:]
        var sentenceOrder: [String] = []

        init(index: Int) { self.index = index }
    }

    private let captions: CaptionAccumulator
    private let enqueue: (CaptionTranslationRequest) -> Bool
    private var pending: [Int64: (Utterance, Sentence)] = [:]
    private var current: Utterance?
    private var revision: Int64 = 0

    public private(set) var failedCount: Int = 0

    public var hasDebouncedWork: Bool {
        current?.sentences.values.contains(where: { $0.state == .waiting }) ?? false
    }

    public var pendingCount: Int {
        let waiting = current?.sentences.values.filter({ $0.state == .waiting }).count ?? 0
        return pending.count + waiting
    }

    public init(captions: CaptionAccumulator, enqueue: @escaping (CaptionTranslationRequest) -> Bool) {
        self.captions = captions
        self.enqueue = enqueue
    }

    public func observe(_ caption: FinalizedCaption, final: Bool, now: Int64) {
        let line: Utterance
        if let existing = current {
            line = existing
        } else {
            line = Utterance(index: caption.index)
            current = line
        }

        let segments = CaptionSentenceBoundaries.split(caption.text, final: final)
        let eligible = Set(segments.filter(\.ready).map(\.text))

        for key in Array(line.sentences.keys) where !eligible.contains(key) {
            if let s = line.sentences.removeValue(forKey: key) {
                cancel(s)
            }
            line.sentenceOrder.removeAll { $0 == key }
        }

        for part in segments where part.ready && line.sentences[part.text] == nil {
            let s = Sentence()
            s.due = now + Self.settleMilliseconds
            line.sentences[part.text] = s
            line.sentenceOrder.append(part.text)
        }

        line.parts = segments
        line.final = final
        updateDisplay(line)

        guard final else { return }
        current = nil
        for key in line.sentenceOrder {
            if let sentence = line.sentences[key], sentence.state == .waiting || sentence.state == .failed {
                queue(line: line, text: key, sentence: sentence)
            }
        }
    }

    public func flush(now: Int64) {
        guard let line = current else { return }
        for key in line.sentenceOrder {
            if let sentence = line.sentences[key], sentence.state == .waiting && sentence.due <= now {
                queue(line: line, text: key, sentence: sentence)
            }
        }
    }

    @discardableResult
    public func complete(_ request: CaptionTranslationRequest, translation: String?) -> Bool {
        guard let (line, sentence) = pending.removeValue(forKey: request.revision) else { return false }
        sentence.cancellation = nil
        sentence.translation = translation.map { CaptionAccumulator.normalize($0) }
        if sentence.translation?.isEmpty ?? true {
            sentence.state = .failed
            if line.final { failedCount += 1 }
        } else {
            sentence.state = .translated
            updateDisplay(line)
        }
        return true
    }

    public func discardCurrent() {
        guard let line = current else { return }
        current = nil
        for sentence in line.sentences.values {
            cancel(sentence)
        }
        captions.setEarlyDisplay(index: line.index, display: nil)
    }

    public func stop() {
        discardCurrent()
        for (_, pair) in Array(pending) {
            cancel(pair.1)
        }
    }

    private func queue(line: Utterance, text: String, sentence: Sentence) {
        let flag = CancellationFlag()
        revision += 1
        let rev = revision
        let req = CaptionTranslationRequest(caption: FinalizedCaption(index: line.index, text: text), revision: rev, cancellation: flag)
        guard enqueue(req) else {
            sentence.state = .failed
            return
        }
        sentence.cancellation = flag
        sentence.revision = rev
        sentence.state = .pending
        pending[rev] = (line, sentence)
    }

    private func cancel(_ sentence: Sentence) {
        guard let flag = sentence.cancellation else { return }
        pending.removeValue(forKey: sentence.revision)
        sentence.cancellation = nil
        flag.cancel()
    }

    private func updateDisplay(_ line: Utterance) {
        let joined = line.parts.map { part in
            if part.ready, let s = line.sentences[part.text], let translated = s.translation {
                return translated
            }
            return part.text
        }.joined(separator: " ")
        captions.setEarlyDisplay(index: line.index, display: joined)
    }
}
