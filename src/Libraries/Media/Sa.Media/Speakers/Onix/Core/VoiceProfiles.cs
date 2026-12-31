namespace Sa.Media.Speakers.Onix.Core;

// Spherical k-means on isolated speech. A signed score compares cosine similarities
// to the same two centroids for both the diarizer and the separator.
internal sealed class VoiceProfiles
{
    private readonly float[] _first;
    private readonly float[] _second;

    public VoiceProfiles(float[][] examples)
    {
        if (examples.Length < 2)
            throw new InvalidDataException("Need isolated speech from two speakers.");

        _first = examples.MinBy(x => Dot(x, examples[0]))!;
        _second = examples.MinBy(x => Dot(x, _first))!;
        for (int step = 0; step < 20; step++)
        {
            float[] a = new float[_first.Length], b = new float[_second.Length];
            foreach (var example in examples)
            {
                float[] target = Score(example) > 0 ? a : b;
                for (int i = 0; i < target.Length; i++)
                    target[i] += example[i];
            }

            _first = Normalize(a);
            _second = Normalize(b);
        }
    }

    public float Score(float[] example) => Dot(example, _first) - Dot(example, _second);

    public static float[] Normalize(float[] vector)
    {
        float length = MathF.Sqrt(Dot(vector, vector));
        if (!float.IsFinite(length) || length < 1e-8f)
            throw new InvalidDataException("Cannot compute two distinct voice profiles.");

        for (int i = 0; i < vector.Length; ++i)
            vector[i] /= length;
        return vector;
    }

    private static float Dot(float[] x, float[] y)
    {
        if (x.Length != y.Length) throw new InvalidDataException("Inconsistent embedding size.");
        float sum = 0;
        for (int i = 0; i < x.Length; ++i)
            sum += x[i] * y[i];
        return sum;
    }
}
