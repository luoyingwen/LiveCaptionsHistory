using SpeechBackendHost;

internal static class BackendInstallationTests
{
    public static void Run()
    {
        var root = Path.Combine(Path.GetTempPath(), "CaptionBackend-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            AddBackend("Unrelated.Package");
            try
            {
                BackendInstallation.FindBackend(root);
                throw new Exception("Found a backend outside the Windows caption packages");
            }
            catch (FileNotFoundException) { }

            var core = AddBackend("MicrosoftWindows.Client.Core_cw5n1h2txyewy");
            CheckPath(core, "finds the backend in Windows Client Core");
            File.Delete(core);

            var direct = AddBackend("MicrosoftWindows.60719895.Livtop_cw5n1h2txyewy");
            CheckPath(direct, "finds the backend in a root Livtop package");
            File.Delete(direct);

            var sideBySide = AddBackend(Path.Combine("SxS", "MicrosoftWindows.61869721.Livtop_cw5n1h2txyewy"));
            CheckPath(sideBySide, "finds the backend in a side-by-side Livtop package");

            if (BackendAbi.ForHash(new string('F', 64)) is not null)
                throw new Exception("Unknown backend digest selected an ABI");
            Console.WriteLine("PASS unknown backend digest does not select an ABI");
        }
        finally { Directory.Delete(root, recursive: true); }

        string AddBackend(string package)
        {
            var directory = Path.Combine(root, package);
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "LiveCaptionsBackendDll.dll");
            File.WriteAllBytes(path, new byte[] { 0 });
            return path;
        }

        void CheckPath(string expected, string description)
        {
            if (BackendInstallation.FindBackend(root) != expected) throw new Exception(description);
            Console.WriteLine("PASS " + description);
        }
    }
}
