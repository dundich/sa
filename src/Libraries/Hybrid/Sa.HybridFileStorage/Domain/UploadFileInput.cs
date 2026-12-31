namespace Sa.HybridFileStorage.Domain;

/// <summary>
/// Represents input metadata for a file upload operation.
/// </summary>
public sealed record UploadFileInput
{
    /// <summary>Optional UTC expiration, eligible for scheduled cleanup.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }
    /// <summary>Optional JSON metadata. Provider must support the requested write.</summary>
    public string? MetadataJson { get; init; }
    /// <summary>Explicitly bypass the basket default lifetime.</summary>
    public bool NeverExpire { get; init; }
    /// <summary>Require the current ETag for a conditional overwrite.</summary>
    public string? IfMatch { get; init; }
    internal bool RequiresAttributes => ExpiresAt != null || NeverExpire || IfMatch != null || MetadataJson != null;

    private readonly int? _tenantId;
    internal bool HasTenantId => _tenantId.HasValue;

    /// <summary>
    /// Defaults to the facade's tenant when omitted, or zero without a tenant policy.
    /// </summary>
    public int TenantId
    {
        get => _tenantId ?? 0;
        init
        {
            if (Address is { } address && address.TenantId != value)
            {
                _fileName = address.Path;
                Address = null;
            }
            _tenantId = value;
        }
    }

    /// <summary>
    /// Gets or sets the file name. Defaults to an empty string.
    /// </summary>
    public string FileName
    {
        get => _fileName ?? Address?.Path ?? string.Empty;
        init
        {
            _fileName = value;
            Address = null;
        }
    }

    private readonly string? _fileName;

    /// <summary>Validated path for reference uploads. Absent for raw inputs or renamed files.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public FilePath? Address { get; internal init; }

    /// <summary>Collision policy for the selected provider.</summary>
    public FileWriteMode Mode { get; init; }

    /// <summary>Optional media type used for S3 uploads.</summary>
    public string? ContentType { get; init; }

    /// <summary>Use the explicit media type or infer it from the file extension, falling back to application/octet-stream.</summary>
    public string ResolveContentType() => ContentType ?? Sa.Classes.MimeTypeMap.FromPath(
        Address is { } address ? address.PathSpan : FileName.AsSpan());

    /// <summary>Resolves a unique name once before dispatching to providers.</summary>
    public UploadFileInput Prepare()
    {
        if (Mode != FileWriteMode.CreateUnique) return this;
        Validate();
        string extension = Path.GetExtension(FileName);
        return this with
        {
            FileName = $"{FileName[..^extension.Length]}-{Guid.NewGuid():N}{extension}",
            Mode = FileWriteMode.Overwrite
        };
    }

    /// <summary>Controls retries after provider failures. Vetoed providers are skipped.</summary>
    public FailoverMode Failover { get; init; } = FailoverMode.OnAnyError;

    internal bool CanFailOver(Exception error) => Mode != FileWriteMode.CreateNew && Failover switch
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
        if (NeverExpire && ExpiresAt != null) throw new ArgumentException("Conflicting expiration options.");
        if (IfMatch != null && (string.IsNullOrWhiteSpace(IfMatch) || Mode != FileWriteMode.Overwrite))
            throw new ArgumentException("IfMatch requires an overwrite and a non-empty ETag.");
        if (!Enum.IsDefined(Mode) || !Enum.IsDefined(Failover))
            throw new ArgumentException("Unknown write mode or failover policy.");

        if (ContentType is not null && !System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(ContentType, out _))
            throw new ArgumentException("Invalid media type.", nameof(ContentType));

        if (Address is null && string.IsNullOrWhiteSpace(FileName))
            throw new ArgumentException("File name cannot be null or empty.", nameof(FileName));

        if (TenantId < 0)
            throw new ArgumentException("TenantId must be greater than or equal to 0.", nameof(TenantId));
    }
}
