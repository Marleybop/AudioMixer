using System.Diagnostics;
using System.IO.Pipes;

namespace AudioMixer.Core.Engine.Hosting;

/// <summary>A running engine, as its supervisor sees it.</summary>
public interface IEngineProcess : IDisposable
{
    int Id { get; }

    /// <summary>The connected pipe to it.</summary>
    Stream Pipe { get; }

    EngineHeartbeat Heartbeat { get; }

    bool HasExited { get; }

    void Kill();
}

/// <summary>Starts engines (<see cref="ProcessEngineLauncher"/>; an in-process stand-in in tests).</summary>
public interface IEngineLauncher
{
    /// <summary>Starts one and waits until it has connected. Throws if it can't.</summary>
    IEngineProcess Launch(TimeSpan timeout);
}

/// <summary>Starts <c>AudioMixer.Engine.exe</c> with a pipe and heartbeat only this user can open.</summary>
public sealed class ProcessEngineLauncher(string exePath, string? leasePath) : IEngineLauncher
{
    public const string ExeName = "AudioMixer.Engine.exe";

    /// <summary>The engine next to this app.</summary>
    public static string DefaultExePath => Path.Combine(AppContext.BaseDirectory, ExeName);

    public string ExePath => exePath;

    public IEngineProcess Launch(TimeSpan timeout)
    {
        if (!File.Exists(exePath))
            throw new FileNotFoundException("The audio engine isn't installed", exePath);
        var id = Guid.NewGuid().ToString("N");
        var pipeName = $"AudioMixer.Engine.{id}";
        var heartbeat = EngineHeartbeat.Create($@"Local\AudioMixer.Engine.{id}");
        var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
        Process? process = null;
        try
        {
            var start = new ProcessStartInfo(exePath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(exePath)!,
            };
            start.ArgumentList.Add("--pipe");
            start.ArgumentList.Add(pipeName);
            start.ArgumentList.Add("--heartbeat");
            start.ArgumentList.Add($@"Local\AudioMixer.Engine.{id}");
            start.ArgumentList.Add("--parent");
            start.ArgumentList.Add(Environment.ProcessId.ToString());
            if (leasePath is not null)
            {
                start.ArgumentList.Add("--lease");
                start.ArgumentList.Add(leasePath);
            }
            process = Process.Start(start) ?? throw new InvalidOperationException("The audio engine didn't start");
            using var wait = new CancellationTokenSource(timeout);
            pipe.WaitForConnectionAsync(wait.Token).GetAwaiter().GetResult();
            return new EngineProcess(process, pipe, heartbeat);
        }
        catch
        {
            try { process?.Kill(); } catch (InvalidOperationException) { }
            process?.Dispose();
            pipe.Dispose();
            heartbeat.Dispose();
            throw;
        }
    }

    sealed class EngineProcess(Process process, NamedPipeServerStream pipe, EngineHeartbeat heartbeat) : IEngineProcess
    {
        public int Id => process.Id;
        public Stream Pipe => pipe;
        public EngineHeartbeat Heartbeat => heartbeat;
        public bool HasExited => process.HasExited;

        public void Kill()
        {
            try { process.Kill(); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { } // already gone
        }

        public void Dispose()
        {
            pipe.Dispose(); // the engine sees its host close the pipe and exits by itself
            if (!process.WaitForExit(1000))
                Kill();
            process.Dispose();
            heartbeat.Dispose();
        }
    }
}
