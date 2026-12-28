using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using LiveCaptionsHistory;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var app = new App();
        app.InitializeComponent();
        var mode = args.FirstOrDefault() ?? "empty";
        app.Startup += (_, _) => app.Dispatcher.BeginInvoke(new Action(() =>
        {
            if (mode.StartsWith("flicker")) FlickerProbe.Start(app, (MainWindow)app.MainWindow, mode == "flicker-observe");
            else if (mode == "compact") CompactProbe.Start(app, (MainWindow)app.MainWindow);
            else if (mode == "translation") TranslationProbe.Start(app, (MainWindow)app.MainWindow);
            else if (mode == "dictionary") DictionaryProbe.Start(app, (MainWindow)app.MainWindow);
            else new ShutdownProbe(mode).Start(app, (MainWindow)app.MainWindow);
        }));
        return app.Run();
    }
}

// Exercise the production WPF Closing/Closed/save code in an owned test window;
// this does not send input to or inspect any other application's windows.
internal sealed class ShutdownProbe(string mode)
{
    public void Start(App app, MainWindow window)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        const string transcript = "关闭流程测试文本";
        var exportMode = mode is "save-exported" or "save-export-deleted" or "save-export-overwritten";
        var stalled = mode is "pending-cancel" or "pending-confirm";
        var allowUnsavedClose = mode is "pending-confirm" or "save-failure-confirm";
        var failSave = exportMode || mode is "save-failure" or "save-failure-confirm";
        var testDirectory = Path.Combine(Path.GetTempPath(), "CaptionSaveProbe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(testDirectory);
        var session = Path.Combine(testDirectory, "session.txt");
        var export = Path.Combine(testDirectory, "export.txt");
        typeof(MainWindow).GetField("_historyDirectory", flags)!.SetValue(window, testDirectory);
        typeof(MainWindow).GetField("_sessionPath", flags)!.SetValue(window, session);

        window.Title = "关闭流程测试";
        var watch = new Stopwatch();
        var start = Stopwatch.StartNew();
        FileStream? lockedFile = null;
        var confirmCount = 0;
        typeof(MainWindow).GetField("_confirmCloseWithoutSaving", flags)!.SetValue(window,
            (Func<string, bool>)(_ => { confirmCount++; return allowUnsavedClose; }));
        window.Closed += (_, _) =>
        {
            Console.WriteLine($"WINDOW_CLOSED mode={mode} elapsed={watch.ElapsedMilliseconds} ms");
            if (mode is not ("empty" or "save-exported") && !allowUnsavedClose)
            {
                if (File.ReadAllText(session) != transcript) throw new Exception("Final text was not saved");
                Console.WriteLine("PASS final snapshot saved");
            }
            if (allowUnsavedClose)
            {
                if (confirmCount != 1) throw new Exception("Closed without confirming possible data loss");
                Console.WriteLine("PASS confirmed close does not wait for a stalled save");
            }
            if (mode == "save-exported")
            {
                if (confirmCount != 1 || File.ReadAllText(export) != transcript)
                    throw new Exception("Exported transcript did not allow safe close");
                Console.WriteLine("PASS successful export permits closing after persistent autosave failure");
            }
            if (exportMode && mode != "save-exported" && confirmCount != 2)
                throw new Exception("Closing with a stale export did not show a warning");
        };
        app.Exit += (_, _) =>
        {
            lockedFile?.Dispose();
            Directory.Delete(testDirectory, recursive: true);
            Console.WriteLine($"APP_EXIT elapsed_since_close={watch.ElapsedMilliseconds} ms total={start.ElapsedMilliseconds} ms");
        };
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(mode == "settled" ? 5000 : 300) };
        timer.Tick += async (_, _) =>
        {
            timer.Stop();
            if (mode != "empty")
            {
                var captions = (CaptionAccumulator)typeof(MainWindow).GetField("_captions", flags)!.GetValue(window)!;
                captions.ObserveRecognition(transcript, false);
                typeof(MainWindow).GetMethod("RenderText", flags)!.Invoke(window, null);
            }
            TaskCompletionSource? blockedSave = null;
            if (stalled)
            {
                blockedSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                typeof(MainWindow).GetField("_saveTask", flags)!.SetValue(window, blockedSave.Task);
            }
            if (failSave)
                lockedFile = new FileStream(session + ".tmp", FileMode.Create, FileAccess.ReadWrite, FileShare.None);
            watch.Start();
            window.Close();
            Console.WriteLine($"CLOSE_CALL_RETURNED {watch.ElapsedMilliseconds} ms");
            if (mode == "pending-cancel")
            {
                await AwaitWarningAsync(1);
                Console.WriteLine("PASS pending save times out and cancellation keeps the window usable");
                blockedSave!.SetResult();
                window.Close();
            }
            else if (mode == "save-failure")
            {
                await AwaitWarningAsync(1);
                Console.WriteLine("PASS save failure retained window");
                lockedFile!.Dispose();
                watch.Restart();
                window.Close();
            }
            else if (exportMode)
            {
                await AwaitWarningAsync(1);
                await (Task)typeof(MainWindow).GetMethod("ExportTranscriptAsync", flags)!.Invoke(window, [export])!;
                if (mode == "save-export-deleted") File.Delete(export);
                if (mode == "save-export-overwritten") await File.WriteAllTextAsync(export, transcript[..^1] + "字");
                window.Close();
                if (mode == "save-exported") return;
                await AwaitWarningAsync(2);
                Console.WriteLine("PASS stale export does not bypass the unsaved-data warning");
                lockedFile!.Dispose();
                window.Close();
            }
        };
        timer.Start();

        async Task AwaitWarningAsync(int expectedCount)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            while (confirmCount < expectedCount) await Task.Delay(10, timeout.Token);
            if (!window.IsVisible || !window.IsEnabled) throw new Exception("Save warning did not preserve a usable window");
        }
    }
}
