import Foundation

public struct FinalizedCaption: Equatable, Hashable, Sendable {
    public let index: Int
    public let text: String

    public init(index: Int, text: String) {
        self.index = index
        self.text = text
    }
}

public final class CaptionAccumulator {
    private var archive: [String] = []
    private var translations: [Int: String] = [:]
    private var displayArchiveCache: String?
    private var current: String = ""
    private var currentDisplay: String?

    public private(set) var recording: Bool = true
    public var currentIndex: Int { archive.count }
    public var currentText: String { current }

    public var text: String {
        Self.withCurrent(archive.joined(separator: "\n"), current)
    }

    public var displayText: String {
        let baseArchive: String
        if let cached = displayArchiveCache {
            baseArchive = cached
        } else if translations.isEmpty {
            let joined = archive.joined(separator: "\n")
            displayArchiveCache = joined
            baseArchive = joined
        } else {
            let joined = archive.enumerated().map { idx, orig in
                translations[idx] ?? orig
            }.joined(separator: "\n")
            displayArchiveCache = joined
            baseArchive = joined
        }
        return Self.withCurrent(baseArchive, currentDisplay ?? current)
    }

    public init() {}

    private static func withCurrent(_ archive: String, _ current: String) -> String {
        if current.isEmpty { return archive }
        if archive.isEmpty { return current }
        return archive + "\n" + current
    }

    @discardableResult
    public func observeRecognition(_ input: String, isFinal: Bool) -> Bool {
        var ignored: FinalizedCaption?
        return observeRecognition(input, isFinal: isFinal, finalized: &ignored)
    }

    @discardableResult
    public func observeRecognition(_ input: String, isFinal: Bool, finalized: inout FinalizedCaption?) -> Bool {
        finalized = nil
        guard recording else { return false }
        let next = Self.normalize(input)
        let changed = !next.isEmpty && next != current
        if changed {
            current = next
            currentDisplay = nil
        }
        if isFinal && !current.isEmpty {
            finalized = FinalizedCaption(index: archive.count, text: current)
            commit()
        }
        return changed
    }

    @discardableResult
    public func applyTranslation(_ caption: FinalizedCaption, translation: String) -> Bool {
        let display = Self.normalize(translation)
        guard !display.isEmpty,
              display != caption.text,
              caption.index >= 0,
              caption.index < archive.count,
              archive[caption.index] == caption.text,
              translations[caption.index] == nil else {
            return false
        }
        translations[caption.index] = display
        displayArchiveCache = nil
        return true
    }

    public func setEarlyDisplay(index: Int, display: String?) {
        if index == currentIndex {
            currentDisplay = (display == current) ? nil : display
            return
        }
        guard index >= 0 && index < archive.count else { return }
        if display == nil || display == archive[index] {
            if translations.removeValue(forKey: index) != nil {
                displayArchiveCache = nil
            }
        } else if translations[index] != display {
            translations[index] = display
            displayArchiveCache = nil
        }
    }

    public func pause() {
        guard recording else { return }
        commit()
        recording = false
    }

    public func resume() {
        recording = true
    }

    public func sourceClosed() {
        commit()
    }

    private func commit() {
        guard !current.isEmpty else { return }
        archive.append(current)
        displayArchiveCache = nil
        current = ""
        currentDisplay = nil
    }

    public static func normalize(_ input: String) -> String {
        let replaced = input.replacingOccurrences(of: "\u{00A0}", with: " ")
        let collapsed = replaced.replacingOccurrences(of: #"\s+"#, with: " ", options: .regularExpression)
        return collapsed.trimmingCharacters(in: .whitespacesAndNewlines)
    }

    /// Returns common prefix length in UTF-16 code units without splitting a surrogate pair.
    public static func commonPrefix(_ a: String, _ b: String) -> Int {
        let au = Array(a.utf16)
        let bu = Array(b.utf16)
        let limit = min(au.count, bu.count)
        var i = 0
        while i < limit && au[i] == bu[i] {
            i += 1
        }
        if i > 0 && (au[i - 1] >= 0xD800 && au[i - 1] <= 0xDBFF) && (i < au.count || i < bu.count) {
            i -= 1
        }
        return i
    }
}

public enum RecognitionLanguageSelection {
    public enum SelectionError: Error, LocalizedError {
        case missingModel(String)
        public var errorDescription: String? {
            switch self {
            case .missingModel: return "所选语言的本机模型尚未安装。"
            }
        }
    }

    /// Returns nil when no English model is installed and no explicit language was requested.
    public static func select(installed: [String], requested: String?) throws -> String? {
        func find(_ code: String) -> String? {
            installed.first { $0.caseInsensitiveCompare(code) == .orderedSame }
        }
        if let requested {
            guard let matched = find(requested) else {
                throw SelectionError.missingModel(requested)
            }
            return matched
        }
        if let us = find("en-US") { return us }
        return installed.first { lang in
            lang.caseInsensitiveCompare("en") == .orderedSame ||
            lang.lowercased().hasPrefix("en-")
        }
    }
}
