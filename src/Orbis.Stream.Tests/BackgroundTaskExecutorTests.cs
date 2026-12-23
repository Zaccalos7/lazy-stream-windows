using Microsoft.Extensions.Logging.Abstractions;
using Orbis.Stream.Core.Services;

namespace Orbis.Stream.Tests;

public sealed class BackgroundTaskExecutorTests
{
    [Fact]
    public async Task IdleExecutorCanShutDownWithoutStartingWorkers()
    {
        var executor = new BackgroundTaskExecutor(NullLogger<BackgroundTaskExecutor>.Instance);
        Assert.Equal(0, executor.ActiveWorkerCount);
        await executor.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => executor.Execute(() => { }));
    }

    [Fact]
    public async Task FirstSubmissionStartsWorkersAndRunsTheTask()
    {
        await using var executor = new BackgroundTaskExecutor(NullLogger<BackgroundTaskExecutor>.Instance);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        executor.Execute(done.SetResult);
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.InRange(executor.ActiveWorkerCount, 3, 6);
    }
}
