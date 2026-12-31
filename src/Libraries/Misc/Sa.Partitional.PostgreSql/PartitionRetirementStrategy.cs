namespace Sa.Partitional.PostgreSql;

/// <summary>How unguarded DropAfter ranges are removed.</summary>
public enum PartitionRetirementStrategy
{
    /// <summary>Lock, verify and drop in a single transaction.</summary>
    Drop = 0,

    /// <summary>Detach concurrently, then drop the verified standalone table after a delay.</summary>
    DetachConcurrently = 1
}
