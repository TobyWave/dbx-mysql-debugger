using Xunit;

namespace DbxMySqlDebugger.Tests;

/// <summary>
/// A test that needs the throwaway sandbox server. It runs when DBX_TEST_MYSQL names one
/// and is left out otherwise, instead of failing.
/// </summary>
public sealed class SandboxFactAttribute : FactAttribute
{
    public SandboxFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DBX_TEST_MYSQL")))
            Skip = "Set DBX_TEST_MYSQL to a local sandbox server (port 33900-33999) to run this test.";
    }
}

/// <summary><see cref="SandboxFactAttribute"/> for a test with several cases.</summary>
public sealed class SandboxTheoryAttribute : TheoryAttribute
{
    public SandboxTheoryAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DBX_TEST_MYSQL")))
            Skip = "Set DBX_TEST_MYSQL to a local sandbox server (port 33900-33999) to run this test.";
    }
}

/// <summary>
/// Tests that change the same sandbox server. xUnit runs test classes in parallel by
/// default; these have to take turns, because they replace routines and start sessions
/// on one server.
/// </summary>
[Collection("Sandbox")]
public abstract class SandboxTestBase : IAsyncLifetime
{
    /// <summary>The sandbox server; never null in a test, which only runs when one is configured.</summary>
    protected SandboxServer Server { get; private set; } = null!;

    public async Task InitializeAsync() => Server = (await SandboxServer.ConnectAsync())!;

    public Task DisposeAsync() => Task.CompletedTask;
}

[CollectionDefinition("Sandbox", DisableParallelization = true)]
public sealed class SandboxCollection
{
}
