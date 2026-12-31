using Sa.Data.S3;
using Sa.HybridFileStorage.Domain;
using Sa.HybridFileStorage.Providers;
using System.Net.Http.Headers;

namespace Sa.HybridFileStorage.S3;

internal sealed partial class S3FileStorage
{
    bool IAccessTransfer.SupportsRoute(IFileStorage destination)
        => client is IS3ObjectTransfers from && destination is S3FileStorage { Client: IS3ObjectTransfers to }
            && from.Endpoint == to.Endpoint;

    private static string SourceTag(FileMetadata expected)
    {
        if (!EntityTagHeaderValue.TryParse(expected.ETag, out var tag) || tag.IsWeak || tag.Tag == "*")
            throw new NotSupportedException("S3 access transfers require a strong source ETag.");
        return tag.Tag;
    }

    async Task<StorageResult?> IAccessTransfer.TryTransferAsync(FileId source, IFileStorage destination,
        UploadFileInput input, FileMetadata expected, TransferGuard guard, CancellationToken ct)
    {
        if (guard.Move)
        {
            EnsureWritable();
            if (!_conditionalDelete) throw new NotSupportedException("Moving requires S3 conditional DELETE support.");
        }
        var from = (IS3ObjectTransfers)client;
        var target = (S3FileStorage)destination;
        target.EnsureWritable();
        var to = (IS3ObjectTransfers)target.Client;
        string original = ObjectKey(source);
        string key = input.Address?.ToString() ?? FormattableString.Invariant($"{target.Basket}/{input.TenantId}/{input.FileName}");
        var id = input.Address is { } address ? FileId.FromPath(target, address) : FileId.Parse(target._schemePrefix + key, FileIdFormat.WithoutTimestamp);
        string tag = SourceTag(expected);
        var conditions = new S3CopyConditions(from.Bucket, input.Mode == FileWriteMode.CreateNew, guard.Check, guard.Progress);
        await target.EnsureBucketAsync(ct).ConfigureAwait(false);
        await CopyAsync(from, to, original, key,
            new(expected.Length, expected.ContentType, tag, expected.LastModifiedAt), conditions, ct).ConfigureAwait(false);
        return new StorageResult { Id = id, UploadedAt = target._timeProvider.GetUtcNow() };
    }

    private static async Task CopyAsync(IS3ObjectTransfers from, IS3ObjectTransfers to, string original, string key,
        S3ObjectMetadata metadata, S3CopyConditions? conditions, CancellationToken ct)
    {
        try
        {
            await to.CopyObjectAsync(original, key, metadata, conditions, ct).ConfigureAwait(false);
        }
        catch (S3DestinationExistsException)
        {
            // CopyObject can return 412 for either condition. Never rename/skip a stale source.
            if (metadata.ETag is { } tag && (await from.HeadObjectAsync(original, ct).ConfigureAwait(false))?.ETag != tag)
                throw new IOException("The S3 source changed.");
            throw StorageConflict.AlreadyExists();
        }
    }

    Task IConditionalSourceDelete.DeleteOriginalAsync(FileId source, FileMetadata expected, CancellationToken ct)
        => ((IS3ObjectTransfers)client).DeleteMatchingAsync(ObjectKey(source), SourceTag(expected), ct);
}
