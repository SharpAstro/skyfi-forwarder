namespace SkyFi.Forwarder.EndToEnd;

/// <summary>
/// A folder for what TianWen remembers (where a mount was, say), so that the test mount does not end up among the user's own.
/// One for all the tests: TianWen reads the variable once in the life of a process.
/// </summary>
public sealed class TianWenData : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("skyfi-forwarder-");

    public TianWenData() => Environment.SetEnvironmentVariable("TIANWEN_DATA_ROOT", _folder.FullName);

    public void Dispose() => _folder.Delete(recursive: true);
}
