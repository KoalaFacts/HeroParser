using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace HeroParser;

/// <summary>
/// Inspects segments of a <see cref="ReadOnlySequence{T}"/> to verify they come from trusted pools/pipes
/// rather than a caller-provided custom <see cref="MemoryManager{T}"/> that could mutate ambient async state.
/// </summary>
internal readonly ref struct PipeBufferWindow(ReadOnlySequence<byte> buffer)
{
    private readonly ReadOnlySequence<byte> buffer = buffer;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsTrustedMemory()
        => IsTrustedMemory(default, out _);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsTrustedMemory(ReadOnlySequence<byte> previouslyVerifiedWindow)
        => IsTrustedMemory(previouslyVerifiedWindow, out _);

    internal bool IsTrustedMemory(
        ReadOnlySequence<byte> previouslyVerifiedWindow,
        out long segmentsVisited)
    {
        if (buffer.IsSingleSegment)
        {
            segmentsVisited = buffer.IsEmpty ? 0 : 1;
            return IsTrustedSegment(buffer.First);
        }

        if (buffer.Start.GetObject() is ReadOnlySequenceSegment<byte> startSeg &&
            previouslyVerifiedWindow.Start.GetObject() is ReadOnlySequenceSegment<byte> prevStartSeg &&
            ReferenceEquals(startSeg, prevStartSeg) &&
            IsImmutableSystemPipeSegment(startSeg) &&
            previouslyVerifiedWindow.End.GetObject() is ReadOnlySequenceSegment<byte> prevTailSeg &&
            IsImmutableSystemPipeSegment(prevTailSeg) &&
            buffer.End.GetObject() is ReadOnlySequenceSegment<byte> endSeg)
        {
            long tailCount = 0;
            ReadOnlySequenceSegment<byte>? current = prevTailSeg;
            while (current is not null && IsImmutableSystemPipeSegment(current))
            {
                tailCount++;
                if (!IsTrustedSegment(current.Memory))
                {
                    segmentsVisited = tailCount;
                    return false;
                }

                if (ReferenceEquals(current, endSeg))
                {
                    segmentsVisited = tailCount;
                    return true;
                }

                current = current.Next;
            }
        }

        long visited = 0;
        foreach (ReadOnlyMemory<byte> segment in buffer)
        {
            visited++;
            if (!IsTrustedSegment(segment))
            {
                segmentsVisited = visited;
                return false;
            }
        }

        segmentsVisited = visited;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsImmutableSystemPipeSegment(ReadOnlySequenceSegment<byte> segment)
        => segment.GetType().Assembly == typeof(Pipe).Assembly;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsTrustedSegment(ReadOnlyMemory<byte> memory)
    {
        if (!MemoryMarshal.TryGetMemoryManager<byte, MemoryManager<byte>>(memory, out MemoryManager<byte>? manager))
        {
            return true;
        }

        var assembly = manager.GetType().Assembly;
        return assembly == typeof(Pipe).Assembly
            || assembly == typeof(MemoryPool<byte>).Assembly
            || assembly == typeof(byte[]).Assembly;
    }
}

internal interface IPipeAbandonedRead
{
    bool IsAborted { get; }
    bool TryDrainCompleted();
    bool TryDrainOrGetActiveDrainTask(out Task? activeDrainTask);
    bool TryPrepareForDispose(out Task? activeDrainTask);
    bool TryWaitForInFlightAdvance(out Task? activeDrainTask);
}

internal interface IPipeUnadvancedReadState
{
    void RestoreUnadvancedRead(SequencePosition consumed, SequencePosition examined, bool wasCompleted);
}

internal sealed class PipeStreamCleanupScope(PipeReader reader) : IAsyncDisposable
{
    private Stream? pipeStream;
    public bool OwnershipTransferred { get; private set; }
    public bool PrimaryFaulted { get; set; }

    public Stream Open()
    {
        Stream stream = reader.AsStream(leaveOpen: true);
        pipeStream = stream;
        OwnershipTransferred = true;
        return stream;
    }

    public async ValueTask DisposeAsync()
    {
        Exception? streamDisposeError = null;
        if (pipeStream is { } stream)
        {
            pipeStream = null;
            try
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not StackOverflowException)
            {
                if (!PrimaryFaulted)
                {
                    streamDisposeError = ex;
                }
            }
        }

        if (OwnershipTransferred)
        {
            await PipeAbandonedReadRegistry.CompletePipeSafelyAsync(
                reader,
                suppressCleanupFailure: PrimaryFaulted || streamDisposeError is not null).ConfigureAwait(false);
        }

        if (streamDisposeError is not null)
        {
            ExceptionDispatchInfo.Capture(streamDisposeError).Throw();
        }
    }
}
