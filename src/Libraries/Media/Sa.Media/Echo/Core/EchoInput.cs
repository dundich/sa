namespace Sa.Media.Echo.Core;

// Each analysis and rendering pass starts at the caller's original WAV header.
internal sealed class EchoInput(Stream input)
{
    private readonly long _origin = input.Position;

    public AsyncWavReader OpenReader()
    {
        input.Position = _origin;
        return AsyncWavReader.Create(input);
    }
}
