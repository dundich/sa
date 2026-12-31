using Sa.HybridFileStorage.Domain;

namespace Sa.HybridFileStorage.Interceptors;


internal sealed class InterceptorContainer : IInterceptorContainer
{
    internal bool Empty => _uploadInterceptors.Count + _downloadInterceptors.Count + _deleteInterceptors.Count == 0;
    private readonly List<IUploadInterceptor> _uploadInterceptors = [];
    private readonly List<IDownloadInterceptor> _downloadInterceptors = [];
    private readonly List<IDeleteInterceptor> _deleteInterceptors = [];

    public IInterceptorContainer AddUploadInterceptor(IUploadInterceptor interceptor)
    {
        _uploadInterceptors.Add(interceptor);
        return this;
    }

    public IInterceptorContainer AddDownloadInterceptor(IDownloadInterceptor interceptor)
    {
        _downloadInterceptors.Add(interceptor);
        return this;
    }

    public IInterceptorContainer AddDeleteInterceptor(IDeleteInterceptor interceptor)
    {
        _deleteInterceptors.Add(interceptor);
        return this;
    }

    public async Task<bool> ExecuteBeforeUploadAsync(
        IFileStorage storage,
        UploadFileInput input,
        Stream fileStream,
        CancellationToken cancellationToken)
    {
        foreach (var interceptor in _uploadInterceptors)
        {
            if (!await interceptor.CanUploadAsync(storage, input, fileStream, cancellationToken).ConfigureAwait(false))
            {
                return false;
            }
        }
        return true;
    }

    public async Task ExecuteAfterUploadAsync(
        IFileStorage storage,
        StorageResult result,
        CancellationToken cancellationToken)
    {
        foreach (var interceptor in _uploadInterceptors)
        {
            await interceptor.AfterUploadAsync(storage, result, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task ExecuteOnUploadErrorAsync(
        IFileStorage storage,
        Exception exception,
        CancellationToken cancellationToken)
    {
        foreach (var interceptor in _uploadInterceptors)
        {
            await interceptor.OnUploadErrorAsync(storage, exception, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<bool> ExecuteBeforeDownloadAsync(
        IFileStorage storage,
        FileId fileId,
        Func<Stream, CancellationToken, Task> loadStream,
        CancellationToken cancellationToken)
    {
        foreach (var interceptor in _downloadInterceptors)
        {
            if (!await interceptor.CanDownloadAsync(storage, fileId.ToString(), loadStream, cancellationToken).ConfigureAwait(false))
            {
                return false;
            }
        }
        return true;
    }

    public async Task ExecuteAfterDownloadAsync(
        IFileStorage storage,
        FileId fileId,
        bool success,
        CancellationToken cancellationToken)
    {
        foreach (var interceptor in _downloadInterceptors)
        {
            await interceptor.AfterDownloadAsync(storage, fileId.ToString(), success, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task ExecuteOnDownloadErrorAsync(
        IFileStorage storage,
        FileId fileId,
        Exception exception,
        CancellationToken cancellationToken)
    {
        foreach (var interceptor in _downloadInterceptors)
        {
            await interceptor.OnDownloadErrorAsync(storage, fileId.ToString(), exception, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<bool> ExecuteBeforeDeleteAsync(
        IFileStorage storage,
        FileId fileId,
        CancellationToken cancellationToken)
    {
        foreach (var interceptor in _deleteInterceptors)
        {
            if (!await interceptor.CanDeleteAsync(storage, fileId.ToString(), cancellationToken).ConfigureAwait(false))
            {
                return false;
            }
        }
        return true;
    }

    public async Task ExecuteAfterDeleteAsync(
        IFileStorage storage,
        FileId fileId,
        bool success,
        CancellationToken cancellationToken)
    {
        foreach (var interceptor in _deleteInterceptors)
        {
            await interceptor.AfterDeleteAsync(storage, fileId.ToString(), success, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task ExecuteOnDeleteErrorAsync(
        IFileStorage storage,
        FileId fileId,
        Exception exception,
        CancellationToken cancellationToken)
    {
        foreach (var interceptor in _deleteInterceptors)
        {
            await interceptor.OnDeleteErrorAsync(storage, fileId.ToString(), exception, cancellationToken).ConfigureAwait(false);
        }
    }
}
