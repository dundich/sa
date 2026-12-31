namespace Sa.Media.Speakers.Fft;

internal static class Fourier
{
    internal static void Transform(Span<double> values, bool inverse)
    {
        BitReversePermutation(values);
        ButterflyStages(values, inverse);

        if (inverse)
        {
            ScaleInverse(values);
        }
    }

    /// <summary>Перестановка значений в бит-реверсном порядке перед бабочками.</summary>
    private static void BitReversePermutation(Span<double> values)
    {
        int n = values.Length / 2;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) { (values[i * 2], values[j * 2]) = (values[j * 2], values[i * 2]); (values[i * 2 + 1], values[j * 2 + 1]) = (values[j * 2 + 1], values[i * 2 + 1]); }
        }
    }

    /// <summary>Каскад бабочек radix-2 (прямое или обратное преобразование).</summary>
    private static void ButterflyStages(Span<double> values, bool inverse)
    {
        int n = values.Length / 2;
        for (int length = 2; length <= n; length <<= 1)
        {
            double angle = 2.0 * Math.PI / length * (inverse ? 1.0 : -1.0);
            double realRoot = Math.Cos(angle), imagRoot = Math.Sin(angle);
            for (int i = 0; i < n; i += length)
            {
                double wRe = 1.0, wIm = 0.0;
                for (int j = 0; j < length / 2; j++)
                {
                    int idx1 = i + j, idx2 = i + j + length / 2;
                    double evenRe = values[idx1 * 2], evenIm = values[idx1 * 2 + 1];
                    double oddRe = values[idx2 * 2] * wRe - values[idx2 * 2 + 1] * wIm;
                    double oddIm = values[idx2 * 2] * wIm + values[idx2 * 2 + 1] * wRe;
                    values[idx1 * 2] = evenRe + oddRe; values[idx1 * 2 + 1] = evenIm + oddIm;
                    values[idx2 * 2] = evenRe - oddRe; values[idx2 * 2 + 1] = evenIm - oddIm;
                    double newWRe = wRe * realRoot - wIm * imagRoot;
                    wIm = wRe * imagRoot + wIm * realRoot; wRe = newWRe;
                }
            }
        }
    }

    /// <summary>Масштабирование обратного преобразования на 1/n.</summary>
    private static void ScaleInverse(Span<double> values)
    {
        double invN = 1.0 / (values.Length / 2);
        for (int i = 0; i < values.Length; i++) values[i] *= invN;
    }
}
