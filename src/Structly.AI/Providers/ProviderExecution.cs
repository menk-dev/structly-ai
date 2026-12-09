namespace Structly.AI.Providers;

/// <summary>Owns monotonic execution budgets, inactivity timers, cancellation links and bounded observer callbacks for one provider operation.</summary>
public sealed class ProviderExecution : IDisposable
{
    readonly TimeProvider _clock;
    readonly CancellationTokenSource _total;
    readonly CancellationTokenSource _idle = new();
    readonly CancellationTokenSource _operation;
    readonly long _started;
    readonly TimeSpan _budget;
    readonly Func<StructuredProgress, CancellationToken, ValueTask>? _progress;
    ITimer? _idleTimer;
    bool _progressDisabled;

    /// <summary>Creates an execution context with monotonic total and inactivity budgets.</summary>
    public ProviderExecution(string provider, StructuredRequest request, TimeProvider clock, TimeSpan defaultTimeout, CancellationToken caller)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(clock);
        _clock = clock;
        _started = _clock.GetTimestamp();
        _budget = request.TotalTimeout is { } budget && ValidTimeout(budget) ? budget : defaultTimeout;
        // Invalid per-call budgets are classified during preflight, before invoking host code.
        _total = new(_budget, _clock);
        _operation = CancellationTokenSource.CreateLinkedTokenSource(caller, _total.Token, _idle.Token);
        _progress = request.Progress;
        Metadata = new() { Operation = "Structured", Provider = provider, CorrelationId = request.CorrelationId };
    }

    /// <summary>Gets or sets retained operation metadata.</summary>
    public StructuredMetadata Metadata { get; set; }

    /// <summary>Gets nonfatal warnings collected during the operation.</summary>
    public List<StructuredWarning> Warnings { get; } = [];

    /// <summary>Gets the linked cancellation token combining caller cancellation, total budget and inactivity budget.</summary>
    public CancellationToken Token => _operation.Token;

    /// <summary>Gets the effective total execution budget.</summary>
    public TimeSpan TotalTimeout => _budget;

    /// <summary>Gets the active streaming inactivity timeout, if started.</summary>
    public TimeSpan? InactivityTimeout { get; private set; }

    /// <summary>Gets the remaining total execution budget.</summary>
    public TimeSpan Remaining => _budget - _clock.GetElapsedTime(_started);

    /// <summary>Gets the expired deadline kind, or null when no internal deadline has expired.</summary>
    public StructuredErrorKind? Deadline => _total.IsCancellationRequested || Remaining <= TimeSpan.Zero
        ? StructuredErrorKind.DeadlineExceeded
        : _idle.IsCancellationRequested ? StructuredErrorKind.InactivityExceeded : null;

    /// <summary>Returns whether a total timeout is within the supported range (positive, at most 24 hours).</summary>
    public static bool ValidTimeout(TimeSpan value) => value > TimeSpan.Zero && value <= TimeSpan.FromHours(24);

    /// <summary>Runs a provider operation with deadline enforcement, usage notification and caller-cancellation propagation.</summary>
    public static async Task<StructuredResult<T>> RunAsync<T>(string provider, string operation, StructuredRequest request,
        TimeProvider clock, TimeSpan defaultTimeout, Func<StructuredUsageEvent, CancellationToken, ValueTask>? clientUsageObserver,
        Func<ProviderExecution, Task<StructuredResult<T>>> core, CancellationToken cancellationToken,
        string? schemaName = null, Func<ProviderExecution, StructuredErrorKind, bool, StructuredResult<T>>? createFailure = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(core);
        createFailure ??= DefaultFailure<T>;
        using var execution = new ProviderExecution(provider, request, clock, defaultTimeout, cancellationToken);
        execution.Metadata = execution.Metadata with { Operation = operation, SchemaName = schemaName };
        StructuredResult<T> result;
        try
        {
            result = await core(execution).ConfigureAwait(false);
        }
        catch(OperationCanceledException)
        {
            result = createFailure(execution, execution.Deadline ?? StructuredErrorKind.TransportFailure, true);
        }

        if(execution.Deadline is { } deadline)
            result = createFailure(execution, deadline, true);

        if(execution.Metadata.Usage is not null && (request.UsageObserver ?? clientUsageObserver) is { } observer)
        {
            var usage = new StructuredUsageEvent
            {
                Metadata = execution.Metadata,
                Provider = execution.Metadata.Provider!,
                RequestedModel = execution.Metadata.RequestedModel!,
                Usage = execution.Metadata.Usage!,
                Succeeded = result.IsSuccess && !cancellationToken.IsCancellationRequested,
                FailureKind = result.Error?.Kind,
                CallerCancelled = cancellationToken.IsCancellationRequested,
            };
            await execution.Callback(token => observer(usage, token), TimeSpan.FromSeconds(5), "UsageObserver").ConfigureAwait(false);
        }

        if(cancellationToken.IsCancellationRequested)
            throw new StructuredOperationCanceledException(execution.Metadata, execution.Warnings, cancellationToken);

        if(execution.Deadline is { } finalDeadline)
            return createFailure(execution, finalDeadline, true);

        return result.IsSuccess
            ? StructuredResult<T>.Success(result.Value!, execution.Metadata, execution.Warnings)
            : StructuredResult<T>.Failure(result.Error!, execution.Metadata, execution.Warnings);
    }

    /// <summary>Creates a failure result carrying current metadata, warnings and timeout details.</summary>
    public StructuredResult<T> CreateFailure<T>(StructuredErrorKind kind, bool transient = false,
        IReadOnlyList<StructuredIssue>? issues = null, System.Net.HttpStatusCode? status = null, TimeSpan? retryAfter = null, string? message = null)
        => StructuredResult<T>.Failure(new StructuredError
        {
            Kind = kind,
            Message = message ?? kind switch
            {
                StructuredErrorKind.DeadlineExceeded => $"Total timeout expired ({TotalTimeout}).",
                StructuredErrorKind.InactivityExceeded => $"Inactivity timeout expired ({InactivityTimeout}).",
                _ => $"Structured operation failed: {kind}.",
            },
            TotalTimeout = kind is StructuredErrorKind.DeadlineExceeded or StructuredErrorKind.InactivityExceeded ? TotalTimeout : null,
            InactivityTimeout = kind is StructuredErrorKind.DeadlineExceeded or StructuredErrorKind.InactivityExceeded ? InactivityTimeout : null,
            HttpStatusCode = status,
            RetryAfter = retryAfter,
            IsTransient = transient,
            Issues = issues ?? [],
        }, Metadata, Warnings);

    /// <summary>Checks the total budget and throws if cancelled.</summary>
    public void CheckCancellation()
    {
        if(Remaining <= TimeSpan.Zero)
            _total.Cancel();

        Token.ThrowIfCancellationRequested();
    }

    /// <summary>Starts the streaming inactivity timer.</summary>
    public void StartInactivity(TimeSpan? timeout)
    {
        InactivityTimeout = timeout;
        if(timeout is { } duration)
            _idleTimer = _clock.CreateTimer(_ => CancelIdle(), null, IdleTimerDelay(duration), Timeout.InfiniteTimeSpan);
    }

    /// <summary>Resets the streaming inactivity timer.</summary>
    public void ResetInactivity(TimeSpan? timeout)
    {
        if(timeout is { } duration)
            _idleTimer?.Change(IdleTimerDelay(duration), Timeout.InfiniteTimeSpan);
    }

    /// <summary>Pauses the streaming inactivity timer.</summary>
    public void StopInactivity() => _idleTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

    /// <summary>Awaits a task under the execution token and observes late faults when abandoned.</summary>
    public async Task Await(Task pending)
    {
        try
        {
            await pending.WaitAsync(Token).ConfigureAwait(false);
        }
        catch
        {
            _ = ObserveLate(pending);
            throw;
        }
    }

    /// <summary>Awaits a result task under the execution token and observes/disposes late completions when abandoned.</summary>
    public async Task<T> Await<T>(Task<T> pending, Action<T>? disposeLate = null)
    {
        try
        {
            return await pending.WaitAsync(Token).ConfigureAwait(false);
        }
        catch
        {
            // WaitAsync can abandon a noncooperative operation. Observe its eventual fault,
            // and release a response/stream that arrives after ownership has been abandoned.
            _ = ObserveLate(pending, disposeLate);
            throw;
        }
    }

    /// <summary>Publishes one best-effort streaming progress update.</summary>
    public async ValueTask Progress(StructuredProgress item)
    {
        if(_progress is null || _progressDisabled)
            return;

        _progressDisabled = !await Callback(token => _progress(item, token), TimeSpan.FromSeconds(1), "ProgressObserver").ConfigureAwait(false);
    }

    /// <summary>Invokes a bounded best-effort callback, recording warnings instead of throwing.</summary>
    public async ValueTask<bool> Callback(Func<CancellationToken, ValueTask> callback, TimeSpan cap, string code)
    {
        if(Remaining <= TimeSpan.Zero)
        {
            Warnings.Add(new(code + "Skipped", "Observer skipped because no execution budget remains."));
            return false;
        }

        using var timeout = new CancellationTokenSource(cap, _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, _total.Token);
        Task? pending = null;
        try
        {
            pending = callback(linked.Token).AsTask();
            await pending.WaitAsync(linked.Token).ConfigureAwait(false);
            return true;
        }
        catch(Exception exception) when(exception is not OutOfMemoryException and not StackOverflowException)
        {
            if(pending is not null)
                _ = ObserveLate(pending);

            Warnings.Add(new(code + (linked.IsCancellationRequested ? "TimedOut" : "Failed"), "Observer did not complete successfully."));
            return false;
        }
    }

    /// <summary>Releases timers and cancellation token sources.</summary>
    public void Dispose()
    {
        _idleTimer?.Dispose();
        _operation.Dispose();
        _idle.Dispose();
        _total.Dispose();
    }

    void CancelIdle()
    {
        try
        {
            _idle.Cancel();
        }
        catch(ObjectDisposedException) { }
    }

    // Larger idle windows cannot fire before the maximum total budget. Clamp only the
    // underlying timer interval, so valid TimeSpan values do not exceed timer limits.
    static TimeSpan IdleTimerDelay(TimeSpan duration) => duration > TimeSpan.FromHours(24) ? TimeSpan.FromHours(24) : duration;

    static StructuredResult<T> DefaultFailure<T>(ProviderExecution execution, StructuredErrorKind kind, bool transient)
        => execution.CreateFailure<T>(kind, transient);

    static async Task ObserveLate<T>(Task<T> pending, Action<T>? disposeLate)
    {
        try
        {
            var value = await pending.ConfigureAwait(false);
            disposeLate?.Invoke(value);
        }
        catch(Exception exception) when(exception is not OutOfMemoryException and not StackOverflowException) { }
    }

    static async Task ObserveLate(Task pending)
    {
        try
        {
            await pending.ConfigureAwait(false);
        }
        catch(Exception exception) when(exception is not OutOfMemoryException and not StackOverflowException) { }
    }
}
