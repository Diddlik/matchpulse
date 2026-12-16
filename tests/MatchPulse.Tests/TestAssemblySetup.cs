using System.Runtime.CompilerServices;

namespace MatchPulse.Tests;

static class TestAssemblySetup
{
    // Tests that block a pool thread (Thread.Sleep, sync-over-async) must not starve the continuations of
    // socket-based tests such as the fake OBS server, whose client gives up after a few seconds.
    [ModuleInitializer]
    internal static void RaiseMinThreads()
    {
        ThreadPool.GetMinThreads(out var worker, out var io);
        var wanted = 4 * Environment.ProcessorCount;
        ThreadPool.SetMinThreads(Math.Max(worker, wanted), Math.Max(io, wanted));
    }
}

/// <summary>Tests against a local fake server with client timeouts: run them on their own, not next to other test classes.</summary>
[CollectionDefinition("OBS", DisableParallelization = true)]
public sealed class ObsCollection;
