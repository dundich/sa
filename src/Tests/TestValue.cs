using System.Diagnostics.CodeAnalysis;

namespace Sa.Testing;

/// <summary>Assertions for values produced by fixtures and deliberate invalid inputs for guard tests.</summary>
internal static class TestValue
{
    internal static T Required<T>([NotNull] T? value) where T : class
    {
        Assert.NotNull(value);
        return value;
    }

    internal static T Required<T>([NotNull] T? value) where T : struct
    {
        Assert.True(value.HasValue);
        return value.Value;
    }

    // Negative tests intentionally violate non-nullable parameter contracts to check runtime guards.
    internal static T Null<T>() where T : class => null!;
}
