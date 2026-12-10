namespace Cinomni.Downloads.Usenet;

/// <summary>
/// Who may run a finishing step on a Usenet download, and how an operator stops one. A step (verify,
/// repair, unpack) can run for hours; pausing or removing the download must not wait for it, and must
/// never delete files under a program that is still writing them. So the step runs under a token this
/// gate owns: a pause or a removal first holds the download, which cancels its running step (the
/// program's process tree is killed) and waits for the step to have cleaned up, and no new step starts
/// on a held download until the hold is let go, after the pause or the removal is recorded.
/// </summary>
public sealed class UsenetStepGate
{
    /// <summary>How long a hold waits for a running step to stop before going ahead anyway.</summary>
    public static readonly TimeSpan StopWait = TimeSpan.FromSeconds(60);

    private readonly object sync = new();
    private readonly Dictionary<Guid, int> holds = [];
    private Running? running;

    /// <summary>
    /// Starts a step on <paramref name="taskId"/>, or returns null when the download is held. The step's
    /// token is cancelled by the host stopping or by a hold.
    /// </summary>
    public Step? TryBegin(Guid taskId, CancellationToken stoppingToken)
    {
        lock (sync)
        {
            if (holds.ContainsKey(taskId) || running is not null)
            {
                return null;
            }

            var current = new Running(taskId, CancellationTokenSource.CreateLinkedTokenSource(stoppingToken));
            running = current;
            return new Step(this, current);
        }
    }

    /// <summary>Whether <paramref name="taskId"/> is held: a step that is about to start on it must not.</summary>
    public bool IsHeld(Guid taskId)
    {
        lock (sync)
        {
            return holds.ContainsKey(taskId);
        }
    }

    /// <summary>
    /// Holds <paramref name="taskId"/>: stops its running step, waits for that step to finish its own
    /// clean-up, and keeps any new one from starting until the returned hold is disposed.
    /// </summary>
    public async Task<IDisposable> HoldAsync(Guid taskId, CancellationToken cancellationToken)
    {
        Task? stopped = null;
        lock (sync)
        {
            holds[taskId] = holds.GetValueOrDefault(taskId) + 1;
            if (running is { } current && current.TaskId == taskId)
            {
                current.Source.Cancel();
                stopped = current.Ended.Task;
            }
        }

        var hold = new Hold(this, taskId);
        if (stopped is not null)
        {
            try
            {
                await stopped.WaitAsync(StopWait, cancellationToken);
            }
            catch (TimeoutException)
            {
                // The process tree was killed when the token fell; a step still busy after a minute is
                // finishing its own clean-up, which tolerates the folder going.
            }
        }

        return hold;
    }

    private void End(Running ended)
    {
        lock (sync)
        {
            if (ReferenceEquals(running, ended))
            {
                running = null;
            }
        }

        ended.Ended.TrySetResult();
        ended.Source.Dispose();
    }

    private void Release(Guid taskId)
    {
        lock (sync)
        {
            if (holds.TryGetValue(taskId, out var count) && count > 1)
            {
                holds[taskId] = count - 1;
            }
            else
            {
                holds.Remove(taskId);
            }
        }
    }

    internal sealed record Running(Guid TaskId, CancellationTokenSource Source)
    {
        public TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>A running step. Dispose it when the step, its clean-up included, is over.</summary>
    public sealed class Step : IDisposable
    {
        private readonly UsenetStepGate gate;
        private readonly Running current;
        private int disposed;

        internal Step(UsenetStepGate gate, Running current)
        {
            this.gate = gate;
            this.current = current;
            Token = current.Source.Token;
        }

        public CancellationToken Token { get; }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
            {
                gate.End(current);
            }
        }
    }

    private sealed class Hold(UsenetStepGate gate, Guid taskId) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
            {
                gate.Release(taskId);
            }
        }
    }
}
