using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace LiveCaptionsHistory;

public partial class MainWindow : Window
{
    private readonly CaptionAccumulator _captions = new();
    private readonly CaptionReader _reader = new();
    private readonly EnglishDictionary _dictionary = new();
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer _dictionaryLookupTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly string _sessionPath;
    private readonly string _historyDirectory;
    private bool _following = true;
    private bool _changingText;
    private bool _applyingTranscriptEdit;
    private double _preservedTextOffset;
    private bool _dirty;
    private Task _saveTask = Task.CompletedTask;
    private string? _lastExportedTranscript;
    private bool _closed;
    private bool _closeAfterSave;
    private Func<string, bool>? _confirmCloseWithoutSaving = null; // Injectable by the shutdown diagnostic.
    private bool _changingLanguage;
    private int _unreadUpdates;
    private int _dictionaryLookupRevision;
    private bool _selectionGestureActive;
    private bool _restoreFollowingAfterSelection;
    private bool _pendingTranscriptRender;
    private string? _pendingTranscriptText;
    private bool _hasDeferredRecognitionUpdate;
    private bool _pendingTranscriptFlushQueued;
    private string _lastSourceState = "正在启动本机识别引擎…";
    private sealed record RecognitionLanguage(string Code, string Name)
    {
        public override string ToString() => Name;
    }

