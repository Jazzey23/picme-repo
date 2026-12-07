using System.Threading.Channels;

namespace Picme.Services;

public interface IFaceIndexingQueue
{
    ValueTask EnqueueAsync(Guid photoId, CancellationToken ct = default);
    IAsyncEnumerable<Guid> DequeueAllAsync(CancellationToken ct);
}

public sealed class FaceIndexingQueue : IFaceIndexingQueue
{
    private readonly Channel<Guid> _channel = Channel.CreateBounded<Guid>(new BoundedChannelOptions(10_000)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.Wait
    });

    public ValueTask EnqueueAsync(Guid photoId, CancellationToken ct = default)
        => _channel.Writer.WriteAsync(photoId, ct);

    public IAsyncEnumerable<Guid> DequeueAllAsync(CancellationToken ct)
        => _channel.Reader.ReadAllAsync(ct);
}
