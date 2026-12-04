import AppKit
import LiveCaptionsCore

/// Borderless-capable window supporting Option+drag and Option+arrow movement in compact mode.
final class CaptionWindow: NSWindow {
    var isCompactMode: Bool = false
    var onReturnToFull: (() -> Void)?
    var onToggleCompact: (() -> Void)?
    var onJumpToLatest: (() -> Void)?

    override var canBecomeKey: Bool { true }
    override var canBecomeMain: Bool { true }

    override func keyDown(with event: NSEvent) {
        let flags = event.modifierFlags.intersection(.deviceIndependentFlagsMask)

        // Esc exits compact mode.
        if event.keyCode == 53 && isCompactMode {
            onReturnToFull?()
            return
        }

        // Ctrl+Shift+M or Cmd+Shift+M toggles compact mode.
        if event.charactersIgnoringModifiers?.lowercased() == "m",
           flags.contains(.shift),
           (flags.contains(.control) || flags.contains(.command)) {
            onToggleCompact?()
            return
        }

        // Ctrl+End (keyCode 119) or Cmd+Down (keyCode 125) jumps to latest.
        if (event.keyCode == 119 && flags.contains(.control)) || (event.keyCode == 125 && flags.contains(.command)) {
            onJumpToLatest?()
            return
        }

        // Option + Arrow keys move compact window.
        if isCompactMode && flags.contains(.option) {
            let step: CGFloat = 16
            var origin = frame.origin
            switch event.keyCode {
            case 123: origin.x -= step // Left
            case 124: origin.x += step // Right
            case 125: origin.y -= step // Down
            case 126: origin.y += step // Up
            default:
                super.keyDown(with: event)
                return
            }
            setFrameOrigin(origin)
            return
        }

        super.keyDown(with: event)
    }
}

/// Custom NSTextView that allows Option+drag window movement in compact mode while keeping normal selection drag.
final class CaptionTextView: NSTextView {
    var isCompactMode: Bool = false
    var contextMenuProvider: (() -> NSMenu)?

    override func mouseDown(with event: NSEvent) {
        if isCompactMode && event.modifierFlags.contains(.option) {
            window?.performDrag(with: event)
            return
        }
        super.mouseDown(with: event)
    }

    override func menu(for event: NSEvent) -> NSMenu? {
        contextMenuProvider?() ?? super.menu(for: event)
    }
}

final class DragHandleView: NSView {
    override func draw(_ dirtyRect: NSRect) {
        NSColor(calibratedWhite: 0.90, alpha: 1.0).setFill()
        dirtyRect.fill()
    }

    override func mouseDown(with event: NSEvent) {
        window?.performDrag(with: event)
    }
}

@MainActor
final class MainWindowController: NSWindowController, NSWindowDelegate {
    private let captionWindow: CaptionWindow
    private let captions = CaptionAccumulator()
    private let reader: CaptionReader
    private let sessionStore = SessionStore()

    private let dragHandle = DragHandleView()
    private let toolbarStack = NSStackView()
    private let secondaryToolbarStack = NSStackView()
    private let statusBar = NSStackView()
    private let scrollView = NSScrollView()
    private let textView = CaptionTextView()

    private let pauseButton = NSButton(title: "暂停记录", target: nil, action: nil)
    private let reconnectButton = NSButton(title: "重新连接", target: nil, action: nil)
    private let languagePopup = NSPopUpButton(frame: .zero, pullsDown: false)
    private let compactButton = NSButton(title: "精炼模式", target: nil, action: nil)
    private let latestButton = NSButton(title: "回到最新", target: nil, action: nil)
    private let copyButton = NSButton(title: "复制全部", target: nil, action: nil)
    private let exportButton = NSButton(title: "导出文本", target: nil, action: nil)
    private let historyButton = NSButton(title: "历史文件", target: nil, action: nil)
    private let fontMinusButton = NSButton(title: "A-", target: nil, action: nil)
    private let fontPlusButton = NSButton(title: "A+", target: nil, action: nil)
    private let topMostCheckbox = NSButton(checkboxWithTitle: "窗口置顶", target: nil, action: nil)
    private let translateCheckbox = NSButton(checkboxWithTitle: "英语字幕翻译为中文", target: nil, action: nil)
    private let earlyTranslateCheckbox = NSButton(checkboxWithTitle: "提前翻译未定稿字幕", target: nil, action: nil)

