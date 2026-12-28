using Noah.Cli;

namespace Noah.Core.Tests;

public class SmoothStreamBufferTests
{
    [Fact]
    public void EnqueueAndDequeueAdaptive_PacesSingleCharactersWhenBufferIsSmall()
    {
        var buffer = new SmoothStreamBuffer();
        Assert.False(buffer.HasPending);
        Assert.Equal(0, buffer.PendingCount);

        buffer.Enqueue("Hi");
        Assert.True(buffer.HasPending);
        Assert.Equal(2, buffer.PendingCount);

        var first = buffer.DequeueAdaptive();
        Assert.Equal("H", first);
        Assert.True(buffer.HasPending);

        var second = buffer.DequeueAdaptive();
        Assert.Equal("i", second);
        Assert.False(buffer.HasPending);
        Assert.Equal(0, buffer.PendingCount);
    }

    [Fact]
    public void DequeueAdaptive_ScalesUpWhenBufferIsLarge()
    {
        var buffer = new SmoothStreamBuffer();
        var largeText = new string('A', 80);
        buffer.Enqueue(largeText);

        var chunk = buffer.DequeueAdaptive();
        // At length 80, adaptive count is Math.Clamp(80/8, 4, 32) = 10
        Assert.True(chunk.Length >= 4);
        Assert.True(chunk.Length <= 32);

        var drained = chunk;
        while (buffer.HasPending)
        {
            drained += buffer.DequeueAdaptive();
        }

        Assert.Equal(largeText, drained);
    }

    [Fact]
    public void Flush_DrainsEntireBufferImmediately()
    {
        var buffer = new SmoothStreamBuffer();
        buffer.Enqueue("Immediate response text");

        Assert.True(buffer.HasPending);
        var flushed = buffer.Flush();

        Assert.Equal("Immediate response text", flushed);
        Assert.False(buffer.HasPending);
        Assert.Equal(0, buffer.PendingCount);
        Assert.Equal(string.Empty, buffer.Flush());
    }

    [Fact]
    public void Clear_EmptiesBuffer()
    {
        var buffer = new SmoothStreamBuffer();
        buffer.Enqueue("Discarded text");

        buffer.Clear();

        Assert.False(buffer.HasPending);
        Assert.Equal(0, buffer.PendingCount);
        Assert.Equal(string.Empty, buffer.DequeueAdaptive());
    }

    [Fact]
    public async Task ConcurrentEnqueueAndDequeue_ThreadSafe()
    {
        var buffer = new SmoothStreamBuffer();
        var iterations = 500;
        var collected = new List<string>();
        var lockCollected = new object();

        var producer = Task.Run(() =>
        {
            for (var i = 0; i < iterations; i++)
            {
                buffer.Enqueue("X");
            }
        });

        var consumer = Task.Run(async () =>
        {
            while (producer.Status is not (TaskStatus.RanToCompletion or TaskStatus.Faulted) || buffer.HasPending)
            {
                var chunk = buffer.DequeueAdaptive();
                if (!string.IsNullOrEmpty(chunk))
                {
                    lock (lockCollected) collected.Add(chunk);
                }
                else
                {
                    await Task.Yield();
                }
            }
        });

        await Task.WhenAll(producer, consumer);
        var totalLength = string.Concat(collected).Length;
        Assert.Equal(iterations, totalLength);
    }
}
