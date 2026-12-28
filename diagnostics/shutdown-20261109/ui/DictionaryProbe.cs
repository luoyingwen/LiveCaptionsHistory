using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using LiveCaptionsHistory;

internal static class DictionaryProbe
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static T Field<T>(object target, string name) => (T)target.GetType().GetField(name, Private)!.GetValue(target)!;
    private static object? Invoke(MainWindow window, string name, params object[] args) =>
        typeof(MainWindow).GetMethod(name, Private)!.Invoke(window, args);

    public static async void Start(App app, MainWindow window)
    {
        try
        {
            var reader = Field<CaptionReader>(window, "_reader");
            await reader.PauseAsync();
            await IdleAsync();
            var transcript = Field<TextBox>(window, "TranscriptBox");
            var card = Field<Border>(window, "DictionaryPopupCard");
            var gloss = Field<TextBlock>(window, "DictionaryGloss");
            var popup = Field<Canvas>(window, "DictionaryPopup");
            var scroll = Field<ScrollViewer>(window, "DictionaryScroll");
            var original = string.Join("\n", Enumerable.Repeat("A week and a missingwordxyz.", 45));
            var selectedIndex = original.LastIndexOf("week", StringComparison.Ordinal);
            var source = PresentationSource.FromVisual(window);
            void Render(string text, bool translationOnly = false) => Invoke(window, "RenderTranscript", text, translationOnly);
            void Latest() => Invoke(window, "LatestClick", window, new RoutedEventArgs());
            void WheelUp() => Invoke(window, "TranscriptWheel", transcript, new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, 120));

            transcript.Text = original;
            transcript.ScrollToEnd();
            await IdleAsync();
            Latest();
            transcript.Select(selectedIndex, 4);
            var inserted = original.Insert(selectedIndex + 4, "-long");
            Render(inserted);
            Check(transcript.Text == inserted && transcript.SelectedText == "week",
                "insertion at the selection end does not expand the selected word");
            // Shift the word before the lookup timer fires. A text change that
            // preserves the selection must not invalidate the pending lookup.
            var shifted = "Earlier subtitle. " + inserted;
            Render(shifted, translationOnly: true);
            Check(transcript.Text == shifted && transcript.SelectionStart == selectedIndex + "Earlier subtitle. ".Length,
                "editing before the selection keeps the same word selected");
            await LookupDelayAsync();
            Check(card.Visibility == Visibility.Visible && gloss.Text.Contains("周")
                && VisibleTextBlocks(card).SequenceEqual(new[] { gloss }),
                "selecting an English word shows only its definition in the popup");
            Check(transcript.SelectedText == "week", "lookup preserves the user's selection");
            Check(!Field<bool>(window, "_following"), "showing a dictionary popup disables automatic follow scrolling");

            var escape = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Escape)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            transcript.RaiseEvent(escape);
            transcript.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Escape)
                { RoutedEvent = Keyboard.PreviewKeyUpEvent });
            await LookupDelayAsync();
            Check(escape.Handled && card.Visibility == Visibility.Collapsed && transcript.SelectedText == "week"
                && Field<bool>(window, "_following"), "Esc dismisses lookup without reopening it on key-up");

            Latest();
            Render(original);
            await IdleAsync();
            Invoke(window, "TranscriptSelectionStarted", transcript, new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left));
            Render(original + "\nDuring drag");
            Check(transcript.Text == original, "recognition rendering is deferred while a mouse selection is in progress");
            transcript.Select(selectedIndex, 4);
            Invoke(window, "TranscriptSelectionFinished", transcript, new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left));
            await LookupDelayAsync();
            Check(transcript.Text.EndsWith("During drag"), "releasing a drag flushes safe appends");
            Check(transcript.SelectedText == "week", "releasing a drag preserves the selected word");
            Check(card.Visibility == Visibility.Visible, "releasing a drag shows lookup");
            var before = transcript.VerticalOffset;
            Render(original + "\nDuring drag\nNew caption line.");
            await IdleAsync();
            Check(card.Visibility == Visibility.Visible && transcript.SelectedText == "week",
                "streaming appends do not dismiss an unchanged word selection");
            Check(!Field<bool>(window, "_following") && Math.Abs(transcript.VerticalOffset - before) < 1,
                "new caption lines leave the selected word at the same scroll offset");

            var revised = original[..selectedIndex] + "weak" + original[(selectedIndex + 4)..] + "\nDuring drag\nNew caption line.";
            Render(revised);
            var translated = "已翻译的早期字幕。" + revised[revised.IndexOf('\n')..];
            var latest = translated + "\nA line after the revision.";
            Render(latest);
            await IdleAsync();
            Check(card.Visibility == Visibility.Visible && transcript.SelectedText == "week"
                && transcript.Text.StartsWith("已翻译的早期字幕。") && transcript.Text.EndsWith("A line after the revision."),
                "an overlapping correction preserves lookup without blocking other translations or later captions");

            WheelUp();
            transcript.ScrollToVerticalOffset(120);
            await IdleAsync();
            Check(transcript.Text == latest && card.Visibility == Visibility.Collapsed
                && Field<string?>(window, "_pendingTranscriptText") is null,
                "scrolling dismisses lookup and flushes every deferred update");

            Latest();
            Render(original);
            await IdleAsync();
            transcript.Select(selectedIndex, 4);
            await LookupDelayAsync();
            Check(card.Visibility == Visibility.Visible, "a new selection can start a fresh lookup");
            WheelUp();
            transcript.ScrollToVerticalOffset(120);
            await IdleAsync();
            var reviewedOffset = transcript.VerticalOffset;
            Check(transcript.SelectedText == "week" && card.Visibility == Visibility.Collapsed,
                "scrolling dismisses lookup without clearing an unchanged selection");
            transcript.Select(transcript.SelectionStart, 0);
            await IdleAsync();
            Check(!Field<bool>(window, "_following") && reviewedOffset > 0
                && Math.Abs(transcript.VerticalOffset - reviewedOffset) < 1,
                "clearing a selection after scrolling does not jump back to the bottom");

            Latest();
            Render(original);
            await IdleAsync();
            transcript.Select(selectedIndex, 8);
            await LookupDelayAsync();
            Check(card.Visibility == Visibility.Collapsed, "a multi-word selection closes the popup");

            Latest();
            MainWindow.ToggleCompactCommand.Execute(null, window);
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            await IdleAsync();
            transcript.Select(selectedIndex, 4);
            await LookupDelayAsync();
            Check(card.Visibility == Visibility.Visible && gloss.Text.Contains("周")
                && VisibleTextBlocks(card).SequenceEqual(new[] { gloss }), "compact mode also shows only the definition");
            Invoke(window, "ShowDictionaryPopup", string.Join('\n', Enumerable.Repeat("这是一行较长的释义。", 30)));
            await IdleAsync();
            var x = Canvas.GetLeft(card);
            var y = Canvas.GetTop(card);
            if (card.Visibility != Visibility.Visible || x < 0 || y < 0
                || x + card.ActualWidth > popup.ActualWidth || y + card.ActualHeight > popup.ActualHeight)
                throw new Exception($"Definition exceeds the compact viewport: {card.Visibility} at {x},{y}, "
                    + $"card={card.ActualWidth}×{card.ActualHeight}, viewport={popup.ActualWidth}×{popup.ActualHeight}");
            Check(scroll.ScrollableHeight > 0, "a long definition fits the smallest compact viewport and can scroll");
            var pageDown = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.PageDown)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            transcript.RaiseEvent(pageDown);
            await IdleAsync();
            Check(pageDown.Handled && scroll.VerticalOffset > 0 && card.Visibility == Visibility.Visible
                && transcript.SelectedText == "week",
                "Page Down scrolls the definition without moving the transcript selection");
            scroll.ScrollToEnd();
            await IdleAsync();
            Check(Math.Abs(scroll.VerticalOffset - scroll.ScrollableHeight) < 1, "the end of a long definition is reachable");
            transcript.Select(transcript.Text.LastIndexOf("missingwordxyz", StringComparison.Ordinal), 14);
            await LookupDelayAsync();
            Check(card.Visibility == Visibility.Collapsed, "unknown words do not retain the previous entry");
            Console.WriteLine("Dictionary UI checks passed.");
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            app.Shutdown(1);
            return;
        }
        window.Close();
    }

    private static IEnumerable<TextBlock> VisibleTextBlocks(DependencyObject root)
    {
        if (root is TextBlock { IsVisible: true } text) yield return text;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in VisibleTextBlocks(VisualTreeHelper.GetChild(root, i)))
                yield return child;
    }

    private static async Task LookupDelayAsync()
    {
        await Task.Delay(650);
        await IdleAsync();
    }

    private static Task IdleAsync() => Application.Current.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle).Task;
    private static void Check(bool condition, string description)
    {
        if (!condition) throw new Exception(description);
        Console.WriteLine("PASS " + description);
    }
}