    private let statusLabel = NSTextField(labelWithString: "正在连接本机识别引擎…")
    private let translationStatusLabel = NSTextField(labelWithString: "")
    private let saveStatusLabel = NSTextField(labelWithString: "")

    private var currentFontSize: CGFloat = 15
    private var followLatest: Bool = true
    private var isCompactMode: Bool = false
    private var savedFullFrame: NSRect = NSRect(x: 200, y: 200, width: 780, height: 520)
    private var savedCompactFrame: NSRect?
    private var currentLanguage: String?
    private var availableLanguages: [String] = []
    private var lastRenderedDisplay: String = ""

    private var translationRun: CaptionTranslationRun?
    private var earlyTranslator: EarlyCaptionTranslation?
    private var finalizedPendingCount = 0
    private var finalizedFailedCount = 0
    private var translationEnabled = false
    private var earlyTranslationEnabled = false

    private var autosaveTimer: Timer?
    private var earlyFlushTimer: Timer?
    private var isShuttingDown = false

    private var dragHandleHeightConstraint: NSLayoutConstraint?

    init(reader: CaptionReader = CaptionReader()) {
        self.reader = reader
        let window = CaptionWindow(
            contentRect: NSRect(x: 200, y: 200, width: 780, height: 520),
            styleMask: [.titled, .closable, .miniaturizable, .resizable],
            backing: .buffered,
            defer: false
        )
        window.title = "字幕历史 · LiveCaptionsHistory"
        window.minSize = NSSize(width: 480, height: 280)
        window.level = .floating
        // Exclude main caption window from macOS screen capture / screen sharing by default.
        window.sharingType = .none
        window.center()
        self.captionWindow = window
        super.init(window: window)

        window.delegate = self
        window.onReturnToFull = { [weak self] in self?.setCompactMode(false) }
        window.onToggleCompact = { [weak self] in self?.toggleCompactMode() }
        window.onJumpToLatest = { [weak self] in self?.jumpToLatest() }

        setupUI()
        wireReader()
        startTimers()
    }

    required init?(coder: NSCoder) { nil }

    func startEngine() {
        reader.start()
    }

