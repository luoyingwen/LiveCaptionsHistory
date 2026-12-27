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
        window.Title = "关闭流程测试";
        var watch = new Stopwatch();
        var start = Stopwatch.StartNew();
        string? session = null;
        FileStream? lockedFile = null;
        var confirmed = false;
        var confirmCount = 0;
        window.Closed += (_, _) =>
        {
            Console.WriteLine($"WINDOW_CLOSED mode={mode} elapsed={watch.ElapsedMilliseconds} ms");
            if (mode is not ("empty" or "pending-confirm" or "pending-cancel" or "save-failure-confirm" or "save-exported"))
            {
                if (session is null || !File.ReadAllText(session).Contains("关闭流程测试文本")) throw new Exception("Final text was not saved");
                Console.WriteLine("PASS final snapshot saved");
            }
            if (mode is "pending-confirm" or "save-failure-confirm")
            {
                if (!confirmed) throw new Exception("Closed without confirming possible data loss");
                Console.WriteLine("PASS confirmed close does not wait for a stalled save");
            }
            if (mode == "save-exported")
            {
                if (!confirmed || confirmCount != 1 || session is null
                    || !File.ReadAllText(Path.Combine(Path.GetDirectoryName(session)!, "export.txt")).Contains("关闭流程测试文本"))
                    throw new Exception("Exported transcript did not allow safe close");
                Console.WriteLine("PASS successful export permits closing after persistent autosave failure");
            }
        };
        app.Exit += (_, _) => Console.WriteLine($"APP_EXIT elapsed_since_close={watch.ElapsedMilliseconds} ms total={start.ElapsedMilliseconds} ms");
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(mode == "settled" ? 5000 : 300) };
        timer.Tick += async (_, _) =>
        {
            timer.Stop();
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            session = (string)typeof(MainWindow).GetField("_sessionPath", flags)!.GetValue(window)!;
            if (mode != "empty")
            {
                var captions = (CaptionAccumulator)typeof(MainWindow).GetField("_captions", flags)!.GetValue(window)!;
                captions.ObserveRecognition("关闭流程测试文本", false);
                typeof(MainWindow).GetMethod("RenderText", flags)!.Invoke(window, null);
            }
            TaskCompletionSource? blockedSave = null;
            if (mode is "pending-cancel" or "pending-confirm")
            {
                blockedSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                typeof(MainWindow).GetField("_saveTask", flags)!.SetValue(window, blockedSave.Task);
            }
            if (mode is "pending-cancel" or "pending-confirm" or "save-failure" or "save-failure-confirm" or "save-exported")
            {
                typeof(MainWindow).GetField("_confirmCloseWithoutSaving", flags)!.SetValue(window,
                    (Func<string, bool>)(_ => { confirmed = true; confirmCount++; return mode is "pending-confirm" or "save-failure-confirm"; }));
            }
            if (mode is "save-failure" or "save-failure-confirm" or "save-exported")
            {
                var testDirectory = Path.Combine(Path.GetTempPath(), "CaptionSaveProbe-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(testDirectory);
                session = Path.Combine(testDirectory, "session.txt");
                typeof(MainWindow).GetField("_historyDirectory", flags)!.SetValue(window, testDirectory);
                typeof(MainWindow).GetField("_sessionPath", flags)!.SetValue(window, session);
                lockedFile = new FileStream(session + ".tmp", FileMode.Create, FileAccess.ReadWrite, FileShare.None);
            }
            watch.Start();
            window.Close();
            Console.WriteLine($"CLOSE_CALL_RETURNED {watch.ElapsedMilliseconds} ms");
            if (mode == "pending-cancel")
            {
                await Task.Delay(3500);
                if (!confirmed || !window.IsVisible || !window.IsEnabled) throw new Exception("Timed-out save did not offer a safe return to the window");
                Console.WriteLine("PASS pending save times out and cancellation keeps the window usable");
                // This test does not write to the user's session directory; a
                // successful export of this exact snapshot is the durable fallback.
                typeof(MainWindow).GetField("_lastExportedTranscript", flags)!.SetValue(window,
                    ((CaptionAccumulator)typeof(MainWindow).GetField("_captions", flags)!.GetValue(window)!).Text);
                blockedSave!.SetResult();
                await Task.Delay(200);
                window.Close();
            }
            if (mode == "save-failure")
            {
                await Task.Delay(250);
                if (!window.IsVisible || !window.IsEnabled) throw new Exception("Save failure did not preserve usable window");
                Console.WriteLine("PASS save failure retained window");
                lockedFile!.Dispose();
                watch.Restart();
                window.Close();
            }
            else if (mode == "save-exported")
            {
                await Task.Delay(350);
                if (!confirmed || !window.IsVisible) throw new Exception("Expected the save-failure warning");
                var text = ((CaptionAccumulator)typeof(MainWindow).GetField("_captions", flags)!.GetValue(window)!).Text;
                var exportPath = Path.Combine(Path.GetDirectoryName(session)!, "export.txt");
                await File.WriteAllTextAsync(exportPath, text);
                typeof(MainWindow).GetField("_lastExportedTranscript", flags)!.SetValue(window, text);
                window.Close();
            }
        };
        timer.Start();
    }
}
