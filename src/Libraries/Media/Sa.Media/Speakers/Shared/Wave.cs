namespace Sa.Media.Speakers.Shared;

internal static class Wave
{
    public const int Rate = 8000;
    public const int Frame = Rate / 100; // 10 ms

    public static void WriteHeader(Stream stream, int length, int sampleRate)
    {
        uint bytes = checked((uint)length * sizeof(double));
        using BinaryWriter writer = new(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        writer.Write("RIFF"u8);
        writer.Write(checked(50 + bytes));
        writer.Write("WAVEfmt "u8);
        writer.Write(18);
        writer.Write((ushort)3); // IEEE float
        writer.Write((ushort)1);
        writer.Write(sampleRate);
        writer.Write(sampleRate * sizeof(double));
        writer.Write((ushort)sizeof(double));
        writer.Write((ushort)64);
        writer.Write((ushort)0);
        writer.Write("fact"u8);
        writer.Write(4);
        writer.Write(length);
        writer.Write("data"u8);
        writer.Write(bytes);
    }
}
