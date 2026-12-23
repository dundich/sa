namespace Sa.HybridFileStorage.Domain;

/// <summary>
/// Represents input metadata for a file upload operation.
/// </summary>
public sealed record UploadFileInput
{
    /// <summary>
    /// Gets or sets the tenant identifier associated with the file. Defaults to 0.
    /// </summary>
    public int TenantId { get; init; }

    /// <summary>
    /// Gets or sets the file name. Defaults to an empty string.
    /// </summary>
    public string FileName { get; init; } = string.Empty;

    /// <summary>Controls retries after provider failures. Vetoed providers are skipped.</summary>
    public FailoverMode Failover { get; init; } = FailoverMode.OnAnyError;

    internal bool CanFailOver(Exception error) => Failover switch
    {
        FailoverMode.OnAnyError => true,
        FailoverMode.OnTransientError => IsTransient(error),
        _ => false
    };

    private static bool IsTransient(Exception error) => error switch
    {
        TimeoutException => true,
        System.Data.Common.DbException db => db.IsTransient,
        HttpRequestException http => http.StatusCode is null or System.Net.HttpStatusCode.RequestTimeout
            or System.Net.HttpStatusCode.TooManyRequests or >= System.Net.HttpStatusCode.InternalServerError,
        _ => false
    };

    /// <summary>
    /// Gets a default (empty) <see cref="UploadFileInput"/> instance.
    /// </summary>
    public static UploadFileInput Empty { get; } = new();

    /// <summary>
    /// Validates the input metadata. Throws <see cref="ArgumentException"/> if validation fails.
    /// </summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(FileName))
            throw new ArgumentException("File name cannot be null or empty.", nameof(FileName));

        if (TenantId < 0)
            throw new ArgumentException("TenantId must be greater than or equal to 0.", nameof(TenantId));
    }
}
