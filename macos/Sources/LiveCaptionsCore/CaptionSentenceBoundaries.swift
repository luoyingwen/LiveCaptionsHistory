import Foundation

public enum CaptionSentenceBoundaries {
    public struct Part: Equatable, Hashable, Sendable {
        public let text: String
        public let ready: Bool

        public init(text: String, ready: Bool) {
            self.text = text
            self.ready = ready
        }
    }

    private static let abbreviations: Set<String> = [
        "mr", "mrs", "ms", "dr", "prof", "sr", "jr", "st", "vs", "etc", "no", "fig",
        "approx", "inc", "ltd", "co", "dept", "e.g", "i.e", "a.m", "p.m", "u.s", "u.k"
    ]

    public static func split(_ text: String, final: Bool) -> [Part] {
        let scalars = Array(text.unicodeScalars)
        var parts: [Part] = []
        var start = 0
        var i = 0

        while i < scalars.count {
            if !isStop(scalars[i]) {
                i += 1
                continue
            }
            let stop = i
            while i + 1 < scalars.count && isStop(scalars[i + 1]) { i += 1 }
            let punctuationEnd = i
            while i + 1 < scalars.count && isCloser(scalars[i + 1]) { i += 1 }
            let end = i + 1
            if end < scalars.count && !CharacterSet.whitespacesAndNewlines.contains(scalars[end]) {
                i += 1
                continue
            }
            if scalars[stop] == "." && !hasStrongStop(scalars[stop...punctuationEnd])
                && (stop != punctuationEnd || isAmbiguousPeriod(scalars, stop: stop, end: end)) {
                i += 1
                continue
            }
            let sentence = String(String.UnicodeScalarView(scalars[start..<end]))
                .trimmingCharacters(in: .whitespacesAndNewlines)
            if !sentence.unicodeScalars.contains(where: { CharacterSet.letters.contains($0) }) {
                i += 1
                continue
            }
            parts.append(Part(text: sentence, ready: true))
            start = end
            i += 1
        }

        let tail = String(String.UnicodeScalarView(scalars[start...]))
            .trimmingCharacters(in: .whitespacesAndNewlines)
        if !tail.isEmpty {
            parts.append(Part(text: tail, ready: final))
        }
        return parts
    }

    private static func isAmbiguousPeriod(_ scalars: [UnicodeScalar], stop: Int, end: Int) -> Bool {
        var start = stop
        while start > 0 && (CharacterSet.letters.contains(scalars[start - 1]) || scalars[start - 1] == ".") {
            start -= 1
        }
        let token = String(String.UnicodeScalarView(scalars[start..<stop]))
        let lower = token.lowercased()
        if abbreviations.contains(lower) { return true }
        if token.count == 1, let first = token.unicodeScalars.first,
           CharacterSet.uppercaseLetters.contains(first), token != "I" {
            return true
        }
        if token.contains(".") && token.split(separator: ".", omittingEmptySubsequences: false).allSatisfy({ $0.count == 1 }) {
            return true
        }
        if end == scalars.count && stop > 0 && CharacterSet.decimalDigits.contains(scalars[stop - 1]) {
            return true
        }
        if end > stop + 1 {
            var next = end
            while next < scalars.count && CharacterSet.whitespacesAndNewlines.contains(scalars[next]) {
                next += 1
            }
            if next < scalars.count && CharacterSet.lowercaseLetters.contains(scalars[next]) {
                return true
            }
        }
        return false
    }

    private static func hasStrongStop(_ slice: ArraySlice<UnicodeScalar>) -> Bool {
        slice.contains { $0 == "?" || $0 == "!" || $0 == "。" || $0 == "？" || $0 == "！" }
    }

    private static func isStop(_ c: UnicodeScalar) -> Bool {
        c == "." || c == "?" || c == "!" || c == "。" || c == "？" || c == "！"
    }

    private static func isCloser(_ c: UnicodeScalar) -> Bool {
        c == "\"" || c == "'" || c == "”" || c == "’" || c == ")" || c == "]" || c == "}"
    }
}
