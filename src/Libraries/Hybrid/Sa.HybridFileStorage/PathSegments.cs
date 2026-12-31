using System.Runtime.CompilerServices;

namespace Sa.HybridFileStorage;

/// <summary>Normalized fragments. Each fragment may itself contain slashes.</summary>
internal readonly struct PathSegments
{
    private const int Capacity = 4;

    [InlineArray(Capacity)]
    private struct Buffer
    {
#pragma warning disable S1144 // Required backing field for compiler-generated inline array indexing.
        private string _first;
#pragma warning restore S1144
    }

    private readonly Buffer _parts;
    private readonly int _count;
    internal int Length { get; }
    internal bool IsDefault => _count == 0;

    // Only a single-fragment file may refer to a suffix of a parsed key.
    internal PathSegments(string path, int offset = 0)
    {
        _parts[0] = path;
        _count = 1;
        Length = path.Length - offset;
    }

    private PathSegments(in PathSegments parent, string child)
    {
        if (parent._count == Capacity)
        {
            // Collapse only the full prefix. The new child remains a separate fragment.
            _parts[0] = parent.Materialize();
            _count = 2;
        }
        else
        {
            _parts = parent._parts;
            _count = parent._count + 1;
        }
        _parts[_count - 1] = child;
        Length = checked(parent.Length + 1 + child.Length);
    }

    internal PathSegments Append(string child) => Length == 0 ? new(child) : new(this, child);

    internal string Materialize()
    {
        if (IsDefault) throw new InvalidOperationException("Uninitialized reference.");
        if (_count == 1) return _parts[0][^Length..];
        if (_count == 2) return string.Concat(_parts[0], "/", _parts[1]);
        return string.Create(Length, this, static (span, path) => path.WriteTo(span));
    }

    internal void WriteTo(Span<char> destination)
    {
        for (int i = 0; i < _count; i++)
        {
            if (i != 0)
            {
                destination[0] = '/';
                destination = destination[1..];
            }
            var part = _count == 1 ? Single : _parts[i].AsSpan();
            part.CopyTo(destination);
            destination = destination[part.Length..];
        }
    }

    private ReadOnlySpan<char> Single => _parts[0].AsSpan()[^Length..];

    internal bool Matches(in PathSegments other)
    {
        if (Length != other.Length) return false;
        if (_count == 1 && other._count == 1) return Single.SequenceEqual(other.Single);
        var left = new Components(_parts[.._count], Length);
        var right = new Components(other._parts[..other._count], other.Length);
        while (left.Next(out var part))
        {
            if (!right.Next(out var candidate) || !part.SequenceEqual(candidate)) return false;
        }
        return !right.Next(out _);
    }

    internal int PathHashCode()
    {
        var hash = new HashCode();
        var components = new Components(_parts[.._count], Length);
        while (components.Next(out var part))
            hash.Add(string.GetHashCode(part, StringComparison.Ordinal));
        return hash.ToHashCode();
    }

    // Equality and hashing must ignore how callers grouped components across calls.
    private ref struct Components(ReadOnlySpan<string> parts, int length)
    {
        private ReadOnlySpan<string> _parts = parts.Length == 1 ? default : parts;
        private ReadOnlySpan<char> _remaining = parts.Length == 1 ? parts[0].AsSpan()[^length..] : default;

        internal bool Next(out ReadOnlySpan<char> component)
        {
            if (_remaining.IsEmpty)
            {
                if (_parts.IsEmpty)
                {
                    component = default;
                    return false;
                }
                _remaining = _parts[0];
                _parts = _parts[1..];
            }
            int slash = _remaining.IndexOf('/');
            component = slash < 0 ? _remaining : _remaining[..slash];
            _remaining = slash < 0 ? default : _remaining[(slash + 1)..];
            return true;
        }
    }
}
