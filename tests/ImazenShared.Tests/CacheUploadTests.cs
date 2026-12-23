using Imazen.Abstractions.BlobCache;
using Imazen.Abstractions.Blobs;
using Imazen.Abstractions.Logging;
using Imazen.Abstractions.Resulting;
using Imazen.Routing.Promises.Pipelines;
using Moq;

namespace Imazen.Tests;

public class CacheUploadTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UploadOwnsBlobUntilWriteCompletes(bool inline)
    {
        var ct = TestContext.Current.CancellationToken;
        var started = new TaskCompletionSource<IBlobWrapper>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource<CodeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cache = new Mock<IBlobCache>();
        cache.Setup(c => c.CacheFetch(It.IsAny<IBlobCacheRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(BlobCacheFetchFailure.MissResult(cache.Object, null));
        cache.Setup(c => c.CachePut(It.IsAny<ICacheEventDetails>(), It.IsAny<CancellationToken>()))
            .Returns((ICacheEventDetails e, CancellationToken _) =>
            {
                started.SetResult(e.Result!.Unwrap());
                return finish.Task;
            });

        using var source = new BlobWrapper(null, new MemoryBlob(new byte[1], Mock.Of<IBlobAttributes>(), TimeSpan.Zero));
        var options = BlobCachingTestHarnessOptions.TestSingleCacheSync(cache.Object,
            (_, _) => new ValueTask<CodeResult<IBlobWrapper>>(CodeResult<IBlobWrapper>.Ok(source.ForkReference())),
            Mock.Of<IReLogger>()) with
        {
            DelayRequestUntilUploadsComplete = inline,
            MaxUploadQueueBytes = inline ? null : 1024 * 1024
        };
        var harness = new BlobCachingTestHarness(options);
        var first = harness.RequestBlobWrapper("/image", cancellationToken: ct);
        IBlobWrapper upload;
        try
        {
            upload = await started.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.True(upload.IsReusable);
            if (!inline)
            {
                using var second = (await harness.RequestBlobWrapper("/image", cancellationToken: ct)).Unwrap();
                Assert.True(second.IsReusable);
                cache.Verify(c => c.CacheFetch(It.IsAny<IBlobCacheRequest>(), It.IsAny<CancellationToken>()), Times.Once);
            }
        }
        finally
        {
            finish.SetResult(CodeResult.Ok());
            using var response = (await first).Unwrap();
            await harness.StopAsync(ct);
        }
        Assert.Throws<ObjectDisposedException>(() => upload.ForkReference());
    }
}
