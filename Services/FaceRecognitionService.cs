using FaceAiSharp;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace Picme.Services;

public sealed class FaceRecognitionService : IDisposable
{
    private readonly ILogger<FaceRecognitionService> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private IFaceDetectorWithLandmarks? _detector;
    private IFaceEmbeddingsGenerator? _embeddings;
    private bool _warmedUp;

    public FaceRecognitionService(ILogger<FaceRecognitionService> logger)
    {
        _logger = logger;
    }

    public async Task WarmupAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            EnsureInitialized();
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<List<(float[] Embedding, float Confidence)>> ExtractAsync(Stream imageStream, CancellationToken ct = default)
    {
        MemoryStream? buffered = null;
        try
        {
            Stream workingStream = imageStream;
            if (!imageStream.CanSeek)
            {
                buffered = new MemoryStream();
                await imageStream.CopyToAsync(buffered, ct);
                buffered.Position = 0;
                workingStream = buffered;
            }
            else
            {
                workingStream.Position = 0;
            }

            await ImageSafety.EnsureValidDimensionsAsync(workingStream, ct);
            using var image = await Image.LoadAsync<Rgb24>(workingStream, ct);

            image.Mutate(x =>
            {
                x.AutoOrient();
                if (image.Width > 1280 || image.Height > 1280)
                {
                    x.Resize(new ResizeOptions
                    {
                        Mode = ResizeMode.Max,
                        Size = new Size(1280, 1280)
                    });
                }
            });

            await _lock.WaitAsync(ct);
            try
            {
                EnsureInitialized();
                var faces = _detector!.DetectFaces(image);
                var results = new List<(float[] Embedding, float Confidence)>(faces.Count);

                foreach (var face in faces)
                {
                    if (face.Landmarks is null || face.Landmarks.Count == 0)
                        continue;

                    using var aligned = image.Clone();
                    _embeddings!.AlignFaceUsingLandmarks(aligned, face.Landmarks);
                    var embedding = _embeddings.GenerateEmbedding(aligned);
                    results.Add((embedding, face.Confidence ?? 0f));
                }

                return results;
            }
            finally
            {
                _lock.Release();
            }
        }
        finally
        {
            if (buffered is not null)
                await buffered.DisposeAsync();
        }
    }

    private void EnsureInitialized()
    {
        if (_warmedUp) return;
        _detector ??= FaceAiSharpBundleFactory.CreateFaceDetectorWithLandmarks();
        _embeddings ??= FaceAiSharpBundleFactory.CreateFaceEmbeddingsGenerator();
        _warmedUp = true;
        _logger.LogInformation("Face models loaded");
    }

    public void Dispose()
    {
        if (_detector is IDisposable d) d.Dispose();
        if (_embeddings is IDisposable e) e.Dispose();
        _lock.Dispose();
    }
}
