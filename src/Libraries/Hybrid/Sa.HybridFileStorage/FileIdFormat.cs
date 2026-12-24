namespace Sa.HybridFileStorage;

/// <summary>
/// The layout of a file ID's path, used by
/// <see cref="FileIdParser.TryParse(string, FileIdFormat, out string, out int, out long, out string)"/>
/// to read a file ID without guessing.
/// </summary>
public enum FileIdFormat
{
    /// <summary>
    /// Default to a stable key. Numeric directory names are preserved.
    /// </summary>
    Auto = 0,

    /// <summary>
    /// <c>{basket}/{tenantId}/{timestamp}/{fileName}</c> — legacy PostgreSQL layout.
    /// The file ID is not parsed when the timestamp segment is missing or not a number.
    /// </summary>
    WithTimestamp = 1,

    /// <summary>
    /// <c>{basket}/{tenantId}/{fileName}</c> — the layout of the built-in
    /// providers. Everything after the tenant segment is the file name, even when it contains
    /// numeric directories.
    /// </summary>
    WithoutTimestamp = 2,
}
