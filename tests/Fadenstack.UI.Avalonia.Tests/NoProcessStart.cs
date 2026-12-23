using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Fadenstack.UI.Avalonia.Behaviors;
using Xunit;

namespace Fadenstack.UI.Avalonia.Tests;

/// <summary>
/// No test starts a program or opens the browser. Before any test runs, the skin's process hook
/// (<see cref="MarkdownText.StartProcess"/>) only notes what it would open. A test that checks what opens puts its own
/// hook in and then puts this one back.
/// </summary>
public static class NoProcessStart
{
    /// <summary>What the panel would have opened during the tests.</summary>
    public static ConcurrentQueue<string> Seen { get; } = new();

#pragma warning disable CA2255 // A test assembly: the hook must be replaced before the first test runs.
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Install() => MarkdownText.StartProcess = Seen.Enqueue;
}

/// <summary>The hook the tests run with is never the one that really starts a program.</summary>
public class NoProcessStartTests
{
    [Fact]
    public void The_process_hook_never_starts_a_program_in_the_tests()
    {
        var hook = MarkdownText.StartProcess;
        var owner = hook.Method.DeclaringType;
        Assert.NotEqual(typeof(MarkdownText), owner?.DeclaringType ?? owner);
    }
}
