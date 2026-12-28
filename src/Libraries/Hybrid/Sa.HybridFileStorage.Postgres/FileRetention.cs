namespace Sa.HybridFileStorage.Postgres;

/// <summary>UTC expiry period used for physical placement of indexed files.</summary>
public enum FilePartitionPeriod
{
    /// <summary>Plain table, batched deletion.</summary>
    None,
    /// <summary>One shared partition per UTC day.</summary>
    Day,
    /// <summary>One shared partition per UTC month.</summary>
    Month
}

/// <summary>Lifetime from the latest content write. Set either days or calendar months. Zero keeps indefinitely.</summary>
public sealed record FileRetention
{
    /// <summary>Number of 24-hour days.</summary>
    public int Days { get; set; }
    /// <summary>Number of calendar months, e.g. 36 for three years.</summary>
    public int Months { get; set; }

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegative(Days);
        ArgumentOutOfRangeException.ThrowIfNegative(Months);
        if (Days > 0 && Months > 0) throw new ArgumentException("Choose either days or months.");
        _ = Deadline(DateTimeOffset.UnixEpoch);
    }

    internal DateTimeOffset? Deadline(DateTimeOffset now)
        => Days > 0 ? now.AddDays(Days) : Months > 0 ? now.AddMonths(Months) : null;
}