    private func setupUI() {
        guard let content = captionWindow.contentView else { return }

        pauseButton.target = self
        pauseButton.action = #selector(togglePause)
        reconnectButton.target = self
        reconnectButton.action = #selector(reconnectEngine)
        languagePopup.target = self
        languagePopup.action = #selector(languageChanged)
        languagePopup.addItem(withTitle: "识别语言…")
        languagePopup.isEnabled = false

        compactButton.target = self
        compactButton.action = #selector(toggleCompactAction)
        latestButton.target = self
        latestButton.action = #selector(jumpToLatestAction)
        latestButton.isHidden = true

        copyButton.target = self
        copyButton.action = #selector(copyAllAction)
        exportButton.target = self
        exportButton.action = #selector(exportAction)
        historyButton.target = self
        historyButton.action = #selector(openHistoryFolder)
        fontMinusButton.target = self
        fontMinusButton.action = #selector(decreaseFont)
        fontPlusButton.target = self
        fontPlusButton.action = #selector(increaseFont)

        topMostCheckbox.state = .on
        topMostCheckbox.target = self
        topMostCheckbox.action = #selector(toggleTopMost)

        translateCheckbox.state = .off
        translateCheckbox.target = self
        translateCheckbox.action = #selector(toggleTranslate)

        earlyTranslateCheckbox.state = .off
        earlyTranslateCheckbox.isEnabled = false
        earlyTranslateCheckbox.target = self
        earlyTranslateCheckbox.action = #selector(toggleEarlyTranslate)

        toolbarStack.orientation = .horizontal
        toolbarStack.spacing = 6
        toolbarStack.alignment = .centerY
        toolbarStack.translatesAutoresizingMaskIntoConstraints = false
        for v: NSView in [pauseButton, reconnectButton, languagePopup, compactButton, latestButton, fontMinusButton, fontPlusButton, copyButton, exportButton, historyButton] {
            toolbarStack.addArrangedSubview(v)
        }

        secondaryToolbarStack.orientation = .horizontal
        secondaryToolbarStack.spacing = 12
        secondaryToolbarStack.alignment = .centerY
        secondaryToolbarStack.translatesAutoresizingMaskIntoConstraints = false
        for v: NSView in [topMostCheckbox, translateCheckbox, earlyTranslateCheckbox] {
            secondaryToolbarStack.addArrangedSubview(v)
        }

        dragHandle.translatesAutoresizingMaskIntoConstraints = false
        dragHandle.isHidden = true
        let handleH = dragHandle.heightAnchor.constraint(equalToConstant: 0)
        dragHandleHeightConstraint = handleH

        scrollView.hasVerticalScroller = true
        scrollView.borderType = .bezelBorder
        scrollView.translatesAutoresizingMaskIntoConstraints = false
        scrollView.contentView.postsBoundsChangedNotifications = true
        NotificationCenter.default.addObserver(
            self,
            selector: #selector(scrollBoundsChanged),
            name: NSView.boundsDidChangeNotification,
            object: scrollView.contentView
        )

        textView.isEditable = false
        textView.isSelectable = true
        textView.isRichText = false
        textView.font = NSFont.systemFont(ofSize: currentFontSize)
        textView.textContainerInset = NSSize(width: 8, height: 8)
        textView.autoresizingMask = [.width]
        textView.contextMenuProvider = { [weak self] in self?.buildContextMenu() ?? NSMenu() }
        scrollView.documentView = textView

        statusLabel.font = NSFont.systemFont(ofSize: 12)
        statusLabel.textColor = .secondaryLabelColor
        translationStatusLabel.font = NSFont.systemFont(ofSize: 12)
        translationStatusLabel.textColor = .secondaryLabelColor
        saveStatusLabel.font = NSFont.systemFont(ofSize: 12)
        saveStatusLabel.textColor = .tertiaryLabelColor

        statusBar.orientation = .horizontal
        statusBar.spacing = 12
        statusBar.translatesAutoresizingMaskIntoConstraints = false
        statusBar.addArrangedSubview(statusLabel)
        statusBar.addArrangedSubview(translationStatusLabel)
        statusBar.addArrangedSubview(NSView())
        statusBar.addArrangedSubview(saveStatusLabel)

        let rootStack = NSStackView(views: [dragHandle, toolbarStack, secondaryToolbarStack, scrollView, statusBar])
        rootStack.orientation = .vertical
        rootStack.spacing = 6
        rootStack.alignment = .leading
        rootStack.edgeInsets = NSEdgeInsets(top: 8, left: 10, bottom: 8, right: 10)
        rootStack.translatesAutoresizingMaskIntoConstraints = false

        content.addSubview(rootStack)
        NSLayoutConstraint.activate([
            handleH,
            dragHandle.widthAnchor.constraint(equalTo: rootStack.widthAnchor),
            scrollView.widthAnchor.constraint(equalTo: rootStack.widthAnchor, constant: -20),
            statusBar.widthAnchor.constraint(equalTo: rootStack.widthAnchor, constant: -20),

            rootStack.topAnchor.constraint(equalTo: content.topAnchor),
            rootStack.leadingAnchor.constraint(equalTo: content.leadingAnchor),
            rootStack.trailingAnchor.constraint(equalTo: content.trailingAnchor),
            rootStack.bottomAnchor.constraint(equalTo: content.bottomAnchor)
        ])
    }

