using System.Threading.Channels;

namespace Picme.Services;

public interface IFaceIndexingQueue
{
    ValueTask EnqueueAsync(Guid photoId, CancellationToken ct = default);
    IAsyncEnumerable<Guid> DequeueAllAsync(CancellationToken ct);
}

public sealed class FaceIndexingQueue : IFaceIndexingQueue
{
    private readonly Channel<Guid> _channel = Channel.CreateUnbounded<Guid>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false
    });

    public ValueTask EnqueueAsync(Guid photoId, CancellationToken ct = default)
        => _channel.Writer.WriteAsync(photoId, ct);

    public IAsyncEnumerable<Guid> DequeueAllAsync(CancellationToken ct)
        => _channel.Reader.ReadAllAsync(ct);
}
