namespace Sa.Utils.WorkQueue;

internal static class QueueTimeout
{
    internal static readonly TimeSpan Maximum = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    internal static bool IsValid(TimeSpan timeout) => timeout > TimeSpan.Zero && timeout <= Maximum;
}
