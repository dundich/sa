using System.Buffers;

namespace Sa.Outbox.Delivery;

/// <summary>
/// <see cref="IMemoryOwner{T}"/> decorator that clears the rented array before handing it back
/// to the pool.
/// <para>
/// Without this, the pooled array keeps references to the contexts of the last delivered batch —
/// and through them to the message payloads and exceptions — until the very same slots happen to
/// be overwritten. The tail region <c>[batchSize..rented)</c> is never written at all, so it
/// would retain whatever the previous rental left there. Both effects pin whole batches in
/// memory for as long as the pool entry stays idle.
/// </para>
/// </summary>
internal sealed class ClearingMemoryOwner<T>(IMemoryOwner<T> inner) : IMemoryOwner<T>
{
    public Memory<T> Memory => inner.Memory;

    public void Dispose()
    {
        // Span.Clear() covers exactly the rented region, whether or not it is backed by a
        // larger array with a non-zero offset.
        inner.Memory.Span.Clear();

        inner.Dispose();
    }
}
