using System.Reflection;
using System.Windows;
using System.Windows.Controls;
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
            var word = Field<TextBlock>(window, "DictionaryWord");
            var gloss = Field<TextBlock>(window, "DictionaryGloss");
            transcript.Text = string.Join("\n", Enumerable.Repeat("A week and a missingwordxyz.", 45));
            transcript.ScrollToEnd();
            await IdleAsync();
            var selectedIndex = transcript.Text.LastIndexOf("week", StringComparison.Ordinal);
            typeof(MainWindow).GetField("_following", Private)!.SetValue(window, true);
            transcript.Select(selectedIndex, 4);
            Invoke(window, "TranscriptSelectionKeyUp", transcript, new System.Windows.Input.KeyEventArgs(
                System.Windows.Input.Keyboard.PrimaryDevice, PresentationSource.FromVisual(window), 0, System.Windows.Input.Key.A));
            await Task.Delay(800);
            await IdleAsync();
            Check(card.Visibility == Visibility.Visible && word.Text == "week" && gloss.Text.Contains("周"),
                "selecting an English word shows its Chinese dictionary entry");
            Check(transcript.SelectedText == "week", "lookup preserves the user's selection");
            Check(!(bool)typeof(MainWindow).GetField("_following", Private)!.GetValue(window)!,
                "showing a dictionary popup disables automatic follow scrolling");

            var original = transcript.Text;
            var rendering = typeof(MainWindow).GetMethod("RenderTranscript", Private)!;
            transcript.Select(transcript.Text.Length, 0);
            await IdleAsync();
            typeof(MainWindow).GetField("_selectionGestureActive", Private)!.SetValue(window, true);
            rendering.Invoke(window, [original + "\nDuring drag", false]);
            Check(transcript.Text == original, "recognition rendering is deferred while a mouse selection is in progress");
            transcript.Select(selectedIndex, 4);
            typeof(MainWindow).GetField("_selectionGestureActive", Private)!.SetValue(window, false);
            Invoke(window, "TranscriptSelectionKeyUp", transcript, new System.Windows.Input.KeyEventArgs(
                System.Windows.Input.Keyboard.PrimaryDevice, PresentationSource.FromVisual(window), 0, System.Windows.Input.Key.A));
            await Task.Delay(800);
            await IdleAsync();
            Check(card.Visibility == Visibility.Visible && transcript.SelectedText == "week",
                "a word selected during recognition keeps its popup");
            var before = transcript.VerticalOffset;
            for (var index = 0; index < 6; index++)
            {
                rendering.Invoke(window, [original + string.Concat(Enumerable.Repeat("\nNew caption line.", index + 1)), false]);
                await Task.Delay(60);
            }
            await IdleAsync();
            Check(card.Visibility == Visibility.Visible && transcript.SelectedText == "week",
                "streaming appends do not dismiss an unchanged word selection");
            Check(!(bool)typeof(MainWindow).GetField("_following", Private)!.GetValue(window)!,
                "new captions do not restore automatic follow while the popup is shown");
            Check(Math.Abs(transcript.VerticalOffset - before) < 1,
                "new caption lines leave the selected word at the same scroll offset");
            rendering.Invoke(window, [original[..selectedIndex] + "weak" + original[(selectedIndex + 4)..], false]);
            Check(card.Visibility == Visibility.Visible && transcript.SelectedText == "week",
                "revising a selected word preserves its selection and popup");
            Check(transcript.Text.StartsWith(original, StringComparison.Ordinal) && transcript.Text.EndsWith("New caption line.", StringComparison.Ordinal),
                "safe appends remain visible while a revision to the selected word is deferred");
            transcript.Select(transcript.Text.Length, 0);
            await IdleAsync();
            Check(transcript.Text == original[..selectedIndex] + "weak" + original[(selectedIndex + 4)..]
                && transcript.SelectionLength == 0 && card.Visibility == Visibility.Collapsed,
                "deferred recognition revision renders after the selection ends");
            Check(!(bool)typeof(MainWindow).GetField("_pendingTranscriptRender", Private)!.GetValue(window)!,
                "deferred recognition is flushed exactly once");
            rendering.Invoke(window, [original, false]);
            await IdleAsync();
            transcript.Select(selectedIndex, 4);
            await Task.Delay(800);
            await IdleAsync();
            Check(card.Visibility == Visibility.Visible, "lookup can be reopened after a revision");
            Invoke(window, "LatestClick", window, new RoutedEventArgs());
            Check((bool)typeof(MainWindow).GetField("_following", Private)!.GetValue(window)!
                && card.Visibility == Visibility.Collapsed, "returning to latest explicitly resumes follow and closes popup");

            typeof(MainWindow).GetField("_following", Private)!.SetValue(window, true);
            ShowPopup(window, card, word, gloss, transcript, selectedIndex);
            transcript.Select(transcript.Text.Length, 0);
            Invoke(window, "TranscriptSelectionKeyUp", transcript, new System.Windows.Input.KeyEventArgs(
                System.Windows.Input.Keyboard.PrimaryDevice, PresentationSource.FromVisual(window), 0, System.Windows.Input.Key.A));
            Check((bool)typeof(MainWindow).GetField("_following", Private)!.GetValue(window)!,
                "canceling a selection restores follow when it was active before lookup");

            typeof(MainWindow).GetField("_following", Private)!.SetValue(window, false);
            ShowPopup(window, card, word, gloss, transcript, selectedIndex);
            typeof(MainWindow).GetMethod("TranscriptWheel", Private)!.Invoke(window,
                [transcript, new System.Windows.Input.MouseWheelEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, -120)]);
            Check(!(bool)typeof(MainWindow).GetField("_following", Private)!.GetValue(window)!,
                "popup does not re-enable follow when reviewing history");
            transcript.Select(transcript.Text.Length, 0);
            Invoke(window, "TranscriptSelectionKeyUp", transcript, new System.Windows.Input.KeyEventArgs(
                System.Windows.Input.Keyboard.PrimaryDevice, PresentationSource.FromVisual(window), 0, System.Windows.Input.Key.A));
            Check(!(bool)typeof(MainWindow).GetField("_following", Private)!.GetValue(window)!,
                "ending a selection while reviewing history does not force follow-latest");
            Invoke(window, "LatestClick", window, new RoutedEventArgs());

            transcript.Select(selectedIndex, 8);
            await Task.Delay(400);
            Check(card.Visibility == Visibility.Collapsed, "a multi-word selection closes the popup");

            MainWindow.ToggleCompactCommand.Execute(null, window);
            await IdleAsync();
            transcript.Select(selectedIndex, 4);
            Invoke(window, "TranscriptSelectionKeyUp", transcript, new System.Windows.Input.KeyEventArgs(
                System.Windows.Input.Keyboard.PrimaryDevice, PresentationSource.FromVisual(window), 0, System.Windows.Input.Key.A));
            await Task.Delay(800);
            await IdleAsync();
            Check(card.Visibility == Visibility.Visible && gloss.Text.Contains("周"), "lookup also works in compact mode");
            transcript.Select(transcript.Text.LastIndexOf("missingwordxyz", StringComparison.Ordinal), 14);
            await Task.Delay(400);
            Check(card.Visibility == Visibility.Collapsed, "unknown words do not retain the previous entry");
            Console.WriteLine("Dictionary UI checks passed.");
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            Environment.ExitCode = 1;
        }
        finally
        {
            window.Close();
        }
    }

    private static void ShowPopup(MainWindow window, Border card, TextBlock word, TextBlock gloss, TextBox transcript, int start)
    {
        transcript.Select(start, 4);
        Invoke(window, "TranscriptSelectionKeyUp", transcript, new System.Windows.Input.KeyEventArgs(
            System.Windows.Input.Keyboard.PrimaryDevice, PresentationSource.FromVisual(window), 0, System.Windows.Input.Key.A));
        Application.Current.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        Invoke(window, "InvalidateDictionaryLookup");
        var method = typeof(MainWindow).GetMethod("ShowDictionaryPopup", Private)!;
        method.Invoke(window, ["week", "n. 星期, 周", start, 4]);
        if (card.Visibility != Visibility.Visible || word.Text != "week" || !gloss.Text.Contains("周"))
            throw new Exception("Could not create dictionary popup for the follow-cancel test");
    }

    private static Task IdleAsync() => Application.Current.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle).Task;
    private static void Check(bool condition, string description)
    {
        if (!condition) throw new Exception(description);
        Console.WriteLine("PASS " + description);
    }
}
