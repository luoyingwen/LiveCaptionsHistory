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
    private string? _lastExportPath;
    private bool _closed;
    private bool _closeAfterSave;
    private Func<string, bool>? _confirmCloseWithoutSaving = null; // Injectable by the shutdown diagnostic.
    private bool _changingLanguage;
    private int _unreadUpdates;
    private int _dictionaryLookupRevision;
    private bool _selectionGestureActive;
    private bool _protectTranscriptSelection;
    private bool _restoreFollowingAfterSelection;
    private string? _pendingTranscriptText;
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
        Deactivated += (_, _) => EndTranscriptSelection();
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
        var old = TranscriptBox.Text;
        _pendingTranscriptText = null;
        if (text == old) return false;
        if (!translationOnly && !_following)
        {
            _unreadUpdates++;
            UpdateFollowStatus();
        }
        if (_selectionGestureActive)
        {
            _pendingTranscriptText = text;
            return true;
        }

        var selectionStart = TranscriptBox.SelectionStart;
        var selectionLength = TranscriptBox.SelectionLength;
        var append = text.StartsWith(old, StringComparison.Ordinal);
        int? mappedSelection = null;
        if (!append && selectionLength > 0)
        {
            var selectionEnd = selectionStart + selectionLength;
            var prefix = CaptionAccumulator.CommonPrefix(old, text);
            var suffix = CommonSuffix(old, text, prefix);
            if (selectionEnd <= prefix)
                mappedSelection = selectionStart;
            else if (selectionStart >= old.Length - suffix)
                mappedSelection = selectionStart + (text.Length - old.Length);
            else if (_protectTranscriptSelection)
            {
                _pendingTranscriptText = text;
                if (PreserveSelectedLines(old, text, selectionStart, selectionEnd) is not { } projection) return true;
                (text, mappedSelection) = projection;
            }
        }
        if (text != old) ApplyTranscript(old, text, append, mappedSelection);
        return true;
    }

    private static (string Text, int SelectionStart)? PreserveSelectedLines(
        string old, string text, int selectionStart, int selectionEnd)
    {
        // Captions have one line per utterance. Keep the selected lines at
        // their existing ordinals, but render incoming lines on either side.
        var lineStart = selectionStart == 0 ? 0 : old.LastIndexOf('\n', selectionStart - 1) + 1;
        var lineEnd = EndOfCaptionLine(old, selectionEnd);
        var nextLineStart = 0;
        for (var i = 0; i < lineStart; i++)
        {
            if (old[i] != '\n') continue;
            nextLineStart = text.IndexOf('\n', nextLineStart) + 1;
            if (nextLineStart == 0) return null;
        }
        var nextLineEnd = EndOfCaptionLine(text, nextLineStart);
        for (var i = lineStart; i < lineEnd; i++)
        {
            if (old[i] != '\n') continue;
            if (nextLineEnd == text.Length) return null;
            nextLineEnd = EndOfCaptionLine(text, nextLineEnd + 1);
        }
        return (string.Concat(text.AsSpan(0, nextLineStart), old.AsSpan(lineStart, lineEnd - lineStart),
            text.AsSpan(nextLineEnd)), nextLineStart + (selectionStart - lineStart));
    }

    private static int EndOfCaptionLine(string text, int start)
    {
        var end = text.IndexOf('\n', start);
        return end < 0 ? text.Length : end;
    }

    private void ApplyTranscript(string old, string text, bool append, int? mappedSelection)
    {
        var selectionStart = TranscriptBox.SelectionStart;
        var selectionLength = TranscriptBox.SelectionLength;
        var offset = TranscriptBox.VerticalOffset;
        _preservedTextOffset = offset;
        _changingText = true;
        _applyingTranscriptEdit = true;
        TranscriptBox.BeginChange();
        try
        {
            if (append)
            {
                // Append without moving the editing selection/caret. Selecting
                // the suffix first makes a focused TextBox scroll to its caret.
                TranscriptBox.AppendText(text[old.Length..]);
            }
            else if (mappedSelection is { } start)
            {
                // Edit the suffix first so that the original selected range
                // stays at the same indices until the prefix is applied.
                var oldEnd = selectionStart + selectionLength;
                var newEnd = start + selectionLength;
                ReplaceTranscriptRange(oldEnd, old.AsSpan(oldEnd), text.AsSpan(newEnd));
                ReplaceTranscriptRange(0, old.AsSpan(0, selectionStart), text.AsSpan(0, start));
                TranscriptBox.Select(start, selectionLength);
            }
            else
            {
                ReplaceTranscriptRange(0, old, text);
                TranscriptBox.Select(Math.Min(selectionStart, text.Length), 0);
            }
        }
        finally { TranscriptBox.EndChange(); _applyingTranscriptEdit = false; }
        UpdateEmptyState();
        CountLabel.Text = $"{text.Length:N0} 字";
        // Wait for final line layout. Caret-induced scrolls are suppressed before
        // painting, and we move only if wrapping changed the bottom position.
        Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () =>
        {
            if (_closed) return;
            var target = _following ? Math.Max(0, TranscriptBox.ExtentHeight - TranscriptBox.ViewportHeight) : offset;
            if (Math.Abs(TranscriptBox.VerticalOffset - target) > 0.5)
                TranscriptBox.ScrollToVerticalOffset(target);
            _changingText = false;
            if (DictionaryPopupCard.Visibility == Visibility.Visible) PositionDictionaryPopup();
            UpdateFollowStatus();
        });
    }

    private void ReplaceTranscriptRange(int start, ReadOnlySpan<char> old, ReadOnlySpan<char> text)
    {
        var prefix = CaptionAccumulator.CommonPrefix(old, text);
        if (prefix == old.Length && prefix == text.Length) return;
        var suffix = CommonSuffix(old, text, prefix);
        TranscriptBox.Select(start + prefix, old.Length - prefix - suffix);
        TranscriptBox.SelectedText = text[prefix..(text.Length - suffix)].ToString();
    }

    private static int CommonSuffix(ReadOnlySpan<char> old, ReadOnlySpan<char> text, int prefix)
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
        if (_changingText || e.ExtentHeightChange != 0 || e.ViewportHeightChange != 0 || e.VerticalChange == 0) return;
        var atBottom = e.VerticalOffset >= e.ExtentHeight - e.ViewportHeight - 8;
        // A follow-to-bottom command can deliver its scroll event after layout
        // suppression ends. It is not a request to dismiss a pending lookup.
        if (!_selectionGestureActive && !(_following && atBottom)) EndTranscriptSelection(restoreFollowing: false);
        _following = atBottom;
        if (_following) _unreadUpdates = 0;
        UpdateFollowStatus();
    }
    private void TranscriptFocusLost(object sender, RoutedEventArgs e) => EndTranscriptSelection();
    private void EndTranscriptSelection(bool restoreFollowing = true)
    {
        InvalidateDictionaryLookup();
        _selectionGestureActive = false;
        _protectTranscriptSelection = false;
        var resume = restoreFollowing && _restoreFollowingAfterSelection;
        _restoreFollowingAfterSelection = false;
        if (_closed) return;
        if (resume) ReturnToLatest(clearSelection: false);
        else SchedulePendingTranscriptRender();
    }
    private void TranscriptWheel(object sender, MouseWheelEventArgs e)
    {
        EndTranscriptSelection(restoreFollowing: false);
        if (e.Delta > 0) { _following = false; UpdateFollowStatus(); }
    }

    private void TranscriptSelectionStarted(object sender, MouseButtonEventArgs e)
    {
        for (var element = e.OriginalSource as Visual; element is not null && element != TranscriptBox;
            element = VisualTreeHelper.GetParent(element) as Visual)
        {
            if (element is not ScrollBar) continue;
            EndTranscriptSelection(restoreFollowing: false);
            return;
        }
        _selectionGestureActive = true;
        InvalidateDictionaryLookup();
    }

    private void TranscriptSelectionFinished(object sender, MouseButtonEventArgs e)
    {
        if (!_selectionGestureActive) return;
        _selectionGestureActive = false;
        UpdateTranscriptSelection();
    }

    private void TranscriptSelectionChanged(object sender, RoutedEventArgs e)
    {
        if (TranscriptBox is null || DictionaryPopupCard is null) return; // XAML can fire during initialization.
        if (!_applyingTranscriptEdit && !_selectionGestureActive) UpdateTranscriptSelection();
    }

    private void UpdateTranscriptSelection()
    {
        if (TranscriptBox.SelectionLength == 0 || _closed)
        {
            EndTranscriptSelection();
            return;
        }
        _protectTranscriptSelection = true;
        InvalidateDictionaryLookup();
        _dictionaryLookupTimer.Start();
        SchedulePendingTranscriptRender();
    }

    private void InvalidateDictionaryLookup()
    {
        _dictionaryLookupRevision++;
        _dictionaryLookupTimer.Stop();
        HideDictionaryPopup();
    }

    private void SchedulePendingTranscriptRender()
    {
        if (_pendingTranscriptFlushQueued || _pendingTranscriptText is null) return;
        _pendingTranscriptFlushQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () =>
        {
            _pendingTranscriptFlushQueued = false;
            if (!_closed && !_selectionGestureActive) FlushPendingTranscriptRender();
        });
    }

    private void FlushPendingTranscriptRender()
    {
        // Recognition marked the original snapshot dirty when it arrived.
        if (_pendingTranscriptText is { } text) RenderTranscript(text, translationOnly: true);
    }

    private async Task LookupSelectedWordAsync()
    {
        _dictionaryLookupTimer.Stop();
        if (_closed || !_protectTranscriptSelection || TranscriptBox.SelectionLength <= 0 || _selectionGestureActive) return;

        var revision = _dictionaryLookupRevision;
        var selection = TranscriptBox.SelectedText;
        if (EnglishDictionary.NormalizeSelection(selection) is not { } word) return;

        var gloss = await Task.Run(() => _dictionary.Lookup(word));
        if (_closed || revision != _dictionaryLookupRevision || gloss is null
            || TranscriptBox.SelectedText != selection)
            return;

        ShowDictionaryPopup(word, gloss);
    }

    private void ShowDictionaryPopup(string word, string gloss)
    {
        DictionaryWord.Text = word;
        DictionaryGloss.Text = gloss;
        DictionaryScroll.ScrollToTop();
        DictionaryPopupCard.Visibility = Visibility.Visible;
        PositionDictionaryPopup();
        if (DictionaryPopupCard.Visibility != Visibility.Visible) return;
        // Looking up a word freezes the reader's position while captions keep
        // accumulating. The user can explicitly resume follow-latest afterward.
        _restoreFollowingAfterSelection |= _following;
        _following = false;
        _unreadUpdates = 0;
        UpdateFollowStatus();
    }

    private const double DictionaryInset = 4;

    private void DictionaryViewportChanged(object sender, SizeChangedEventArgs e)
    {
        var width = Math.Max(0, e.NewSize.Width - 2 * DictionaryInset);
        var height = Math.Max(0, e.NewSize.Height - 2 * DictionaryInset);
        DictionaryPopupCard.MaxWidth = Math.Min(340, width);
        // Leave some transcript visible in compact mode even for a long gloss.
        DictionaryPopupCard.MaxHeight = Math.Min(height, Math.Max(64, height * 0.65));
        if (DictionaryPopupCard.Visibility == Visibility.Visible) PositionDictionaryPopup();
    }

    private void DictionaryCardSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (DictionaryPopupCard.Visibility == Visibility.Visible) PositionDictionaryPopup();
    }

    private void PositionDictionaryPopup()
    {
        const double inset = DictionaryInset;
        const double gap = 6;
        var width = DictionaryPopup.ActualWidth - 2 * inset;
        var height = DictionaryPopup.ActualHeight - 2 * inset;
        var start = TranscriptBox.SelectionStart;
        var length = TranscriptBox.SelectionLength;
        if (length == 0 || width <= 0 || height <= 0) { HideDictionaryPopup(); return; }
        var first = TranscriptBox.GetRectFromCharacterIndex(start, trailingEdge: false);
        var last = TranscriptBox.GetRectFromCharacterIndex(start + length - 1, trailingEdge: true);
        if (first.IsEmpty || last.IsEmpty) { HideDictionaryPopup(); return; }
        var top = TranscriptBox.TranslatePoint(first.TopLeft, DictionaryPopup);
        var bottom = TranscriptBox.TranslatePoint(last.BottomLeft, DictionaryPopup);
        if (!double.IsFinite(top.X) || !double.IsFinite(top.Y) || !double.IsFinite(bottom.Y)
            || bottom.Y < 0 || top.Y > DictionaryPopup.ActualHeight)
        {
            HideDictionaryPopup();
            return;
        }

        // WPF can reuse a previous DesiredSize until a layout pass measures
        // the new definition. Position against the card's arranged size.
        var cardWidth = Math.Min(width, DictionaryPopupCard.ActualWidth);
        var cardHeight = Math.Min(height, DictionaryPopupCard.ActualHeight);
        var above = top.Y - gap - inset;
        var below = DictionaryPopup.ActualHeight - inset - bottom.Y - gap;
        var placeBelow = cardHeight <= below || below >= above;
        var y = placeBelow ? bottom.Y + gap : top.Y - gap - cardHeight;
        Canvas.SetLeft(DictionaryPopupCard, Math.Clamp(top.X, inset, inset + (width - cardWidth)));
        Canvas.SetTop(DictionaryPopupCard, Math.Clamp(y, inset, inset + (height - cardHeight)));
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
        _selectionGestureActive = false;
        _protectTranscriptSelection = false;
        InvalidateDictionaryLookup();
        if (clearSelection) TranscriptBox.Select(TranscriptBox.Text.Length, 0);
        _following = true;
        _unreadUpdates = 0;
        FlushPendingTranscriptRender();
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
            await ExportTranscriptAsync(dialog.FileName);
            Notice.Text = "字幕已导出。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Notice.Text = "无法写入所选文件，请选择其他位置。"; }
    }
    private async Task ExportTranscriptAsync(string path)
    {
        await File.WriteAllTextAsync(path, TranscriptBox.Text, new UTF8Encoding(true));
        _lastExportPath = path;
    }

    private async Task<bool> IsCurrentTranscriptExportedAsync()
    {
        if (_lastExportPath is not { } path) return false;
        var snapshot = _captions.Text;
        if (string.IsNullOrWhiteSpace(snapshot)) return false;
        // The export may have been removed, changed, or placed on a drive
        // that is no longer reachable. An unverifiable copy isn't a safe fallback.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var token = timeout.Token;
        try
        {
            return await Task.Run(async () =>
            {
                try
                {
                    await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                        bufferSize: 4096, useAsync: true);
                    if (file.Length > (long)Encoding.UTF8.GetByteCount(snapshot) + 3) return false;
                    using var reader = new StreamReader(file);
                    return string.Equals(await reader.ReadToEndAsync(token), snapshot, StringComparison.Ordinal);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
            }, token).WaitAsync(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
    }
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
        EndTranscriptSelection();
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
            if (await IsCurrentTranscriptExportedAsync())
            {
                _closeAfterSave = true;
                _ = Dispatcher.BeginInvoke(new Action(Close));
                return;
            }
            _closed = false;
            IsEnabled = true;
            SchedulePendingTranscriptRender();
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
            EndTranscriptSelection();
            if (wasOpen) { e.Handled = true; return; }
        }
        if ((e.Key is Key.PageUp or Key.PageDown) && Keyboard.Modifiers == ModifierKeys.None
            && DictionaryPopupCard.Visibility == Visibility.Visible && DictionaryScroll.ScrollableHeight > 0)
        {
            if (e.Key == Key.PageDown) DictionaryScroll.PageDown();
            else DictionaryScroll.PageUp();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.End && Keyboard.Modifiers == ModifierKeys.Control)
        {
            LatestClick(sender, e); e.Handled = true;
        }
    }
}
