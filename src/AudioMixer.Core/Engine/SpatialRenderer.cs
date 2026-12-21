using System.Runtime.InteropServices;
using AudioMixer.Core.Diagnostics;
using AudioMixer.Core.Sonar;

namespace AudioMixer.Core.Engine;

/// <summary>
/// Spatial audio with Valve's Steam Audio (phonon.dll, fetched by tools/build-native.ps1): each of the eight 7.1 speakers
/// becomes a sound coming from its own direction, rendered for headphones with an HRTF, so the speaker positions from
/// the channel's settings really move them. The LFE channel goes to both ears unspatialised. Works in fixed frames, so
/// it adds one frame of delay (5.3 ms at 48 kHz, 2.7 ms at 96 kHz). Optional: <see cref="TryCreate"/> returns null when
/// Steam Audio isn't next to the app.
/// </summary>
public sealed class SpatialRenderer : IDisposable
{
    const int FrameSize = 256;
    const int SpeakerCount = 8;
    const int Lfe = 3;

    readonly Shared _shared;
    readonly IntPtr[] _effects = new IntPtr[SpeakerCount];
    readonly float[][] _in = Enumerable.Range(0, SpeakerCount).Select(_ => new float[FrameSize]).ToArray();
    readonly float[][] _out = [new float[FrameSize], new float[FrameSize]];
    readonly float[] _left = new float[FrameSize];
    readonly float[] _right = new float[FrameSize];
    readonly float[] _pendingLeft = new float[FrameSize];
    readonly float[] _pendingRight = new float[FrameSize];
    readonly Phonon.Vector3[] _directions = new Phonon.Vector3[SpeakerCount];
    readonly float[] _gains = new float[SpeakerCount];
    int _framed;
    SoundSettings? _sound;
    SoundSettings? _applied;
    float _blend = 1;
    bool _failed;

    SpatialRenderer(Shared shared, int sampleRate)
    {
        _shared = shared;
        SampleRate = sampleRate;
        for (var i = 0; i < SpeakerCount; i++)
        {
            var audio = new Phonon.AudioSettings { SamplingRate = sampleRate, FrameSize = FrameSize };
            var settings = new Phonon.BinauralEffectSettings { Hrtf = shared.Hrtf };
            if (Phonon.iplBinauralEffectCreate(shared.Context, ref audio, ref settings, out _effects[i]) != 0)
                throw new InvalidOperationException("Steam Audio couldn't create its binaural effect.");
        }
        Apply(null);
    }

    public int SampleRate { get; }

    /// <summary>Delay it adds while on, in samples.</summary>
    public static int LatencySamples => FrameSize;

    /// <summary>The channel's sound settings (spatial on/off, speaker positions, tuning); a private copy. Any thread.</summary>
    public SoundSettings? Sound
    {
        get => Volatile.Read(ref _sound);
        set => Volatile.Write(ref _sound, value);
    }

    /// <summary>True while it's rendering (spatial audio on, for headphones, and Steam Audio working).</summary>
    public bool IsActive { get; private set; }