    private func buildContextMenu() -> NSMenu {
        let menu = NSMenu()

        let pauseTitle = captions.recording ? "暂停记录" : "继续记录"
        let pauseItem = NSMenuItem(title: pauseTitle, action: #selector(togglePause), keyEquivalent: "")
        pauseItem.target = self
        menu.addItem(pauseItem)

        let topItem = NSMenuItem(title: "窗口置顶", action: #selector(toggleTopMostMenu), keyEquivalent: "")
        topItem.state = topMostCheckbox.state
        topItem.target = self
        menu.addItem(topItem)

        let transItem = NSMenuItem(title: "英语字幕翻译为中文", action: #selector(toggleTranslateMenu), keyEquivalent: "")
        transItem.state = translationEnabled ? .on : .off
        transItem.target = self
        menu.addItem(transItem)

        if translationEnabled {
            let earlyItem = NSMenuItem(title: "提前翻译未定稿字幕", action: #selector(toggleEarlyTranslateMenu), keyEquivalent: "")
            earlyItem.state = earlyTranslationEnabled ? .on : .off
            earlyItem.target = self
            menu.addItem(earlyItem)
        }

        menu.addItem(.separator())

        let modeTitle = isCompactMode ? "返回完整界面" : "精炼模式"
        let modeItem = NSMenuItem(title: modeTitle, action: #selector(toggleCompactAction), keyEquivalent: "")
        modeItem.target = self
        menu.addItem(modeItem)

        let latestItem = NSMenuItem(title: "回到最新", action: #selector(jumpToLatestAction), keyEquivalent: "")
        latestItem.target = self
        menu.addItem(latestItem)

        menu.addItem(.separator())

        let copyItem = NSMenuItem(title: "复制全部", action: #selector(copyAllAction), keyEquivalent: "")
        copyItem.target = self
        menu.addItem(copyItem)

        let exportItem = NSMenuItem(title: "导出文本…", action: #selector(exportAction), keyEquivalent: "")
        exportItem.target = self
        menu.addItem(exportItem)

        menu.addItem(.separator())

        let closeItem = NSMenuItem(title: "关闭窗口", action: #selector(closeWindowAction), keyEquivalent: "")
        closeItem.target = self
        menu.addItem(closeItem)

        return menu
    }

    private func wireReader() {
        reader.onReading = { [weak self] reading in
            Task { @MainActor [weak self] in
                self?.handleReading(reading)
            }
        }
    }

    private func startTimers() {
        autosaveTimer = Timer.scheduledTimer(withTimeInterval: 2.0, repeats: true) { [weak self] _ in
            Task { @MainActor [weak self] in
                self?.autosaveNow()
            }
        }
        earlyFlushTimer = Timer.scheduledTimer(withTimeInterval: 0.1, repeats: true) { [weak self] _ in
            Task { @MainActor [weak self] in
                self?.flushEarlyTranslation()
            }
        }
    }

    private func nowMs() -> Int64 {
        Int64(ProcessInfo.processInfo.systemUptime * 1000)
    }

    private func handleReading(_ reading: CaptionReading) {
        guard reader.isCurrent(reading) else { return }
        statusLabel.stringValue = reading.state

        if let langs = reading.languages, !langs.isEmpty {
            availableLanguages = langs
            currentLanguage = reading.language
            languagePopup.removeAllItems()
            languagePopup.addItems(withTitles: langs)
            if let lang = reading.language, let idx = langs.firstIndex(of: lang) {
                languagePopup.selectItem(at: idx)
            }
            languagePopup.isEnabled = true
        }

        if reading.sourceClosed {
            earlyTranslator?.discardCurrent()
            captions.sourceClosed()
            renderDisplayText()
            updateTranslationStatus()
            return
        }

        if let text = reading.text {
            var finalized: FinalizedCaption?
            _ = captions.observeRecognition(text, isFinal: reading.isFinal, finalized: &finalized)

            if translationEnabled && CaptionTranslationRun.isEnglish(currentLanguage) {
                if let early = earlyTranslator, earlyTranslationEnabled {
                    let target = finalized ?? FinalizedCaption(index: captions.currentIndex, text: captions.currentText)
                    if !target.text.isEmpty {
                        early.observe(target, final: reading.isFinal, now: nowMs())
                    }
                } else if let finalized, let run = translationRun {
                    if run.tryQueue(caption: finalized, language: currentLanguage) {
                        finalizedPendingCount += 1
                    }
                }
            }

            renderDisplayText()
            updateTranslationStatus()
        }
    }

    private func flushEarlyTranslation() {
        guard let early = earlyTranslator, early.hasDebouncedWork else { return }
        early.flush(now: nowMs())
        updateTranslationStatus()
    }

    private func renderDisplayText() {
        let next = captions.displayText
        if next == lastRenderedDisplay { return }

        let oldRange = textView.selectedRange()
        let clipView = scrollView.contentView
        let oldOrigin = clipView.bounds.origin

        let prefix = CaptionAccumulator.commonPrefix(lastRenderedDisplay, next)
        let nsOldLen = (lastRenderedDisplay as NSString).length
        let nsNext = next as NSString

        if prefix == nsOldLen {
            let suffix = nsNext.substring(from: prefix)
            textView.textStorage?.append(NSAttributedString(
                string: suffix,
                attributes: [.font: NSFont.systemFont(ofSize: currentFontSize), .foregroundColor: NSColor.textColor]
            ))
        } else {
            let replaceRange = NSRange(location: prefix, length: nsOldLen - prefix)
            let replacement = nsNext.substring(from: prefix)
            textView.textStorage?.replaceCharacters(
                in: replaceRange,
                with: NSAttributedString(
                    string: replacement,
                    attributes: [.font: NSFont.systemFont(ofSize: currentFontSize), .foregroundColor: NSColor.textColor]
                )
            )
        }
        lastRenderedDisplay = next

        let newLen = nsNext.length
        let clampedLoc = min(oldRange.location, newLen)
        let clampedLen = min(oldRange.length, newLen - clampedLoc)
        if clampedLen > 0 {
            textView.setSelectedRange(NSRange(location: clampedLoc, length: clampedLen))
        }

        if followLatest {
            textView.scrollToEndOfDocument(nil)
        } else {
            clipView.scroll(to: oldOrigin)
            scrollView.reflectScrolledClipView(clipView)
        }
    }

    @objc private func scrollBoundsChanged() {
        guard let docView = scrollView.documentView else { return }
        let visibleMaxY = scrollView.contentView.bounds.maxY
        let docHeight = docView.bounds.height
        let atBottom = (docHeight - visibleMaxY) <= 24
        followLatest = atBottom
        latestButton.isHidden = atBottom
    }

    private func jumpToLatest() {
        followLatest = true
        latestButton.isHidden = true
        textView.scrollToEndOfDocument(nil)
    }

    @objc private func jumpToLatestAction() {
        jumpToLatest()
    }

    // MARK: - Controls

    @objc private func togglePause() {
        if captions.recording {
            earlyTranslator?.discardCurrent()
            captions.pause()
            reader.pause()
            pauseButton.title = "继续记录"
        } else {
            captions.resume()
            reader.resume()
            pauseButton.title = "暂停记录"
        }
        renderDisplayText()
    }

    @objc private func reconnectEngine() {
        earlyTranslator?.discardCurrent()
        captions.sourceClosed()
        reader.restart()
    }

    @objc private func languageChanged() {
        guard let title = languagePopup.selectedItem?.title, availableLanguages.contains(title) else { return }
        currentLanguage = title
        earlyTranslator?.discardCurrent()
        reader.setLanguage(title)
    }

    @objc private func toggleTopMost() {
        captionWindow.level = (topMostCheckbox.state == .on) ? .floating : .normal
    }

    @objc private func toggleTopMostMenu() {
        topMostCheckbox.state = (topMostCheckbox.state == .on) ? .off : .on
        toggleTopMost()
    }

    @objc private func decreaseFont() {
        currentFontSize = max(11, currentFontSize - 1)
        applyFont()
    }

    @objc private func increaseFont() {
        currentFontSize = min(32, currentFontSize + 1)
        applyFont()
    }

    private func applyFont() {
        let font = NSFont.systemFont(ofSize: currentFontSize)
        textView.font = font
        if let storage = textView.textStorage, storage.length > 0 {
            storage.addAttribute(.font, value: font, range: NSRange(location: 0, length: storage.length))
        }
    }

    // MARK: - Translation

    @objc private func toggleTranslate() {
        setTranslationEnabled(translateCheckbox.state == .on)
    }

    @objc private func toggleTranslateMenu() {
        let next = !translationEnabled
        translateCheckbox.state = next ? .on : .off
        setTranslationEnabled(next)
    }

    @objc private func toggleEarlyTranslate() {
        setEarlyTranslationEnabled(earlyTranslateCheckbox.state == .on)
    }

    @objc private func toggleEarlyTranslateMenu() {
        let next = !earlyTranslationEnabled
        earlyTranslateCheckbox.state = next ? .on : .off
        setEarlyTranslationEnabled(next)
    }

    private func setTranslationEnabled(_ enable: Bool) {
        if !enable {
            translationEnabled = false
            earlyTranslationEnabled = false
            earlyTranslateCheckbox.state = .off
            earlyTranslateCheckbox.isEnabled = false
            earlyTranslator?.stop()
            earlyTranslator = nil
            finalizedPendingCount = 0
            if let run = translationRun {
                translationRun = nil
                Task { await run.stop() }
            }
            updateTranslationStatus()
            return
        }

        guard let client = CaptionLlmClient.tryCreate() else {
            translateCheckbox.state = .off
            translationEnabled = false
            let alert = NSAlert()
            alert.messageText = "未找到 LLM 翻译配置"
            alert.informativeText = "请先在 \(CaptionLlmClient.settingsPath) 写入 endpoint / model（及可选 apiKey），或设置 CTRLLOOKUP_LLM_ENDPOINT 和 CTRLLOOKUP_LLM_MODEL 环境变量。"
            alert.runModal()
            return
        }

        translationEnabled = true
        earlyTranslateCheckbox.isEnabled = true
        finalizedPendingCount = 0
        finalizedFailedCount = 0

        let run = CaptionTranslationRun(client: client) { [weak self] activeRun, request, translated in
            Task { @MainActor [weak self] in
                guard let self, self.translationRun === activeRun else { return }
                if request.revision != 0 {
                    if self.earlyTranslator?.complete(request, translation: translated) == true {
                        self.renderDisplayText()
                        self.updateTranslationStatus()
                    }
                } else {
                    self.finalizedPendingCount = max(0, self.finalizedPendingCount - 1)
                    if let translated {
                        _ = self.captions.applyTranslation(request.caption, translation: translated)
                        self.renderDisplayText()
                    } else {
                        self.finalizedFailedCount += 1
                    }
                    self.updateTranslationStatus()
                }
            }
        }
        translationRun = run
        updateTranslationStatus()
    }

    private func setEarlyTranslationEnabled(_ enable: Bool) {
        earlyTranslationEnabled = enable && translationEnabled
        if earlyTranslationEnabled, let run = translationRun {
            earlyTranslator = EarlyCaptionTranslation(captions: captions) { work in
                run.tryQueue(work)
            }
        } else {
            earlyTranslator?.stop()
            earlyTranslator = nil
        }
        updateTranslationStatus()
    }

    private func updateTranslationStatus() {
        guard translationEnabled else {
            translationStatusLabel.stringValue = ""
            return
        }
        let pending = finalizedPendingCount + (earlyTranslator?.pendingCount ?? 0)
        let failed = finalizedFailedCount + (earlyTranslator?.failedCount ?? 0)
        if pending > 0 || failed > 0 {
            translationStatusLabel.stringValue = "译文等待: \(pending)  失败: \(failed)"
        } else {
            translationStatusLabel.stringValue = "翻译已开启"
        }
    }

    // MARK: - Compact Mode

    @objc private func toggleCompactAction() {
        toggleCompactMode()
    }

    func toggleCompactMode() {
        setCompactMode(!isCompactMode)
    }

    func setCompactMode(_ compact: Bool) {
        guard compact != isCompactMode else { return }
        if compact {
            savedFullFrame = captionWindow.frame
            isCompactMode = true
            captionWindow.isCompactMode = true
            textView.isCompactMode = true

            toolbarStack.isHidden = true
            secondaryToolbarStack.isHidden = true
            statusBar.isHidden = true
            dragHandle.isHidden = false
            dragHandleHeightConstraint?.constant = 14

            captionWindow.styleMask = [.borderless, .resizable]
            captionWindow.minSize = NSSize(width: 280, height: 100)
            let targetFrame = savedCompactFrame ?? NSRect(
                x: savedFullFrame.midX - 320,
                y: savedFullFrame.midY - 120,
                width: 640,
                height: 240
            )
            captionWindow.setFrame(targetFrame, display: true)
            captionWindow.sharingType = .none
        } else {
            savedCompactFrame = captionWindow.frame
            isCompactMode = false
            captionWindow.isCompactMode = false
            textView.isCompactMode = false

            dragHandle.isHidden = true
            dragHandleHeightConstraint?.constant = 0
            toolbarStack.isHidden = false
            secondaryToolbarStack.isHidden = false
            statusBar.isHidden = false

            captionWindow.styleMask = [.titled, .closable, .miniaturizable, .resizable]
            captionWindow.title = "字幕历史 · LiveCaptionsHistory"
            captionWindow.minSize = NSSize(width: 480, height: 280)
            captionWindow.setFrame(savedFullFrame, display: true)
            captionWindow.sharingType = .none
        }
    }

    // MARK: - Copy / Export / Autosave / Shutdown

    @objc private func copyAllAction() {
        let pb = NSPasteboard.general
        pb.clearContents()
        pb.setString(captions.displayText, forType: .string)
    }

    @objc private func exportAction() {
        let panel = NSSavePanel()
        panel.nameFieldStringValue = sessionStore.fileURL.lastPathComponent
        panel.allowedContentTypes = [.plainText]
        if panel.runModal() == .OK, let url = panel.url {
            do {
                try captions.displayText.write(to: url, atomically: true, encoding: .utf8)
            } catch {
                let alert = NSAlert()
                alert.messageText = "导出失败"
                alert.informativeText = error.localizedDescription
                alert.runModal()
            }
        }
    }

    @objc private func openHistoryFolder() {
        try? FileManager.default.createDirectory(at: SessionStore.sessionsDirectory, withIntermediateDirectories: true)
        NSWorkspace.shared.open(SessionStore.sessionsDirectory)
    }

    @objc private func closeWindowAction() {
        captionWindow.performClose(nil)
    }

    @discardableResult
    private func autosaveNow() -> Bool {
        do {
            if try sessionStore.saveIfChanged(captions.text) {
                let f = DateFormatter()
                f.dateFormat = "HH:mm:ss"
                saveStatusLabel.stringValue = "已自动保存 \(f.string(from: Date()))"
            }
            return true
        } catch {
            saveStatusLabel.stringValue = "自动保存失败"
            return false
        }
    }

    func windowShouldClose(_ sender: NSWindow) -> Bool {
        if isShuttingDown { return true }
        // Save raw transcript first; if saving fails, restore full UI and keep window open.
        if !autosaveNow() {
            if isCompactMode { setCompactMode(false) }
            let alert = NSAlert()
            alert.messageText = "保存会话记录失败"
            alert.informativeText = "为避免丢失记录，窗口保持打开。你可以重试关闭或手动导出文本。"
            alert.runModal()
            return false
        }

        isShuttingDown = true
        autosaveTimer?.invalidate()
        earlyFlushTimer?.invalidate()
        earlyTranslator?.stop()

        let stopReader = reader.disposeAsync()
        let activeRun = translationRun
        translationRun = nil

        // Hide visible window right away while bounded background cleanup runs (up to 2s).
        captionWindow.orderOut(nil)
        Task.detached {
            let cleanup = Task {
                await stopReader.value
                if let activeRun { await activeRun.stop() }
            }
            let deadline = Date().addingTimeInterval(2.0)
            while !cleanup.isCancelled && Date() < deadline {
                if await Task.yield() == () {}
                try? await Task.sleep(nanoseconds: 50_000_000)
                // Exit as soon as reader is done.
                break
            }
            await cleanup.value
            await MainActor.run { NSApp.terminate(nil) }
        }
        return false
    }
}
