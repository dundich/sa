using System.Buffers;

namespace Sa.Media.Speakers.Shared;

// Keep the native waveform for rendering. Only the model input is band-limited
// and resampled onto the 8 kHz timeline. Use absolute positions to avoid drift.
internal sealed class AnalysisSource : IDisposable
{
    private const int Phases = 128;
    private readonly IMemoryOwner<double>? _owner;
    private readonly Memory<double> _window;
    private readonly Memory<double> _kernel;
    private readonly int _radius;
    private int _start;
    private int _valid;

    public SampleSource Native { get; }
    public int Length { get; }

    public AnalysisSource(SampleSource source)
    {
        Native = source;
        int rate = source.SampleRate;
        if (rate is < 4000 or > 384000) throw new NotSupportedException("Expected 4–384 kHz audio.");
        Length = checked((int)(((long)source.Length * Wave.Rate + rate - 1) / rate));
        if (rate == Wave.Rate) return;

        int size = Math.Min(Length, SampleSource.Capacity);
        double cutoff = Math.Min(1, (double)Wave.Rate / rate);
        _radius = (int)Math.Ceiling(10 / cutoff);
        int taps = Phases * _radius * 2;
        _owner = MemoryPool<double>.Shared.Rent(size + taps);
        _window = _owner.Memory[..size];
        _kernel = _owner.Memory.Slice(size, taps);
        InitializeKernel(_kernel.Span, _radius, cutoff);
    }

    public void Dispose() => _owner?.Dispose();

    private static void InitializeKernel(Span<double> kernel, int radius, double cutoff)
    {
        for (int phase = 0; phase < Phases; phase++)
        {
            var taps = kernel.Slice(phase * 2 * radius, 2 * radius);
            double sum = 0;
            for (int i = 0; i < taps.Length; i++)
            {
                double x = i - radius + 1 - (double)phase / Phases;
                double t = Math.PI * x * cutoff;
                double sinc = Math.Abs(t) < 1e-12 ? 1 : Math.Sin(t) / t;
                taps[i] = sinc * (0.5 + 0.5 * Math.Cos(Math.PI * x / radius));
                sum += taps[i];
            }
            for (int i = 0; i < taps.Length; i++) taps[i] /= sum;
        }
    }

    public ReadOnlySpan<double> Read(int position, int count)
    {
        if (_owner == null) return Native.Read(position, count);
        if (position < _start || position + count > _start + _valid)
        {
            int keep = position < _start ? 0 : Math.Max(0, _start + _valid - position);
            if (keep > 0) _window.Span.Slice(position - _start, keep).CopyTo(_window.Span);
            _start = position;
            _valid = Math.Min(_window.Length, Length - position);
            for (int i = keep; i < _valid; i++) _window.Span[i] = Resample(position + i);
        }
        return _window.Span.Slice(position - _start, count);
    }

    private double Resample(int index)
    {
        long time = (long)index * Native.SampleRate;
        int center = (int)(time / Wave.Rate);
        int phase = (int)(time % Wave.Rate * Phases / Wave.Rate);
        int left = center - _radius + 1, start = Math.Max(0, left);
        int count = Math.Min(Native.Length, center + _radius + 1) - start;
        var samples = Native.Read(start, count);
        var taps = _kernel.Span.Slice(phase * 2 * _radius + start - left, count);
        double value = 0;
        for (int i = 0; i < count; ++i) value += samples[i] * taps[i];
        return Math.Clamp(value, -1, 1);
    }
}
