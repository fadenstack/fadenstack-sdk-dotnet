using System.Runtime.CompilerServices;
using Fadenstack.Storage;
using Xunit;

namespace Fadenstack.Provenance.Tests;

/// <summary>
/// Every agent keeps its record of tool calls (and its other data) in the person's folder unless the app says otherwise, so the tests'
/// process never touches the OS user's own folders: it points every root at a temporary folder. A test that sets its own root and clears it
/// falls back to this one.
/// </summary>
internal static class TestRoot
{
#pragma warning disable CA2255 // a test assembly: the one place the process's folders are chosen
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Redirect() =>
        FadenstackPaths.UseRootForTests(Path.Combine(Path.GetTempPath(), "faden-prov-tests-" + Guid.NewGuid().ToString("N")));
}

/// <summary>Tests that point the process's folders at one of their own, and remove what is there: never beside a test that writes into them.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PathsCollection
{
    public const string Name = "Folders of the process";
}
