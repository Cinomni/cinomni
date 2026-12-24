using Cinomni.Host.Operations;

namespace Cinomni.Host.Tests;

/// <summary>
/// The write check behind the setup checklist: a write that never returns, as on a stale network mount,
/// must not hold a request, a lock or a thread, and the answer must arrive once the write does.
/// </summary>
public sealed class WritableProbeTests
{
    [Fact]
    public async Task A_write_that_does_not_return_leaves_the_request_with_no_answer_and_holds_nothing()
    {
        using var release = new ManualResetEventSlim(false);
        var writes = 0;
        var probe = new WritableProbe(TimeProvider.System)
        {
            WaitFor = TimeSpan.FromMilliseconds(50),
            Write = _ =>
            {
                Interlocked.Increment(ref writes);
                release.Wait(TimeSpan.FromSeconds(30));
                return true;
            },
        };

        Assert.Null(await probe.IsWritableAsync("/volume", CancellationToken.None));

        // Every later request is answered too, without starting a second write behind the first.
        var others = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => probe.IsWritableAsync("/volume", CancellationToken.None)));
        Assert.All(others, answer => Assert.Null(answer));
        Assert.Equal(1, writes);

        release.Set();
        var answer = await WaitForAnswerAsync(probe, "/volume");
        Assert.True(answer);
    }

    [Fact]
    public async Task A_quick_write_is_answered_at_once_and_remembered()
    {
        var writes = 0;
        var probe = new WritableProbe(TimeProvider.System)
        {
            Write = _ =>
            {
                Interlocked.Increment(ref writes);
                return false;
            },
        };

        Assert.False(await probe.IsWritableAsync("/volume", CancellationToken.None));
        Assert.False(await probe.IsWritableAsync("/volume", CancellationToken.None));
        Assert.Equal(1, writes);
    }

    private static async Task<bool?> WaitForAnswerAsync(WritableProbe probe, string directory)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            if (await probe.IsWritableAsync(directory, CancellationToken.None) is { } answer)
            {
                return answer;
            }

            await Task.Delay(50);
        }

        return null;
    }
}
