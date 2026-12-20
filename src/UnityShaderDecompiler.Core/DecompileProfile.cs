using System.Diagnostics;

namespace UnityShaderDecompiler.Core;

// Diagnostics only: no forced collections, no changes to generated HLSL.
// Thread allocations are cumulative allocation traffic, not live memory.
internal sealed class DecompileProfile : IDisposable
{
    private readonly bool enabled;
    private readonly TextWriter log;
    private readonly Process? process;
    private readonly long started = Stopwatch.GetTimestamp();
    private readonly Dictionary<string, (long Ticks, long Bytes, int Calls)> totals = new();

    internal DecompileProfile(bool enabled, TextWriter log)
    {
        this.enabled = enabled;
        this.log = log;
        if (enabled) process = Process.GetCurrentProcess();
    }

    internal (long Ticks, long Bytes) Start() => enabled
        ? (Stopwatch.GetTimestamp(), GC.GetAllocatedBytesForCurrentThread()) : default;

    internal void End(string phase, (long Ticks, long Bytes) stamp)
    {
        if (!enabled) return;
        long ticks = Stopwatch.GetTimestamp() - stamp.Ticks;
        long bytes = GC.GetAllocatedBytesForCurrentThread() - stamp.Bytes;
        totals.TryGetValue(phase, out var old);
        totals[phase] = (old.Ticks + ticks, old.Bytes + bytes, old.Calls + 1);
    }

    internal void Snapshot(string phase)
    {
        if (process is null) return;
        try
        {
            process.Refresh();
            log.WriteLine(FormattableString.Invariant(
            $"PROFILE snapshot {phase}: elapsedMs={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F3} workingSetBytes={process.WorkingSet64} privateBytes={process.PrivateMemorySize64} peakWorkingSetBytes={process.PeakWorkingSet64} managedEstimateBytes={GC.GetTotalMemory(false)} gcHeapLastCollectionBytes={GC.GetGCMemoryInfo().HeapSizeBytes} totalAllocatedBytes={GC.GetTotalAllocatedBytes(false)} gc0={GC.CollectionCount(0)} gc1={GC.CollectionCount(1)} gc2={GC.CollectionCount(2)}"));
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            log.WriteLine($"PROFILE snapshot {phase}: unavailable ({ex.GetType().Name})");
        }
    }

    internal void Report()
    {
        if (!enabled) return;
        foreach (var (phase, value) in totals)
            log.WriteLine(FormattableString.Invariant(
                $"PROFILE phase {phase}: calls={value.Calls} elapsedMs={value.Ticks * 1000.0 / Stopwatch.Frequency:F3} threadAllocatedBytes={value.Bytes}"));
    }

    public void Dispose() => process?.Dispose();
}
