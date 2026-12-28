namespace SpeechBackendHost;

internal static class BackendInstallation
{
    private const string BackendFileName = "LiveCaptionsBackendDll.dll";
    private const string CorePackageName = "MicrosoftWindows.Client.Core_cw5n1h2txyewy";

    internal static string FindBackend(string systemApps)
    {
        return Candidates(systemApps)
            .OrderByDescending(path => Version.TryParse(
                System.Diagnostics.FileVersionInfo.GetVersionInfo(path).FileVersion, out var version) ? version : new Version())
            .FirstOrDefault() ?? throw new FileNotFoundException("未找到 Windows 本机字幕识别组件。");
    }

    private static IEnumerable<string> Candidates(string systemApps)
    {
        var coreBackend = Path.Combine(systemApps, CorePackageName, BackendFileName);
        if (File.Exists(coreBackend)) yield return coreBackend;

        foreach (var root in new[] { systemApps, Path.Combine(systemApps, "SxS") }.Where(Directory.Exists))
        foreach (var package in Directory.EnumerateDirectories(root, "MicrosoftWindows.*.Livtop_cw5n1h2txyewy"))
        {
            var backend = Path.Combine(package, BackendFileName);
            if (File.Exists(backend)) yield return backend;
        }
    }
}

// Each exact image has its own interface and delegate identities, even where
// the method slots and signatures used by the host were verified to match.
internal sealed record BackendAbi(Guid Backend, Guid CaptionEvent, Guid ErrorEvent)
{
    internal static BackendAbi? ForHash(string sha256) => sha256 switch
    {
        "C4CF45AFE09F3C61E495C161BA8AF1F595C3C317F74DEA2EE3279480F0E304EC" => new(
            new("f6ec98c0-5b8e-5657-adbc-9ea42432f4ba"),
            new("c097bb71-f26a-567a-b512-2599d91bb6e9"),
            new("3ce21e41-5253-5215-804b-26e386e196d6")),
        "DA7312D1E918AD10F9FBD98100BAEE870F6B8CB83406AFC2450BF56EC8553F44" => new(
            new("4349c494-1ad5-57d4-b55d-0f654ab9a193"),
            new("497dc5e4-eb67-5233-8125-57f91df07f28"),
            new("e6331496-48f2-582c-a27e-9c248b67e4f6")),
        _ => null
    };
}
