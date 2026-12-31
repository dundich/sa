using Sa.Media.Shared;
using Sa.Media.Speakers.Shared;

namespace Sa.Media.Speakers.Fft.Core;

// 50 ms of Hann-windowed audio, zero padded for a radix-2 transform.
// The same scratch space serves every analysis frame and the overlap renderer.
internal sealed class Spectrum
{
    internal const int Size = 512;
    internal const int Half = 200;
    internal const int Hop = 160;
    internal const double BinHz = (double)Wave.Rate / Size;
    internal readonly double[] Data = new double[2 * Size];
    internal readonly double[] Window = new double[2 * Half];

    public Spectrum()
    {
        for (int i = 0; i < Window.Length; i++)
            Window[i] = 0.5 - 0.5 * Math.Cos(Math.PI * i / Half);
    }

    public double Forward(ReadOnlySpan<double> samples, int offset)
    {
        Data.AsSpan().Clear();
        double power = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            double sample = samples[i] * Window[offset + i];
            Data[2 * (offset + i)] = sample;
            power += sample * sample;
        }
        if (power > 1e-14) Fourier.Transform(Data, inverse: false);
        return power;
    }
}
