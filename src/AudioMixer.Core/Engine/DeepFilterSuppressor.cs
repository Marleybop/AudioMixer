using System.Runtime.InteropServices;
using AudioMixer.Core.Diagnostics;

namespace AudioMixer.Core.Engine;

/// <summary>
/// AI noise cancelling with DeepFilterNet 3, through native/denoise (built by tools/build-native.ps1). Optional: when the
/// library or model isn't next to the app, <see cref="TryCreate"/> returns null and the app shows noise cancelling as
/// unavailable. A failure inside the library turns it off for the rest of the session rather than taking the app down.
/// </summary>
public sealed partial class DeepFilterSuppressor : INoiseSuppressor
{
    public const string LibraryName = "audiomixer_denoise";
    public const string ModelFileName = "DeepFilterNet3_onnx.tar.gz";

    readonly float[] _out;
    IntPtr _handle;
    float _strength = -1;
    bool _failed;

    DeepFilterSuppressor(IntPtr handle)
    {
        _handle = handle;
        FrameSize = (int)am_denoise_frame_length(handle);
        SampleRate = (int)am_denoise_sample_rate(handle);
        // The model looks ahead this many frames; with its own frame that's the delay it adds.
        LatencySamples = (int)am_denoise_lookahead(handle) * FrameSize;
        _out = new float[FrameSize];
    }

    public int SampleRate { get; }

    public int FrameSize { get; }

    public int LatencySamples { get; }

    /// <summary>Loads the library and model from <paramref name="folder"/> (default: next to the app). Null if either is missing or broken.</summary>
    public static DeepFilterSuppressor? TryCreate(string? folder = null)
    {
        folder ??= AppContext.BaseDirectory;
        var model = Path.Combine(folder, ModelFileName);
        var library = Path.Combine(folder, LibraryName + ".dll");
        if (!File.Exists(model) || !File.Exists(library))
            return null;
        try
        {
            var handle = am_denoise_create(model, 100);
            if (handle == IntPtr.Zero)
            {
                Log.Warn("Noise cancelling couldn't load its model");
                return null;
            }
            var suppressor = new DeepFilterSuppressor(handle);
            if (suppressor.FrameSize <= 0 || suppressor.SampleRate <= 0)
            {
                suppressor.Dispose();
                return null;
            }
            return suppressor;
        }
        catch (Exception e) when (e is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            Log.Warn("Noise cancelling's library couldn't be loaded", e);
            return null;
        }
    }

    /// <summary>
    /// How hard to clean, 0…1 (Sonar's ClearCast slider): sets how far noise may be turned down, from 6 dB to all of it.
    /// </summary>
    public void SetStrength(float amount)
    {
        amount = Math.Clamp(amount, 0, 1);
        if (amount == _strength || _handle == IntPtr.Zero)
            return;
        _strength = amount;
        var limitDb = amount >= 0.999f ? 100f : 6 + 54 * amount;
        am_denoise_set_atten_lim(_handle, limitDb);
    }

    public void ProcessFrame(Span<float> frame)
    {
        if (_failed || _handle == IntPtr.Zero || frame.Length != FrameSize)
            return;
        int result;
        unsafe
        {
            fixed (float* input = frame)
            fixed (float* output = _out)
                result = am_denoise_process(_handle, input, output, (nuint)FrameSize);
        }
        if (result != 0)
        {
            _failed = true; // leave the voice as it is from now on
            Log.Warn($"Noise cancelling stopped working (code {result}); it's off until AudioMixer restarts");
            return;
        }
        _out.CopyTo(frame);
    }

    public void Dispose()
    {
        var handle = Interlocked.Exchange(ref _handle, IntPtr.Zero);
        if (handle != IntPtr.Zero)
            am_denoise_free(handle);
    }

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr am_denoise_create(string modelPath, float attenLimDb);

    [LibraryImport(LibraryName)]
    private static partial nuint am_denoise_frame_length(IntPtr denoiser);

    [LibraryImport(LibraryName)]
    private static partial nuint am_denoise_sample_rate(IntPtr denoiser);

    [LibraryImport(LibraryName)]
    private static partial nuint am_denoise_lookahead(IntPtr denoiser);

    [LibraryImport(LibraryName)]
    private static partial int am_denoise_set_atten_lim(IntPtr denoiser, float attenLimDb);

    [LibraryImport(LibraryName)]
    private static unsafe partial int am_denoise_process(IntPtr denoiser, float* input, float* output, nuint length);

    [LibraryImport(LibraryName)]
    private static partial void am_denoise_free(IntPtr denoiser);
}
