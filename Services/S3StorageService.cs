using System.Net;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;

namespace Picme.Services;

public sealed class S3StorageService : IStorageService, IDisposable
{
    private readonly AmazonS3Client _client;
    private readonly string _bucketName;

    public S3StorageService(S3StorageOptions options)
    {
        _bucketName = options.BucketName;

        var s3Config = new AmazonS3Config
        {
            ServiceURL = options.Endpoint,
            AuthenticationRegion = options.Region,
            ForcePathStyle = options.ForcePathStyle,
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED
        };

        var credentials = new BasicAWSCredentials(options.AccessKeyId, options.SecretAccessKey);
        _client = new AmazonS3Client(credentials, s3Config);
    }

    public async Task<string> SaveOriginalAsync(
        string chargedUserId,
        Guid albumId,
        Guid photoId,
        string extension,
        Stream content,
        CancellationToken ct = default)
    {
        var safeExt = extension.StartsWith('.') ? extension.ToLowerInvariant() : $".{extension.ToLowerInvariant()}";
        var key = $"originals/users/{SanitizeSegment(chargedUserId)}/{albumId:N}/{photoId:N}{safeExt}";

        if (content.CanSeek)
            content.Position = 0;

        var request = new PutObjectRequest
        {
            BucketName = _bucketName,
            Key = key,
            InputStream = content,
            AutoCloseStream = false,
            ContentType = ResolveContentType(safeExt),
            UseChunkEncoding = false
        };

        await _client.PutObjectAsync(request, ct);
        return key;
    }

    public async Task<string> SaveThumbnailAsync(
        Guid albumId,
        Guid photoId,
        Stream imageContent,
        CancellationToken ct = default)
    {
        var key = $"thumbs/{albumId:N}/{photoId:N}.jpg";
        await using var thumbStream = await ThumbnailGenerator.CreateThumbnailJpegAsync(imageContent, ct);

        var request = new PutObjectRequest
        {
            BucketName = _bucketName,
            Key = key,
            InputStream = thumbStream,
            AutoCloseStream = false,
            ContentType = "image/jpeg",
            UseChunkEncoding = false
        };

        await _client.PutObjectAsync(request, ct);
        return key;
    }

    public Task<Stream?> OpenOriginalReadAsync(string storageKey, CancellationToken ct = default)
        => OpenReadCoreAsync(storageKey, ct);

    public Task<Stream?> OpenThumbnailReadAsync(string thumbnailKey, CancellationToken ct = default)
        => OpenReadCoreAsync(thumbnailKey, ct);

    public Task DeleteOriginalAsync(string storageKey, CancellationToken ct = default)
        => DeleteCoreAsync(storageKey, ct);

    public Task DeleteThumbnailAsync(string thumbnailKey, CancellationToken ct = default)
        => DeleteCoreAsync(thumbnailKey, ct);

    private async Task<Stream?> OpenReadCoreAsync(string key, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(key))
            return null;

        try
        {
            var response = await _client.GetObjectAsync(new GetObjectRequest
            {
                BucketName = _bucketName,
                Key = key
            }, ct);

            return new ResponseOwningStream(response);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound ||
                                           string.Equals(ex.ErrorCode, "NoSuchKey", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
    }

    private async Task DeleteCoreAsync(string key, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(key))
            return;

        try
        {
            await _client.DeleteObjectAsync(_bucketName, key, ct);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound ||
                                           string.Equals(ex.ErrorCode, "NoSuchKey", StringComparison.OrdinalIgnoreCase))
        {
            // Already absent
        }
    }

    private static string ResolveContentType(string ext) => ext switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".png" => "image/png",
        ".webp" => "image/webp",
        _ => "application/octet-stream"
    };

    private static string SanitizeSegment(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(value.Where(c => !invalid.Contains(c) && c != '.' && c != '/' && c != '\\').ToArray());
        return string.IsNullOrEmpty(cleaned) ? "user" : cleaned;
    }

    public void Dispose()
    {
        _client.Dispose();
    }

    private sealed class ResponseOwningStream : Stream
    {
        private readonly GetObjectResponse _response;
        private readonly Stream _inner;
        private int _disposed;

        public ResponseOwningStream(GetObjectResponse response)
        {
            _response = response;
            _inner = response.ResponseStream;
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _inner.Length;
        public override long Position
        {
            get => _inner.Position;
            set => throw new NotSupportedException();
        }

        public override void Flush() => _inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => _inner.Read(buffer);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => _inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => _inner.ReadAsync(buffer, cancellationToken);
        public override void CopyTo(Stream destination, int bufferSize) => _inner.CopyTo(destination, bufferSize);
        public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
            => _inner.CopyToAsync(destination, bufferSize, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _inner.Dispose();
                _response.Dispose();
            }
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                await _inner.DisposeAsync();
                _response.Dispose();
            }
            await base.DisposeAsync();
        }
    }
}