    /// <summary>Loads Steam Audio for this sample rate, or returns null if it isn't installed or won't start.</summary>
    public static SpatialRenderer? TryCreate(int sampleRate)
    {
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, Phonon.Library + ".dll")))
            return null;
        try
        {
            var shared = Shared.For(sampleRate);
            return shared is null ? null : new SpatialRenderer(shared, sampleRate);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or InvalidOperationException)
        {
            Log.Warn("Spatial audio (Steam Audio) couldn't start", e);
            return null;
        }
    }

    /// <summary>
    /// Renders <paramref name="input"/> (interleaved, <paramref name="channels"/> per frame, in Windows' order
    /// FL FR FC LFE BL BR SL SR) to <paramref name="stereo"/>. Returns false, writing nothing, when spatial audio is off:
    /// the caller folds down to stereo itself then.
    /// </summary>
    public bool Render(ReadOnlySpan<float> input, int channels, Span<float> stereo)
    {
        var sound = Volatile.Read(ref _sound);
        if (!ReferenceEquals(sound, _applied))
            Apply(sound);
        if (!IsActive)
            return false;

        var frames = input.Length / channels;
        for (var f = 0; f < frames; f++)
        {
            // Hand back the previous frame's output while this one fills: a constant one-frame delay.
            stereo[2 * f] = _pendingLeft[_framed];
            stereo[2 * f + 1] = _pendingRight[_framed];
            for (var s = 0; s < SpeakerCount; s++)
            {
                var x = s < channels ? input[f * channels + SpeakerFor(s, channels)] : 0f;
                _in[s][_framed] = float.IsFinite(x) ? x : 0;
            }
            if (++_framed == FrameSize)
            {
                _framed = 0;
                RenderFrame();
            }
        }
        return true;
    }

    /// <summary>Which input channel feeds a speaker: 7.1 as is; 5.1's back pair also feeds the sides; stereo the fronts.</summary>
    static int SpeakerFor(int speaker, int channels) => channels switch
    {
        >= 8 => speaker,
        6 => speaker < 6 ? speaker : speaker - 2,
        _ => speaker % Math.Max(channels, 1),
    };

    void RenderFrame()
    {
        if (_failed)
            return;
        Array.Clear(_left);
        Array.Clear(_right);
        for (var s = 0; s < SpeakerCount; s++)
        {
            var gain = _gains[s];
            if (s == Lfe)
            {
                // The sub has no direction: both ears get it, 3 dB down each.
                for (var i = 0; i < FrameSize; i++)
                {
                    var v = 0.7071f * gain * _in[s][i];
                    _left[i] += v;
                    _right[i] += v;
                }
                continue;
            }
            var parameters = new Phonon.BinauralEffectParams
            {
                Direction = _directions[s],
                Interpolation = 1, // bilinear: smooth when a speaker is moved
                SpatialBlend = _blend,
                Hrtf = _shared.Hrtf,
            };
            if (Phonon.Apply(_effects[s], ref parameters, _in[s], _out) < 0)
            {
                _failed = true;
                Log.Warn("Spatial audio stopped working; it's off until AudioMixer restarts");
                return;
            }
            for (var i = 0; i < FrameSize; i++)
            {
                _left[i] += gain * _out[0][i];
                _right[i] += gain * _out[1][i];
            }
        }
        _left.CopyTo(_pendingLeft, 0);
        _right.CopyTo(_pendingRight, 0);
    }

    void Apply(SoundSettings? sound)
    {
        _applied = sound;
        IsActive = !_failed && sound is { GlobalEnableState: true, VirtualSurroundState: true, FormFactor: SpatialMode.Headphones };
        var speakers = (sound?.VirtualSurroundChannels ?? new Speakers()).All;
        // Speaker gain sets each speaker's level against the others (the "distance" control): the loudest plays at 0 dB.
        var loudest = speakers.Max(s => s.Gain);
        for (var s = 0; s < SpeakerCount; s++)
        {
            // Positions are degrees with positive to the left (Sonar's convention); Steam Audio looks down -z, x to the right.
            var angle = speakers[s].Position * Math.PI / 180;
            _directions[s] = new Phonon.Vector3 { X = (float)-Math.Sin(angle), Y = 0, Z = (float)-Math.Cos(angle) };
            _gains[s] = MathF.Pow(10, (speakers[s].Gain - loudest) / 20);
        }
        // Spatial tuning, −12 (performance) … 0 (immersion): how fully the sound is spatialised.
        _blend = 0.6f + 0.4f * Math.Clamp((sound?.ReverbGainDB ?? 0) + 12, 0, 12) / 12;
    }

    public void Dispose()
    {
        for (var i = 0; i < _effects.Length; i++)
            if (_effects[i] != IntPtr.Zero)
                Phonon.iplBinauralEffectRelease(ref _effects[i]);
        _shared.Release();
    }

    /// <summary>
    /// A Steam Audio context and HRTF. Each renderer has its own: renderers run on different capture threads, and sharing
    /// one between threads mixed up their output (a left speaker came out on the right) in tests.
    /// </summary>
    sealed class Shared
    {
        public IntPtr Context;
        public IntPtr Hrtf;

        public static Shared? For(int sampleRate)
        {
            {
                var shared = new Shared();
                var context = new Phonon.ContextSettings { Version = Phonon.Version };
                var audio = new Phonon.AudioSettings { SamplingRate = sampleRate, FrameSize = FrameSize };
                var hrtf = new Phonon.HrtfSettings { Type = 0, Volume = 1, NormType = 0 }; // Steam Audio's built-in HRTF
                var ok = Phonon.iplContextCreate(ref context, out shared.Context) == 0
                         && Phonon.iplHRTFCreate(shared.Context, ref audio, ref hrtf, out shared.Hrtf) == 0;
                if (ok)
                    return shared;
                Log.Warn($"Steam Audio couldn't load its HRTF at {sampleRate} Hz");
                shared.Release();
                return null;
            }
        }

        public void Release()
        {
            if (Hrtf != IntPtr.Zero)
                Phonon.iplHRTFRelease(ref Hrtf);
            if (Context != IntPtr.Zero)
                Phonon.iplContextRelease(ref Context);
        }
    }

    /// <summary>The parts of Steam Audio's C API (phonon.h, 4.8.1) this uses.</summary>
    static class Phonon
    {
        public const string Library = "phonon";
        public const uint Version = (4u << 16) | (8u << 8) | 1u;

        [StructLayout(LayoutKind.Sequential)]
        public struct ContextSettings
        {
            public uint Version;
            public IntPtr LogCallback;
            public IntPtr AllocateCallback;
            public IntPtr FreeCallback;
            public int SimdLevel;
            public int Flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct AudioSettings
        {
            public int SamplingRate;
            public int FrameSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct HrtfSettings
        {
            public int Type;
            public IntPtr SofaFileName;
            public IntPtr SofaData;
            public int SofaDataSize;
            public float Volume;
            public int NormType;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct BinauralEffectSettings
        {
            public IntPtr Hrtf;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct Vector3
        {
            public float X, Y, Z;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct BinauralEffectParams
        {
            public Vector3 Direction;
            public int Interpolation;
            public float SpatialBlend;
            public IntPtr Hrtf;
            public IntPtr PeakDelays;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct AudioBuffer
        {
            public int NumChannels;
            public int NumSamples;
            public IntPtr Data; // float**
        }

        [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
        public static extern int iplContextCreate(ref ContextSettings settings, out IntPtr context);

        [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
        public static extern int iplHRTFCreate(IntPtr context, ref AudioSettings audio, ref HrtfSettings settings, out IntPtr hrtf);

        [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
        public static extern int iplBinauralEffectCreate(IntPtr context, ref AudioSettings audio, ref BinauralEffectSettings settings, out IntPtr effect);

        [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
        public static extern void iplBinauralEffectRelease(ref IntPtr effect);

        [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
        public static extern void iplHRTFRelease(ref IntPtr hrtf);

        [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
        public static extern void iplContextRelease(ref IntPtr context);

        [DllImport(Library, CallingConvention = CallingConvention.StdCall)]
        static extern int iplBinauralEffectApply(IntPtr effect, ref BinauralEffectParams parameters, ref AudioBuffer input, ref AudioBuffer output);

        /// <summary>Runs one binaural frame: mono in, stereo out. Returns the effect state (negative = didn't run).</summary>
        public static unsafe int Apply(IntPtr effect, ref BinauralEffectParams parameters, float[] mono, float[][] stereo)
        {
            fixed (float* m = mono)
            fixed (float* l = stereo[0])
            fixed (float* r = stereo[1])
            {
                var inChannels = stackalloc IntPtr[1] { (IntPtr)m };
                var outChannels = stackalloc IntPtr[2] { (IntPtr)l, (IntPtr)r };
                var input = new AudioBuffer { NumChannels = 1, NumSamples = mono.Length, Data = (IntPtr)inChannels };
                var output = new AudioBuffer { NumChannels = 2, NumSamples = mono.Length, Data = (IntPtr)outChannels };
                try { return iplBinauralEffectApply(effect, ref parameters, ref input, ref output); }
                catch (SEHException) { return -1; }
            }
        }
    }
}
