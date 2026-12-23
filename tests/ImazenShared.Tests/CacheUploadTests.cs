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

    [Fact]
    public async Task StopAsync_CancelsSlowUploadsImmediately_ForFastShutdown()
    {
        var ct = TestContext.Current.CancellationToken;
        var started = new TaskCompletionSource<IBlobWrapper>(TaskCreationOptions.RunContinuationsAsynchronously);
        var uploadCanceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cache = new Mock<IBlobCache>();
        cache.Setup(c => c.UniqueName).Returns("slow-remote");
        cache.Setup(c => c.CacheFetch(It.IsAny<IBlobCacheRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(BlobCacheFetchFailure.MissResult(cache.Object, null));
        cache.Setup(c => c.CachePut(It.IsAny<ICacheEventDetails>(), It.IsAny<CancellationToken>()))
            .Returns(async (ICacheEventDetails e, CancellationToken putCt) =>
            {
                started.TrySetResult(e.Result!.Unwrap());
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), putCt);
                    return CodeResult.Ok();
                }
                catch (OperationCanceledException) when (putCt.IsCancellationRequested)
                {
                    uploadCanceled.TrySetResult(true);
                    throw;
                }
            });

        using var source = new BlobWrapper(null, new MemoryBlob(new byte[16], Mock.Of<IBlobAttributes>(), TimeSpan.Zero));
        var logger = new Mock<IReLogger>();
        var options = BlobCachingTestHarnessOptions.TestSingleCacheSync(cache.Object,
            (_, _) => new ValueTask<CodeResult<IBlobWrapper>>(CodeResult<IBlobWrapper>.Ok(source.ForkReference())),
            logger.Object) with
        {
            DelayRequestUntilUploadsComplete = false,
            MaxUploadQueueBytes = 1024 * 1024
        };
        var harness = new BlobCachingTestHarness(options);

        using var response = (await harness.RequestBlobWrapper("/slow-image", cancellationToken: ct)).Unwrap();
        var uploadBlob = await started.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await harness.StopAsync(stopCts.Token);

        Assert.True(await uploadCanceled.Task.WaitAsync(TimeSpan.FromSeconds(2), ct));
        Assert.Throws<ObjectDisposedException>(() => uploadBlob.ForkReference());
    }
}
