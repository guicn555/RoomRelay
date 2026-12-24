using MathNet.Numerics;
using MathNet.Numerics.IntegralTransforms;

namespace SonosStreaming.Core.Audio.Dsp;

// One producer (the pump). Never mutate a published frame on the UI thread.
public sealed class SpectrumAnalyzer
{
    private const int Size = 2048;
    private const int Bands = 64;
    private readonly Complex32[] _data = new Complex32[Size];
    private readonly float[] _window = new float[Size];
    private readonly int[] _edges = new int[Bands + 1];
    private uint _rate;
    private int _count;
    private volatile float[] _snapshot = new float[Bands];

    public ReadOnlySpan<float> BandLevels => _snapshot;
    public float[] Snapshot => _snapshot;

    public SpectrumAnalyzer()
    {
        for (int i = 0; i < Size; i++)
            _window[i] = 0.5f - 0.5f * MathF.Cos(2 * MathF.PI * i / Size);
    }

    public void Reset()
    {
        _count = 0;
        _snapshot = new float[Bands];
    }

    public void Process(ReadOnlySpan<float> samples, ushort channels, uint sampleRate = 48000)
    {
        if (channels == 0 || sampleRate == 0) return;
        if (_rate != sampleRate)
        {
            Reset();
            _rate = sampleRate;
            for (int i = 0; i <= Bands; i++)
            {
                float hz = 20 * MathF.Pow(1000, (float)i / Bands);
                _edges[i] = Math.Clamp((int)MathF.Ceiling(hz * Size / sampleRate), 1, Size / 2);
            }
        }

        for (int offset = 0; offset + channels <= samples.Length; offset += channels)
        {
            float mono = 0;
            for (int ch = 0; ch < channels; ch++) mono += samples[offset + ch];
            _data[_count] = new Complex32(mono / channels * _window[_count], 0);
            if (++_count < Size) continue;
            _count = 0;
            Transform();
        }
    }

    private void Transform()
    {
        Fourier.Forward(_data, FourierOptions.Matlab);
        var previous = _snapshot;
        var next = new float[Bands];
        for (int b = 0; b < Bands; b++)
        {
            float peak = 0;
            int end = Math.Min(Size / 2, Math.Max(_edges[b] + 1, _edges[b + 1]));
            for (int i = _edges[b]; i < end; i++)
                peak = Math.Max(peak, _data[i].Magnitude);
            // Compensate the Hann window and single-sided spectrum.
            float db = peak > 0 ? 20 * MathF.Log10(peak * (4f / Size)) : -90;
            float target = Math.Clamp(1 + db / 90, 0, 1);
            float delta = target - previous[b];
            next[b] = previous[b] + delta * (delta > 0 ? 0.35f : 0.10f);
        }
        _snapshot = next;
    }
}
