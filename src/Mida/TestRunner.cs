using System.Diagnostics;
using System.Globalization;
using System.IO.Enumeration;
using System.Text;
using Mida.Store;

namespace Mida;

/// <param name="All">Run every test project, whatever the store says of it.</param>
/// <param name="Arguments">What each test project's runner is given, which is part of a test key.</param>
/// <param name="Include">Globs over a test project's path from the repo root: it runs when it matches one, or there are none.</param>
/// <param name="Exclude">Globs of test projects that do not run, whatever else matches them.</param>
/// <param name="Categories">A test project runs only when its MidaTestCategory names one of these, or there are none.</param>
internal sealed record TestRun(
    bool All,
    IReadOnlyList<string> Arguments,
    IReadOnlyList<string> Include,
    IReadOnlyList<string> Exclude,
    IReadOnlyList<string> Categories,
    bool NoBuild = false)
{
    /// <summary>True when the run names which test projects to run, so the build is cut to what they need.</summary>
    public bool Filtered => Include.Count + Exclude.Count + Categories.Count > 0;

    /// <summary>The test nodes to run. An outer node has no assembly: its inner nodes are the tests, one per framework.</summary>
    public List<ProjectModel> Select(IEnumerable<ProjectModel> projects, string repoRoot) =>
    [
        .. projects.Where(p => p.Test is not null && !p.CrossTargeting && Selects(p, Path.GetRelativePath(repoRoot, p.Path).Replace('\\', '/'))),
    ];

    public string? SelectionProblem(IReadOnlyList<ProjectModel> tests)
    {
        if (tests.Count == 0)
        {
            return Filtered ? "--include, --exclude and --category select no test project." : "The solution contains no test projects.";
        }

        var paths = new HashSet<string>(StringComparer.FromComparison(KeyComputer.PathComparison));
        foreach (var test in tests)
        {
            if (test.TargetPath is { } path && !paths.Add(path))
            {
                return $"Multiple test projects write {path}. Give each a separate output path.";
            }
        }

        return null;
    }

    private bool Selects(ProjectModel test, string path) =>
        (Include.Count == 0 || Include.Any(g => Matches(g, path)))
        && !Exclude.Any(g => Matches(g, path))
        && (Categories.Count == 0 || test.TestCategories.Any(c => Categories.Contains(c, StringComparer.OrdinalIgnoreCase)));

    // '*' matches any run of characters, '/' included, so '**' works as well. '\' would escape, so it reads as '/'.
    private static bool Matches(string glob, string path) =>
        FileSystemName.MatchesSimpleExpression(glob.Replace('\\', '/'), path, ignoreCase: KeyComputer.PathComparison == StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Runs the test projects of a built graph whose pass is not in the store, and stores the passes. No MSBuild in it,
/// so a run where everything hits and every test has passed before never loads MSBuild. See docs/notes/mida-test.md
/// </summary>
/// <param name="tests">The test nodes <see cref="TestRun.Select"/> chose, in graph order.</param>
internal sealed class TestRunner(
    List<ProjectModel> tests,
    KeyComputer computer,
    IObjectStore? store,
    TestRun run,
    bool readOnly,
    string dotnetRoot,
    Func<string, IReadOnlyList<string>, CancellationToken, Task<(int ExitCode, string Output, string Error)>>? runProcess = null,
    Telemetry? telemetry = null)
{
    private readonly IObjectStore? passes = run.NoBuild ? null : store;
    private readonly Lock console = new();

    private readonly (CacheKey? Key, TimeSpan? Passed)[] found = new (CacheKey?, TimeSpan?)[tests.Count];
    private bool planned;

    public async Task<List<ProjectModel>> PendingAsync(CancellationToken cancellationToken = default)
    {
        if (passes is null)
        {
            planned = true;
            return tests;
        }

        await Parallel.ForEachAsync(
            Enumerable.Range(0, tests.Count),
            new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = cancellationToken },
            async (i, token) => found[i] = await LookAsync(tests[i], token));
        planned = true;
        return [.. tests.Where((_, i) => found[i].Passed is null)];
    }

    public async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        if (!planned)
        {
            await PendingAsync(cancellationToken);
        }

        using var activity = telemetry?.StartActivity("mida.test.run");
        var codes = new int[tests.Count];

        // As many at once as dotnet test runs by default. One at a time, a fresh run of 28 test projects took 3.3 times as long.
        // shortcut: the number is fixed, add an option when test projects that cannot share a machine need fewer.
        await Parallel.ForEachAsync(
            Enumerable.Range(0, tests.Count),
            new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount, CancellationToken = cancellationToken },
            async (i, token) =>
            {
                var ((key, passed), name) = (found[i], computer.Name(tests[i]));
                if (passed is not null)
                {
                    return;
                }

                var test = tests[i];
                int code;
                string output;
                var watch = new Stopwatch();
                using (var project = telemetry?.StartActivity("mida.test.project"))
                {
                    int? exitCode = null;
                    try
                    {
                        watch.Start();
                        (code, output) = await StartAsync(test, token);
                        watch.Stop();
                        exitCode = code;
                    }
                    finally
                    {
                        telemetry?.TestProject(project, computer.Relative(test.Path), test.EvaluatedTargetFramework, exitCode);
                    }
                }

                codes[i] = code;
                if (code == 0 && key is not null && !readOnly && passes is not null)
                {
                    await StoreAsync(name, key, watch.Elapsed, token);
                }

                // Whole, so the lines of two test projects do not mix. Only a failure's output is worth its length.
                lock (console)
                {
                    Console.Write(code == 0 ? string.Empty : output);

                    // Not zero also for a run that found no test, which Microsoft.Testing.Platform ends with 8: nothing passed there.
                    Console.WriteLine(code == 0 ? $"mida: {name} passed" : $"mida: {name} failed with exit code {code}");
                }
            });

        var passedBefore = found.Count(f => f.Passed is not null);
        var failed = codes.Count(c => c != 0);
        var saved = TimeSpan.FromTicks(found.Sum(f => f.Passed?.Ticks ?? 0));
        telemetry?.Tests(activity, tests.Count - passedBefore, failed, passedBefore, saved);
        var seconds = saved.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture);
        Console.WriteLine($"{tests.Count - passedBefore} test projects run, {failed} failed, {passedBefore} passed before, {seconds} s of test time saved");
        return codes.FirstOrDefault(c => c != 0);
    }

    private static string ObjectKey(CacheKey key) => $"v1/test/{key.Value}";

    /// <summary>
    /// The test key, and how long the stored pass took. Neither for a VSTest project, which is refused when it starts,
    /// nor for one that sets MidaStoreTestPasses to false, which runs every time.
    /// </summary>
    private async Task<(CacheKey? Key, TimeSpan? Passed)> LookAsync(ProjectModel test, CancellationToken cancellationToken) =>
        test.Test == "mtp" && test.StoreTestPasses && Key(test) is { } key
            ? (key, run.All ? null : await PassedBeforeAsync(computer.Name(test), key, cancellationToken))
            : (null, null);

    // Any failure of a key or of the store runs the test: the cache must never be why a test did not run.
    private CacheKey? Key(ProjectModel test)
    {
        try
        {
            return computer.ComputeTest(test, run.Arguments);
        }
        catch (Exception e) when (ProjectCache.IsCacheFailure(e, CancellationToken.None))
        {
            Warn($"No test key for {test.Path}: {e.Message}");
            return null;
        }
    }

    /// <summary>How long the stored pass took, or null without one.</summary>
    private async Task<TimeSpan?> PassedBeforeAsync(string name, CacheKey key, CancellationToken cancellationToken)
    {
        try
        {
            return passes is not null && await passes.GetAsync(ObjectKey(key), cancellationToken) is { } record
                && long.TryParse(Encoding.UTF8.GetString(record), CultureInfo.InvariantCulture, out var ticks)
                    ? TimeSpan.FromTicks(ticks)
                    : null;
        }
        catch (Exception e) when (ProjectCache.IsCacheFailure(e, cancellationToken))
        {
            Warn($"Test result of {name} not read: {e.Message}");
            return null;
        }
    }

    private async Task StoreAsync(string name, CacheKey key, TimeSpan duration, CancellationToken cancellationToken)
    {
        try
        {
            var record = Encoding.UTF8.GetBytes(duration.Ticks.ToString(CultureInfo.InvariantCulture));
            await passes!.TryCreateAsync(ObjectKey(key), record, cancellationToken);
        }
        catch (Exception e) when (ProjectCache.IsCacheFailure(e, cancellationToken))
        {
            Warn($"Test result of {name} not stored: {e.Message}");
        }
    }

    private void Warn(string message)
    {
        telemetry?.CacheWarning("test pass");
        lock (console)
        {
            Console.WriteLine($"warning: {message}");
        }
    }

    /// <summary>
    /// Runs the built test project the way dotnet test does after its own evaluation, in this directory, and returns
    /// what it wrote. Never zero for a test project that did not run, which would read as a pass.
    /// </summary>
    private async Task<(int ExitCode, string Output)> StartAsync(ProjectModel test, CancellationToken cancellationToken)
    {
        // Failed, not skipped: a skipped test project would read as covered.
        if (test.Test != "mtp")
        {
            return (1, $"mida: {computer.Name(test)} runs on VSTest, and mida test runs Microsoft.Testing.Platform projects only{Environment.NewLine}");
        }

        if (test.TargetPath is not { } assembly || !File.Exists(assembly))
        {
            return (1, $"mida: {computer.Name(test)} has no built assembly to test{Environment.NewLine}");
        }

        // The SDK's own dotnet, so a test application needs no DOTNET_ROOT to find its runtime.
        // shortcut: the project's RunCommand, RunArguments and .runsettings are not read, and a self-contained test
        // application has nothing for dotnet exec. Store RunCommand in the graph when a repo needs either.
        var (exitCode, output, error) = runProcess is not null
            ? await runProcess(assembly, run.Arguments, cancellationToken)
            : await Program.DotnetAsync(dotnetRoot, null, ["exec", assembly, .. run.Arguments], cancellationToken);
        return (exitCode, output + error);
    }
}
