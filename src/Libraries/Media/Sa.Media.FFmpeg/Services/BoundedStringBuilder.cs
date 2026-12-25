namespace Sa.Media.FFmpeg.Services;

/// <summary>Grow on demand, then overwrite the oldest characters without shifting the tail.</summary>
internal sealed class BoundedStringBuilder(int capacity)
{
    public const string TruncationMarker = "... (truncated)";
    private static readonly string Prefix = TruncationMarker + Environment.NewLine;
    private char[] _buffer = [];
    private int _next;
    private bool _truncated;

    public int Length { get; private set; }

    public void AppendLine(string line)
    {
        Append(line);
        Append(Environment.NewLine);
    }

    public void Append(string chunk)
    {
        if (chunk.Length == 0) return;
        int required = Length + Math.Min(capacity - Length, chunk.Length);
        if (required > _buffer.Length)
            Array.Resize(ref _buffer, Math.Min(capacity, Math.Max(required, _buffer.Length * 2)));

        _truncated |= chunk.Length > capacity - Length;
        Length = required;
        if (chunk.Length >= capacity)
        {
            chunk.AsSpan(chunk.Length - capacity).CopyTo(_buffer);
            _next = 0;
            return;
        }

        int first = Math.Min(capacity - _next, chunk.Length);
        chunk.AsSpan(0, first).CopyTo(_buffer.AsSpan(_next));
        chunk.AsSpan(first).CopyTo(_buffer);
        _next = (_next + chunk.Length) % capacity;
    }

    public override string ToString()
    {
        if (!_truncated) return new string(_buffer, 0, Length);
        return string.Create(Length, this, static (text, tail) =>
        {
            tail._buffer.AsSpan(tail._next).CopyTo(text);
            tail._buffer.AsSpan(0, tail._next).CopyTo(text[(tail.Length - tail._next)..]);
            if (Prefix.Length < text.Length) Prefix.CopyTo(text);
        });
    }
}