    public MainWindow()
    {
        InitializeComponent();
        TopmostCheck.IsChecked = true;
        TranscriptBox.AddHandler(RequestBringIntoViewEvent,
            new RequestBringIntoViewEventHandler(KeepTranscriptViewport), handledEventsToo: true);
        _historyDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LiveCaptionsHistory", "Sessions");
        _sessionPath = Path.Combine(_historyDirectory, $"字幕-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}.txt");
        SessionLabel.Text = $"本次记录  {DateTime.Now:MM月dd日 HH:mm}";
        _reader.Reading += reading => Dispatcher.BeginInvoke(() => Receive(reading));
        Deactivated += (_, _) => CancelDictionaryLookup();
        LocationChanged += (_, _) => InvalidateDictionaryLookup();
        SizeChanged += (_, _) => InvalidateDictionaryLookup();
        _saveTimer.Tick += async (_, _) => await SaveAsync();
        _dictionaryLookupTimer.Tick += async (_, _) => await LookupSelectedWordAsync();
        TranscriptBox.AddHandler(MouseLeftButtonUpEvent,
            new MouseButtonEventHandler(TranscriptSelectionFinished), handledEventsToo: true);
        _earlyTimer.Tick += (_, _) => FlushEarlyTranslation();
    }
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // Full and compact mode share this HWND. Set the affinity before the window is shown.
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041)
            && !SetWindowDisplayAffinity(new WindowInteropHelper(this).Handle, WdaExcludeFromCapture))
        {
            Trace.TraceWarning("Could not exclude the caption window from capture (Win32 error {0}).",
                Marshal.GetLastWin32Error());
        }
    }

    private const uint WdaExcludeFromCapture = 0x00000011;

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _reader.Start();
        _saveTimer.Start();
    }
    private void Receive(CaptionReading reading)
    {
        if (_closed || !_reader.IsCurrent(reading)) return;
        _lastSourceState = reading.State;
        SourceStatus.Text = reading.State;
        UpdateLanguages(reading);
        if (reading.SourceClosed || reading.Languages is not null || reading.Language is not null)
            _activeRecognitionLanguage = reading.SourceClosed ? null : reading.Language;
        if (reading.SourceClosed)
        {
            DiscardUnfinishedTranslation();
            _captions.SourceClosed();
            RenderText();
        }
        if (reading.Text is { } text)
        {
            var changed = _captions.ObserveRecognition(text, reading.IsFinal, out var finalized);
            ObserveTranslation(changed, finalized);
            if (changed)
            {
                _dirty = true;
                RenderText();
            }
            else if (finalized is not null && _earlyMode)
                RenderTranscript(_captions.DisplayText, translationOnly: true);
        }
        UpdateRecordingStatus();
    }
    private void UpdateLanguages(CaptionReading reading)
    {
        if (reading.Languages is null && reading.Language is null) return;
        _changingLanguage = true;
        try
        {
            var selected = reading.Language ?? LanguagePicker.SelectedValue as string;
            if (reading.Languages is not null)
            {
                LanguagePicker.ItemsSource = reading.Languages.Where(code => !string.IsNullOrWhiteSpace(code))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Select(code => new RecognitionLanguage(code, code.ToLowerInvariant() switch
                    {
                        "zh-cn" => "中文（简体）",
                        "en-us" => "英语",
                        _ => code
                    })).ToArray();
                LanguagePicker.IsEnabled = LanguagePicker.Items.Count > 0;
            }
            if (selected is not null)
                LanguagePicker.SelectedItem = LanguagePicker.Items.Cast<RecognitionLanguage>()
                    .FirstOrDefault(item => string.Equals(item.Code, selected, StringComparison.OrdinalIgnoreCase));
        }
        finally { _changingLanguage = false; }
    }
    private void LanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_changingLanguage || LanguagePicker.SelectedItem is not RecognitionLanguage language) return;
        DiscardUnfinishedTranslation();
        _captions.SourceClosed();
        RenderText();
        _lastSourceState = SourceStatus.Text = "正在切换识别语言…";
        _reader.SetLanguage(language.Code);
        UpdateRecordingStatus();
    }
    private void UpdateRecordingStatus()
    {
        RecordStatus.Text = !_captions.Recording ? "已暂停" : _lastSourceState.StartsWith("已连接") ? "正在记录" : "等待字幕";
        StatusDot.Fill = (Brush)FindResource(_captions.Recording && _lastSourceState.StartsWith("已连接") ? "AccentBrush" : "MutedBrush");
    }
    private void RenderText()
    {
        if (RenderTranscript(_captions.DisplayText, translationOnly: false)) _dirty = true;
    }
    private bool RenderTranscript(string text, bool translationOnly)
    {
        if (_selectionGestureActive || TranscriptBox.SelectionLength > 0
            || DictionaryPopupCard.Visibility == Visibility.Visible)
        {
            // Appending cannot alter an existing selection and lets new
            // finalized lines remain visible while the user reviews history.
            if (!_selectionGestureActive && text.StartsWith(TranscriptBox.Text, StringComparison.Ordinal))
                return ApplyTranscript(text, translationOnly);

            if (!_selectionGestureActive && TranscriptBox.SelectionLength > 0)
            {
                // A replacement wholly outside the selected range can be
                // applied safely (for example an older translated line).
                var current = TranscriptBox.Text;
                var prefix = CaptionAccumulator.CommonPrefix(current, text);
                var suffix = CommonSuffix(current, text, prefix);
                var selectionStart = TranscriptBox.SelectionStart;
                var selectionEnd = selectionStart + TranscriptBox.SelectionLength;
                var changeEnd = current.Length - suffix;
                if (selectionEnd <= prefix && DictionaryPopupCard.Visibility != Visibility.Visible)
                    return ApplyTranscript(text, translationOnly, preserveSuffix: true);
                if (selectionStart >= changeEnd && DictionaryPopupCard.Visibility != Visibility.Visible)
                    return ApplyTranscript(text, translationOnly, preserveSuffix: true);
            }
            // Keep the selected caption snapshot stable while the user is
            // reading or selecting. Recognition keeps updating the model; render
            // only the newest accumulated text after the selection is cleared.
            _pendingTranscriptText = text;
            _pendingTranscriptRender = true;
            if (!translationOnly)
            {
                _hasDeferredRecognitionUpdate = true;
                _dirty = true;
                if (!_following) { _unreadUpdates++; UpdateFollowStatus(); }
            }
            return false;
        }
        return ApplyTranscript(text, translationOnly);
    }
    private bool ApplyTranscript(string text, bool translationOnly, bool preserveSuffix = false)
    {
        _pendingTranscriptText = null;
        _pendingTranscriptRender = false;
        _hasDeferredRecognitionUpdate = false;
        var old = TranscriptBox.Text;
        if (text == old) return false;
        var selectionStart = TranscriptBox.SelectionStart;
        var selectionLength = TranscriptBox.SelectionLength;
        var offset = TranscriptBox.VerticalOffset;
        _preservedTextOffset = offset;
        var prefix = CaptionAccumulator.CommonPrefix(old, text);
        // Keep the popup during streaming appends and revisions after a selected
        // word, but invalidate it if a replacement changes that selection.
        if (selectionLength == 0 || prefix < selectionStart + selectionLength)
            InvalidateDictionaryLookup();
        _changingText = true;
        _applyingTranscriptEdit = true;
        TranscriptBox.BeginChange();
        try
        {
            if (prefix == old.Length)
            {
                // Append without moving the editing selection/caret. Selecting
                // the suffix first makes a focused TextBox scroll to its caret.
                TranscriptBox.AppendText(text[prefix..]);
            }
            else
            {
                // A translation may arrive for an older line. Leave the suffix and its selection intact.
                var suffix = translationOnly || preserveSuffix ? CommonSuffix(old, text, prefix) : 0;
                var oldEnd = old.Length - suffix;
                var newEnd = text.Length - suffix;
                TranscriptBox.Select(prefix, oldEnd - prefix);
                TranscriptBox.SelectedText = text[prefix..newEnd];
                if (translationOnly || preserveSuffix)
                {
                    int MapSelection(int position) => position >= oldEnd ? position + newEnd - oldEnd
                        : position <= prefix ? position : Math.Min(position, newEnd);
                    var start = MapSelection(selectionStart);
                    TranscriptBox.Select(start, MapSelection(selectionStart + selectionLength) - start);
                }
                else TranscriptBox.Select(Math.Min(selectionStart, text.Length), Math.Min(selectionLength, Math.Max(0, text.Length - selectionStart)));
            }
        }
        finally { TranscriptBox.EndChange(); _applyingTranscriptEdit = false; }
        UpdateEmptyState();
        CountLabel.Text = $"{text.Length:N0} 字";
        if (!translationOnly && !_following) _unreadUpdates++;
        // Wait for final line layout. Caret-induced scrolls are suppressed before
        // painting, and we move only if wrapping changed the bottom position.
        Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () =>
        {
            if (_closed) return;
            var target = _following ? Math.Max(0, TranscriptBox.ExtentHeight - TranscriptBox.ViewportHeight) : offset;
            if (Math.Abs(TranscriptBox.VerticalOffset - target) > 0.5)
                TranscriptBox.ScrollToVerticalOffset(target);
            _changingText = false;
            UpdateFollowStatus();
        });
        return true;
    }
    private static int CommonSuffix(string old, string text, int prefix)
    {
        var suffix = 0;
        var limit = Math.Min(old.Length, text.Length) - prefix;
        while (suffix < limit && old[^(suffix + 1)] == text[^(suffix + 1)]) suffix++;
        return suffix > 0 && char.IsLowSurrogate(old[old.Length - suffix]) ? suffix - 1 : suffix;
    }
    private void KeepTranscriptViewport(object sender, RequestBringIntoViewEventArgs e)
    {
        if (!_changingText) return;
        // WPF's caret moves the text view's IScrollInfo directly, then bubbles
        // BringIntoView. Restore that same scroll info in this turn, before a
        // frame can display the temporary caret location. Do not wait for idle.
        var scroll = FindTextScrollInfo(TranscriptBox);
        if (scroll is null) return;
        var target = _following ? Math.Max(0, scroll.ExtentHeight - scroll.ViewportHeight) : _preservedTextOffset;
        scroll.SetVerticalOffset(target);
        e.Handled = true;
    }
    private static IScrollInfo? FindTextScrollInfo(DependencyObject element)
    {
        // Prefer the text view over its outer ScrollContentPresenter.
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
            if (FindTextScrollInfo(VisualTreeHelper.GetChild(element, i)) is { } found) return found;
        return element is IScrollInfo { ScrollOwner: not null } scroll ? scroll : null;
    }
    private void TranscriptScrolled(object sender, ScrollChangedEventArgs e)
    {
        if (e.VerticalChange != 0) InvalidateDictionaryLookup();
        if (_changingText || e.ExtentHeightChange != 0 || e.ViewportHeightChange != 0 || e.VerticalChange == 0) return;
        _following = e.VerticalOffset >= e.ExtentHeight - e.ViewportHeight - 8;
        if (_following) _unreadUpdates = 0;
        UpdateFollowStatus();
    }
    private void TranscriptFocusLost(object sender, RoutedEventArgs e) => CancelDictionaryLookup();
    private void CancelDictionaryLookup()
    {
        InvalidateDictionaryLookup();
        ResumeFollowAfterSelectionCleared();
    }
    private void TranscriptWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta > 0) { _following = false; UpdateFollowStatus(); }
        InvalidateDictionaryLookup();
    }

    private void TranscriptSelectionStarted(object sender, MouseButtonEventArgs e)
    {
        if (TranscriptBox.SelectionLength == 0) _restoreFollowingAfterSelection = _following;
        _selectionGestureActive = true;
        InvalidateDictionaryLookup();
    }

    private void TranscriptSelectionFinished(object sender, MouseButtonEventArgs e)
    {
        _selectionGestureActive = false;
        ScheduleDictionaryLookup();
    }

    private void TranscriptSelectionKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.LeftShift or Key.RightShift or Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt)
            return;
        _selectionGestureActive = false;
        ScheduleDictionaryLookup();
    }

    private void TranscriptSelectionChanged(object sender, RoutedEventArgs e)
    {
        if (TranscriptBox is null || DictionaryPopupCard is null) return; // XAML can fire during initialization.
        if (_applyingTranscriptEdit) return;
        InvalidateDictionaryLookup();
        if (!_selectionGestureActive)
        {
            ScheduleDictionaryLookup();
            if (TranscriptBox.SelectionLength == 0) SchedulePendingTranscriptRender();
        }
    }

    private void InvalidateDictionaryLookup()
    {
        _dictionaryLookupRevision++;
        _dictionaryLookupTimer.Stop();
        HideDictionaryPopup();
    }

    private void ScheduleDictionaryLookup()
    {
        _dictionaryLookupRevision++;
        _dictionaryLookupTimer.Stop();
        HideDictionaryPopup();
        if (TranscriptBox.SelectionLength > 0 && !_closed)
            _dictionaryLookupTimer.Start();
        else if (!_selectionGestureActive)
        {
            ResumeFollowAfterSelectionCleared();
            SchedulePendingTranscriptRender();
        }
    }

    private void ResumeFollowAfterSelectionCleared()
    {
        if (!_restoreFollowingAfterSelection || _selectionGestureActive || TranscriptBox.SelectionLength != 0) return;
        _restoreFollowingAfterSelection = false;
        ReturnToLatest(clearSelection: false);
    }

    private void SchedulePendingTranscriptRender()
    {
        if (_pendingTranscriptFlushQueued || !_pendingTranscriptRender) return;
        _pendingTranscriptFlushQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () =>
        {
            _pendingTranscriptFlushQueued = false;
            if (_closed || !_pendingTranscriptRender || _selectionGestureActive || TranscriptBox.SelectionLength > 0
                || DictionaryPopupCard.Visibility == Visibility.Visible)
                return;
            var text = _pendingTranscriptText ?? _captions.DisplayText;
            var translationOnly = !_hasDeferredRecognitionUpdate;
            _pendingTranscriptText = null;
            _pendingTranscriptRender = false;
            _hasDeferredRecognitionUpdate = false;
            if (RenderTranscript(text, translationOnly) && !translationOnly) _dirty = true;
        });
    }

    private async Task LookupSelectedWordAsync()
    {
        _dictionaryLookupTimer.Stop();
        if (_closed || TranscriptBox.SelectionLength <= 0 || _selectionGestureActive) return;

        var revision = _dictionaryLookupRevision;
        var start = TranscriptBox.SelectionStart;
        var selection = TranscriptBox.SelectedText;
        var selectionLength = TranscriptBox.SelectionLength;
        if (EnglishDictionary.NormalizeSelection(selection) is not { } word) return;

        var gloss = await Task.Run(() => _dictionary.Lookup(word));
        if (_closed || revision != _dictionaryLookupRevision || gloss is null
            || TranscriptBox.SelectionStart != start || TranscriptBox.SelectionLength != selectionLength
            || TranscriptBox.SelectedText != selection)
            return;

        ShowDictionaryPopup(word, gloss, start, selection.Length);
    }

    private void ShowDictionaryPopup(string word, string gloss, int selectionStart, int selectionLength)
    {
        if (DictionaryPopup.RenderSize.Width <= 0 || DictionaryPopup.RenderSize.Height <= 0) return;
        var first = TranscriptBox.GetRectFromCharacterIndex(selectionStart, trailingEdge: false);
        var last = TranscriptBox.GetRectFromCharacterIndex(selectionStart + selectionLength - 1, trailingEdge: true);
        if (first.IsEmpty || last.IsEmpty || !double.IsFinite(first.Left) || !double.IsFinite(last.Bottom)) return;

        DictionaryWord.Text = word;
        DictionaryGloss.Text = gloss;
        DictionaryPopupCard.Visibility = Visibility.Visible;
        DictionaryPopupCard.Measure(new Size(340, double.PositiveInfinity));
        var cardSize = DictionaryPopupCard.DesiredSize;
        var anchor = TranscriptBox.TranslatePoint(new Point(first.Left, last.Bottom + 6), DictionaryPopup);
        var x = Math.Clamp(anchor.X, 4, Math.Max(4, DictionaryPopup.RenderSize.Width - cardSize.Width - 4));
        var y = anchor.Y + cardSize.Height <= DictionaryPopup.RenderSize.Height - 4
            ? anchor.Y
            : Math.Max(4, anchor.Y - cardSize.Height - first.Height - 12);
        Canvas.SetLeft(DictionaryPopupCard, x);
        Canvas.SetTop(DictionaryPopupCard, y);
        // Looking up a word freezes the reader's position while captions keep
        // accumulating. The user can explicitly resume follow-latest afterward.
        _restoreFollowingAfterSelection |= _following;
        _following = false;
        _unreadUpdates = 0;
        UpdateFollowStatus();
    }

    private void HideDictionaryPopup() => DictionaryPopupCard.Visibility = Visibility.Collapsed;
    private void UpdateFollowStatus()
    {
        if (FollowStatus is null) return;
        FollowStatus.Text = !_captions.Recording ? "记录已暂停，仍可滚动回看" : _following ? "跟随最新字幕" : _unreadUpdates > 0 ? "正在回看 · 有新字幕" : "正在回看，新的字幕继续记录";
        LatestButton.Content = "回到最新";
    }
    private void LatestClick(object sender, RoutedEventArgs e)
    {
        ReturnToLatest(clearSelection: true);
    }

    private void ReturnToLatest(bool clearSelection)
    {
        _restoreFollowingAfterSelection = false;
        InvalidateDictionaryLookup();
        if (clearSelection) TranscriptBox.Select(TranscriptBox.Text.Length, 0);
        _following = true;
        _unreadUpdates = 0;
        if (_pendingTranscriptRender)
        {
            var text = _pendingTranscriptText ?? _captions.DisplayText;
            var translationOnly = !_hasDeferredRecognitionUpdate;
            _pendingTranscriptText = null;
            _pendingTranscriptRender = false;
            _hasDeferredRecognitionUpdate = false;
            if (RenderTranscript(text, translationOnly) && !translationOnly) _dirty = true;
        }
        TranscriptBox.ScrollToEnd();
        UpdateFollowStatus();
    }
    private void PauseClick(object sender, RoutedEventArgs e)
    {
        if (_captions.Recording)
        {
            DiscardUnfinishedTranslation();
            _captions.Pause();
            _reader.Pause();
            PauseButton.Content = "继续记录";
            Notice.Text = "已暂停保存新字幕，已有记录仍可滚动查看。";
        }
        else
        {
            _captions.Resume();
            _reader.Resume();
            PauseButton.Content = "暂停记录";
            Notice.Text = "已恢复，暂停期间的内容不会补录。";
        }
        RenderText();
        UpdateRecordingStatus();
        UpdateFollowStatus();
    }
    private void FontChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TranscriptBox is null || FontPicker.SelectedItem is not ComboBoxItem item) return;
        TranscriptBox.FontSize = double.Parse(item.Content.ToString()!);
        if (_following) Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => TranscriptBox.ScrollToEnd());
    }
    private void TopmostChanged(object sender, RoutedEventArgs e) => Topmost = (sender as CheckBox)?.IsChecked == true;
    private void CopyClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(TranscriptBox.Text)) { Notice.Text = "还没有可复制的字幕。"; return; }
        try { Clipboard.SetText(TranscriptBox.Text); Notice.Text = "已复制全部字幕。"; }
        catch (System.Runtime.InteropServices.COMException) { Notice.Text = "剪贴板正被占用，请重试。"; }
    }
    private async void ExportClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(TranscriptBox.Text)) { Notice.Text = "还没有可导出的字幕。"; return; }
        var dialog = new SaveFileDialog { FileName = $"字幕记录-{DateTime.Now:yyyyMMdd-HHmm}.txt", Filter = "文本文件 (*.txt)|*.txt", DefaultExt = ".txt", AddExtension = true };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var snapshot = TranscriptBox.Text;
            await File.WriteAllTextAsync(dialog.FileName, snapshot, new UTF8Encoding(true));
            _lastExportedTranscript = snapshot;
            Notice.Text = "字幕已导出。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Notice.Text = "无法写入所选文件，请选择其他位置。"; }
    }
    private Task ExportTranscriptAsync(string path) => File.WriteAllTextAsync(path, TranscriptBox.Text, new UTF8Encoding(true));
    private void ReconnectClick(object sender, RoutedEventArgs e)
    {
        DiscardUnfinishedTranslation();
        _captions.SourceClosed();
        RenderText();
        _lastSourceState = SourceStatus.Text = "正在重新连接本机识别引擎…";
        _reader.Restart();
        UpdateRecordingStatus();
    }
    private void OpenHistoryClick(object sender, RoutedEventArgs e)
    {
        try { Directory.CreateDirectory(_historyDirectory); Process.Start(new ProcessStartInfo(_historyDirectory) { UseShellExecute = true }); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception) { Notice.Text = "无法打开目录：" + _historyDirectory; }
    }
    private Task SaveAsync()
    {
        if (!_saveTask.IsCompleted) return _saveTask;
        if (!_dirty) return Task.CompletedTask;
        var text = _captions.Text;
        if (string.IsNullOrWhiteSpace(text)) return Task.CompletedTask;
        _dirty = false;
        return _saveTask = SaveSnapshotAsync(text);
    }
    private async Task SaveSnapshotAsync(string text)
    {
        try
        {
            await Task.Run(async () =>
            {
                Directory.CreateDirectory(_historyDirectory);
                await File.WriteAllTextAsync(_sessionPath + ".tmp", text, new UTF8Encoding(true));
                File.Move(_sessionPath + ".tmp", _sessionPath, true);
            });
            SaveStatus.Text = $"已自动保存 {DateTime.Now:HH:mm:ss} · 仅本机";
            SaveStatus.ToolTip = _sessionPath;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _dirty = true;
            SaveStatus.Text = "自动保存失败，请使用“导出文本”保留记录。";
            SaveStatus.ToolTip = ex.Message;
        }
    }
    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_closeAfterSave) return;
        e.Cancel = true;
        if (_closed) return;
        _closed = true;
        _dictionaryLookupTimer.Stop();
        HideDictionaryPopup();
        StopTranslation();
        _saveTimer.Stop();
        IsEnabled = false;
        _captions.Pause();
        Notice.Text = "正在保存并关闭…";
        // Begin stopping audio now; window closure waits only for durable text.
        _ = _reader.PauseAsync();
        var save = SaveBeforeCloseAsync();
        string? saveProblem = null;
        try
        {
            // File systems and security software can stall writes indefinitely.
            // Do not leave a disabled window with no way to save or close it.
            await save.WaitAsync(TimeSpan.FromSeconds(3));
            if (_dirty && !string.IsNullOrWhiteSpace(_captions.Text))
                saveProblem = "自动保存失败";
        }
        catch (TimeoutException)
        {
            saveProblem = "自动保存没有及时完成";
            _ = save.ContinueWith(t => Trace.TraceError(t.Exception?.ToString()),
                TaskContinuationOptions.OnlyOnFaulted);
        }
        catch (Exception ex)
        {
            saveProblem = "自动保存发生错误：" + ex.Message;
        }
        if (saveProblem is not null)
        {
            if (!string.IsNullOrWhiteSpace(_captions.Text) && _lastExportedTranscript == _captions.Text)
            {
                _closeAfterSave = true;
                _ = Dispatcher.BeginInvoke(new Action(Close));
                return;
            }
            _closed = false;
            IsEnabled = true;
            if (_compactMode) SetCompactMode(false);
            PauseButton.Content = "继续记录";
            _lastSourceState = SourceStatus.Text = "已暂停，记录尚未保存";
            UpdateRecordingStatus();
            UpdateFollowStatus();
            _saveTimer.Start();
            Notice.Text = saveProblem + "。可导出字幕后重试关闭。";
            var confirm = _confirmCloseWithoutSaving ?? ConfirmCloseWithoutSaving;
            if (!confirm(saveProblem)) return;
            _closed = true;
            IsEnabled = false;
            _saveTimer.Stop();
        }
        _closeAfterSave = true;
        // Empty/already-saved sessions may not yield at either await above.
        // Close on the next dispatcher turn, outside the current Closing event.
        _ = Dispatcher.BeginInvoke(new Action(Close));
    }
    private async Task SaveBeforeCloseAsync()
    {
        await _saveTask;
        await SaveAsync();
    }
    private bool ConfirmCloseWithoutSaving(string problem) => MessageBox.Show(this,
        problem + "。尚有字幕可能没有自动保存。\n\n" +
        "选择“否”返回窗口，可复制或导出字幕后重试；选择“是”立即关闭，未保存的字幕可能丢失。",
        "字幕尚未保存", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        ((App)Application.Current).FinishShutdown(_reader.DisposeAsync().AsTask());
    }
    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            var wasOpen = DictionaryPopupCard.Visibility == Visibility.Visible;
            InvalidateDictionaryLookup();
            if (wasOpen) { e.Handled = true; return; }
        }
        if (e.Key == Key.End && Keyboard.Modifiers == ModifierKeys.Control)
        {
            LatestClick(sender, e); e.Handled = true;
        }
    }
}
