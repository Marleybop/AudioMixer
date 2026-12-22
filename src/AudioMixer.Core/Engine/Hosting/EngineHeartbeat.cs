using System.Diagnostics;
using System.IO.MemoryMappedFiles;

namespace AudioMixer.Core.Engine.Hosting;

/// <summary>
/// A timestamp in shared memory that the engine process refreshes every <see cref="Interval"/>, so its supervisor can tell
/// a hung engine from a quiet one without sending it anything. Beating allocates nothing.
/// </summary>
public sealed class EngineHeartbeat : IDisposable
{
    public static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(50);

    readonly MemoryMappedFile _file;
    readonly MemoryMappedViewAccessor _view;

    EngineHeartbeat(MemoryMappedFile file)
    {
        _file = file;
        _view = file.CreateViewAccessor(0, sizeof(long));
    }

    /// <summary>The supervisor's side: creates the shared memory under <paramref name="name"/>.</summary>
    public static EngineHeartbeat Create(string name) => new(MemoryMappedFile.CreateNew(name, sizeof(long)));

    /// <summary>The engine's side: opens what the supervisor created.</summary>
    public static EngineHeartbeat Open(string name) => new(MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.ReadWrite));

    public void Beat() => _view.Write(0, Stopwatch.GetTimestamp());

    /// <summary>How long since the last beat; null if there hasn't been one yet.</summary>
    public TimeSpan? Age
    {
        get
        {
            var last = _view.ReadInt64(0);
            return last == 0 ? null : Stopwatch.GetElapsedTime(last);
        }
    }

    public void Dispose()
    {
        _view.Dispose();
        _file.Dispose();
    }
}
