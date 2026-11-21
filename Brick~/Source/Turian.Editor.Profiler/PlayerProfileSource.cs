using System.Net.Sockets;
using System.Text.Json;

namespace Turian.Editor.Profiling;

/// <summary>Pulls bounded CPU snapshots from an opted-in local development player.</summary>
sealed class PlayerProfileSource
{
    const int HistoryCapacity = 240;
    static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);
    static readonly TimeSpan FullBatchInterval = TimeSpan.FromMilliseconds(25);
    readonly object gate = new();
    readonly SemaphoreSlim requestGate = new(1, 1);
    readonly Queue<CpuProfileFrame> frames = new();
    CancellationTokenSource? cancellation;
    PlayerProfileSession? session;
    long lastFrame;
    long clockOrigin;
    long droppedFrames;
    long generation;
    string? error;
    bool paused;

    /// <summary>Whether a player polling session is active.</summary>
    public bool IsConnected
    {
        get
        {
            lock (gate)
                return cancellation is not null;
        }
    }

    /// <summary>Whether polling is paused.</summary>
    public bool IsPaused
    {
        get
        {
            lock (gate)
                return paused;
        }
    }

    /// <summary>Most recent connection or protocol error.</summary>
    public string? Error
    {
        get
        {
            lock (gate)
                return error;
        }
    }

    /// <summary>Returns retained frames and session metadata from one consistent snapshot.</summary>
    public (CpuProfileFrame[] Frames, PlayerProfileSession? Session, long DroppedFrames) GetSnapshot()
    {
        lock (gate)
            return (frames.ToArray(), session, droppedFrames);
    }

    /// <summary>Starts an authenticated pull loop using the development player environment settings.</summary>
    public void Connect()
    {
        var portText = Environment.GetEnvironmentVariable(PlayerProfileProtocol.PortVariable);
        var token = Environment.GetEnvironmentVariable(PlayerProfileProtocol.TokenVariable);
        if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            || port is < 1 or > 65535 || token is not { Length: >= 32 and <= 128 })
        {
            lock (gate)
                error = $"Set {PlayerProfileProtocol.PortVariable} and a 32–128 character "
                    + $"{PlayerProfileProtocol.TokenVariable} to connect.";
            return;
        }

        CancellationTokenSource source;
        lock (gate)
        {
            if (cancellation is not null)
                return;
            error = null;
            paused = false;
            source = new CancellationTokenSource();
            cancellation = source;
            generation++;
        }
        _ = PullAsync(source, port, token);
    }

    /// <summary>Pauses or resumes polling and invalidates any response already in flight.</summary>
    public void Pause()
    {
        lock (gate)
        {
            paused = !paused;
            generation++;
        }
    }

    /// <summary>Stops polling and retains the collected frames for inspection and export.</summary>
    public void Disconnect()
    {
        lock (gate)
        {
            var source = cancellation;
            cancellation = null;
            paused = false;
            generation++;
            source?.Cancel();
        }
    }

    /// <summary>Clears retained history while preserving the cursor so old frames are not requested again.</summary>
    public void Clear()
    {
        lock (gate)
        {
            frames.Clear();
            droppedFrames = 0;
            generation++;
        }
    }

    async Task PullAsync(CancellationTokenSource source, int port, string token)
    {
        var ct = source.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                long requestGeneration;
                PlayerProfileRequest? request;
                lock (gate)
                {
                    if (!ReferenceEquals(cancellation, source))
                    {
                        return;
                    }
                    requestGeneration = generation;
                    request = paused ? null : new PlayerProfileRequest(PlayerProfileProtocol.Version, token,
                        session?.Id ?? Guid.Empty, lastFrame);
                }

                if (request is not null)
                {
                    var gotFullBatch = false;
                    try
                    {
                        await requestGate.WaitAsync(ct).ConfigureAwait(false);
                        PlayerProfileResponse response;
                        try
                        {
                            response = await PlayerProfileClient.ReadAsync(port, request, ct).ConfigureAwait(false);
                        }
                        finally
                        {
                            requestGate.Release();
                        }
                        gotFullBatch = response.Frames.Length >= PlayerProfileProtocol.BatchSize;
                        AcceptResponse(response, source, requestGeneration);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (OperationCanceledException)
                    {
                        SetError(source, requestGeneration, "The player profile request timed out.");
                    }
                    catch (Exception exception) when (exception is IOException or SocketException
                        or InvalidDataException or JsonException or OverflowException)
                    {
                        SetError(source, requestGeneration, exception is OverflowException
                            ? "The player returned timestamps outside the supported range."
                            : "Unable to read a valid player profile response.");
                    }
                    await Task.Delay(gotFullBatch ? FullBatchInterval : PollInterval, ct).ConfigureAwait(false);
                }
                else
                {
                    await Task.Delay(PollInterval, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            lock (gate)
            {
                if (ReferenceEquals(cancellation, source))
                {
                    cancellation = null;
                    paused = false;
                }
                source.Dispose();
            }
        }
    }

    void AcceptResponse(PlayerProfileResponse response, CancellationTokenSource? source, long requestGeneration)
    {
        lock (gate)
        {
            if ((source is not null && !ReferenceEquals(cancellation, source)) || generation != requestGeneration)
                return;
            if (response.Error is not null)
            {
                error = "The player rejected the profile request.";
                return;
            }
            if (response.Version != PlayerProfileProtocol.Version)
            {
                error = $"Unsupported profiler response version {response.Version}.";
                return;
            }
            if (response.Session is not { } current)
                return;
            error = null;
            if (session?.Id != current.Id)
            {
                session = current;
                frames.Clear();
                lastFrame = 0;
                clockOrigin = 0;
                droppedFrames = 0;
            }
            droppedFrames += response.DroppedFrames;
            foreach (var remote in response.Frames)
            {
                if (remote.Number <= lastFrame)
                    continue;
                var frequency = current.ClockFrequency > 0 ? current.ClockFrequency : Stopwatch.Frequency;
                if (lastFrame == 0)
                    clockOrigin = remote.StartTimestamp;
                var duration = ScaleTicks(remote.DurationTicks, frequency);
                var start = ScaleTicks(checked(remote.StartTimestamp - clockOrigin), frequency);
                var samples = new CpuProfileSample[remote.Samples.Length];
                for (var i = 0; i < samples.Length; i++)
                {
                    var sample = remote.Samples[i];
                    samples[i] = new CpuProfileSample(sample.Name, sample.ParentIndex,
                        ScaleTicks(sample.StartTicks, frequency), ScaleTicks(sample.DurationTicks, frequency));
                }
                frames.Enqueue(new CpuProfileFrame(remote.Number, start, duration, remote.DroppedSamples,
                    remote.UnfinishedSamples, remote.AllocatedBytes, remote.ManagedBytes, remote.Gen0Collections,
                    remote.Gen1Collections, remote.Gen2Collections, samples));
                lastFrame = remote.Number;
                while (frames.Count > HistoryCapacity)
                    frames.Dequeue();
            }
        }
    }

    void SetError(CancellationTokenSource source, long requestGeneration, string message)
    {
        lock (gate)
        {
            if (ReferenceEquals(cancellation, source) && generation == requestGeneration)
                error = message;
        }
    }

    internal void AcceptResponse(PlayerProfileResponse response)
    {
        long currentGeneration;
        lock (gate)
            currentGeneration = generation;
        AcceptResponse(response, null, currentGeneration);
    }

    static long ScaleTicks(long ticks, long frequency) =>
        checked((long)((decimal)ticks * Stopwatch.Frequency / frequency));
}
