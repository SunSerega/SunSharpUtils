using System;
using System.Collections.Concurrent;
using System.Text;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using SunSharpUtils;

// globally_reported_errors is one thing that is static and shared between all tests
// But initially I've added it for OneToManyLock test, not sure why exactly
//TODO Removed for now to see if anything breaks
//[assembly: DoNotParallelize]

namespace Tests;

[TestClass]
public static class TestGlobal
{
    private static readonly ConcurrentBag<Exception> globally_reported_errors = new();

    [AssemblyInitialize]
    public static void Init(TestContext _)
    {
        Err.Init(new()
        {
            Handle = ex =>
            {
                Console.Error.WriteLine(ex);
                globally_reported_errors.Add(ex);
            },
        });
    }

    [AssemblyCleanup]
    public static void Cleanup()
    {
        if (globally_reported_errors.IsEmpty)
            return;

        var sb = new StringBuilder();
        sb.Append($"Total {globally_reported_errors.Count} errors globally reported during tests:");
        foreach (var ex in globally_reported_errors)
            sb.Append($"\n\n- {ex}");
        sb.Append("\n\n");

        Assert.Fail(sb.ToString());
    }

}