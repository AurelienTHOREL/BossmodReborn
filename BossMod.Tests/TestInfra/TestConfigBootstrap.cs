using System.Threading;
using BossMod;

namespace BossMod.Tests.TestInfra;

/// <summary>
/// Initializes <see cref="Service.Config"/> exactly once for the whole test run.
/// </summary>
/// <remarks>
/// Production calls <c>Initialize()</c> during plugin startup (Plugin.cs:122) before anything reads
/// config, but the test host never does - so any test touching <c>ActionDefinitions</c>, <c>AIHints</c>
/// or a module config has to do it itself. <c>ConfigRoot.Initialize()</c> writes into a plain
/// <see cref="System.Collections.Generic.Dictionary{TKey, TValue}"/>, so two test classes running it
/// concurrently (xUnit parallelizes across classes) corrupt the node table. Route every caller through
/// this gate instead of calling Initialize directly.
/// </remarks>
public static class TestConfigBootstrap
{
    private static readonly Lock _lock = new();
    private static bool _initialized;

    public static void EnsureInitialized()
    {
        lock (_lock)
        {
            if (_initialized)
                return;

            Service.Config.Initialize();
            _initialized = true;
        }
    }
}
