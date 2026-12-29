using System.Runtime.CompilerServices;

namespace HeroParser.JsonLines;

/// <summary>
/// Compiles code for a record type in the background once the type has been used often enough to repay the work.
/// Until then, and when compiling is not possible, callers use the serializer.
/// </summary>
internal sealed class JsonlRuntimeCompilation<TCompiled>(Func<TCompiled?> compile)
    where TCompiled : class
{
    /// <summary>
    /// How many records go through the serializer first. The first compilation in a process costs about 20 ms, and the
    /// new code is slow until the JIT has optimized it, so a program that reads one small file should never start it.
    /// </summary>
    internal const int RECORDS_BEFORE_COMPILING = 10_000;

    private volatile TCompiled? compiled;
    private int records;
    private int isStarted;

    /// <summary>Gets whether this process can run code compiled at run time.</summary>
    public static bool IsPossible => RuntimeFeature.IsDynamicCodeCompiled;

    /// <summary>Counts a record and gets the compiled code, or null when it does not exist yet.</summary>
    public TCompiled? CountRecord()
    {
        // Threads may miss each other's counts. That only delays the start a little.
        if (compiled is null && isStarted == 0 && ++records >= RECORDS_BEFORE_COMPILING && Interlocked.Exchange(ref isStarted, 1) == 0)
            ThreadPool.UnsafeQueueUserWorkItem(static compilation => compilation.Compile(), this, preferLocal: false);
        return compiled;
    }

    /// <summary>Compiles now, without waiting for the records.</summary>
    internal TCompiled? Compile()
    {
        isStarted = 1;
        try
        {
            compiled = compile();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // An unusual type must not end the process from a background thread. The serializer can still handle it.
            compiled = null;
        }
        return compiled;
    }
}
