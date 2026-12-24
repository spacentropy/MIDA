using System.Globalization;
using System.Text.RegularExpressions;
using static Mida.Tests.TestRepo;

namespace Mida.Tests;

/// <summary>The benchmark scenarios on the 8-project generated repo, with exact hit counts and exact failing tests from the graph.</summary>
public sealed partial class GeneratedRepoTests : IDisposable
{
    private const int Count = 8;

    private readonly string temp = Directory.CreateTempSubdirectory("mida-tests-").FullName;

    public void Dispose() => Directory.Delete(temp, recursive: true);

    private GeneratedRepo Generate(string relativePath) => GeneratedRepo.Generate(Path.Combine(temp, relativePath), Count);

    private string Build(GeneratedRepo repo) =>
        Dotnet(repo.Root, null, Path.Combine(AppContext.BaseDirectory, "Mida.dll"), "build", "Repo.slnx", "--cache", Path.Combine(temp, "cache"));

    private (int ExitCode, string Output) Test(GeneratedRepo repo, params string[] arguments) =>
        TestWithCache(repo, Path.Combine(temp, "cache"), arguments);

    private static (int ExitCode, string Output) TestWithCache(GeneratedRepo repo, string cache, params string[] arguments) =>
        Run(repo.Root, null, [Path.Combine(AppContext.BaseDirectory, "Mida.dll"), "test", "Repo.slnx", "--cache", cache, .. arguments]);

    [Test]
    public async Task UnchangedCleanCloneRunsNoTestProject()
    {
        var repo = Generate("a");
        var tests = repo.Projects.Count(p => p.IsTest);
        var (exitCode, output) = Test(repo);
        await Assert.That(output).Contains(TestSummary(tests, 0, 0));
        await Assert.That(exitCode).IsEqualTo(0).Because(output);

        var clone = Generate("some deeper/path (b)");
        (exitCode, output) = Test(clone);
        await Assert.That(output).Contains("0 hits, 0 misses");
        await Assert.That(Directory.EnumerateFiles(clone.Root, "*.dll", SearchOption.AllDirectories)).IsEmpty();
        await Assert.That(output).Contains(TestSummary(0, 0, tests));
        await Assert.That(exitCode).IsEqualTo(0).Because(output);
    }

    [Test]
    [Arguments("body")]
    [Arguments("api")]
    public async Task EditRunsExactlyTheTestProjectsAboveIt(string kind)
    {
        var repo = Generate("a");
        var (exitCode, output) = Test(repo);
        await Assert.That(exitCode).IsEqualTo(0).Because(output);

        // A library with a test above it and a test beside it, so running everything would not pass for running the right ones.
        var tests = repo.Projects.Where(p => p.IsTest).ToList();
        var project = repo.Libraries.Where(p => repo.Dependents(p).Any(d => d.IsTest)).MinBy(p => repo.Dependents(p).Count(d => d.IsTest))!;
        var above = repo.Dependents(project).Where(p => p.IsTest).ToList();
        await Assert.That(above.Count).IsLessThan(tests.Count);

        if (kind == "body")
        {
            // The value the tests above compare changes, so each of them fails, and a failure is not stored: it runs again.
            repo.BodyEdit(project);
            foreach (var attempt in new[] { "first", "again" })
            {
                (exitCode, output) = Test(repo);
                await Assert.That(output).Contains(TestSummary(above.Count, above.Count, tests.Count - above.Count)).Because(attempt);
                await Assert.That(exitCode).IsEqualTo(2).Because(output);
                foreach (var test in tests)
                {
                    await Assert.That(output.Contains($"mida: {test.Name}/{test.Name}.csproj failed", StringComparison.Ordinal)).IsEqualTo(above.Contains(test)).Because(output);
                }
            }
        }
        else
        {
            // Nothing a test compares changes, and still each test above ran once on the new code.
            repo.ApiEdit(project);
            (exitCode, output) = Test(repo);
            await Assert.That(output).Contains(TestSummary(above.Count, 0, tests.Count - above.Count));
            await Assert.That(exitCode).IsEqualTo(0).Because(output);
            foreach (var test in tests)
            {
                await Assert.That(output.Contains($"mida: {test.Name}/{test.Name}.csproj passed", StringComparison.Ordinal)).IsEqualTo(above.Contains(test)).Because(output);
            }

            (_, output) = Test(repo);
            await Assert.That(output).Contains(TestSummary(0, 0, tests.Count));
        }
    }

    [Test]
    public async Task StoredPassCountsOnlyForTheSameRunnerArgumentsAndIsNotWrittenReadOnly()
    {
        var repo = Generate("a");
        var tests = repo.Projects.Count(p => p.IsTest);

        // The second run would find what the first stored, had it stored anything.
        await Assert.That(Test(repo, "--read-only").Output).Contains(TestSummary(tests, 0, 0));
        await Assert.That(Test(repo).Output).Contains(TestSummary(tests, 0, 0));
        await Assert.That(Test(repo).Output).Contains(TestSummary(0, 0, tests));

        // What follows -- reaches the runner and is in the key.
        await Assert.That(Test(repo, "--", "--no-ansi").Output).Contains(TestSummary(tests, 0, 0));
        await Assert.That(Test(repo, "--", "--no-ansi").Output).Contains(TestSummary(0, 0, tests));

        await Assert.That(Test(repo, "--all").Output).Contains(TestSummary(tests, 0, 0));

        // A runner that takes no such argument fails, which is how a test project that did not run must read.
        var (exitCode, output) = Test(repo, "--", "--no-such-option");
        await Assert.That(output).Contains(TestSummary(tests, tests, 0));
        await Assert.That(exitCode).IsNotEqualTo(0);
    }

    [Test]
    public async Task NoBuildRunsExistingAssemblyWithoutRestoringOrReusingPasses()
    {
        var repo = Generate("a");
        var test = repo.Projects.First(p => p.IsTest);
        string[] filter = ["--include", $"*/{test.Name}.csproj"];
        var (code, output) = Test(repo, filter);
        await Assert.That(code).IsEqualTo(0).Because(output);

        var project = Path.Combine(repo.Root, test.Name);
        var assets = Path.Combine(project, "obj", "project.assets.json");
        File.Delete(assets);
        (code, output) = Test(repo, ["--no-build", .. filter]);
        await Assert.That(code).IsEqualTo(0).Because(output);
        await Assert.That(output).Contains(TestSummary(1, 0, 0));
        await Assert.That(File.Exists(assets)).IsFalse();

        var assembly = Directory.GetFiles(Path.Combine(project, "bin"), $"{test.Name}.dll", SearchOption.AllDirectories).Single();
        File.Delete(assembly);
        (code, output) = Test(repo, ["--no-build", .. filter]);
        await Assert.That(code).IsNotEqualTo(0);
        await Assert.That(output).Contains("has no built assembly to test");
        await Assert.That(File.Exists(assembly)).IsFalse();
    }

    [Test]
    public async Task NoBuildDoesNotStoreAPassForChangedSources()
    {
        var repo = Generate("a");
        Build(repo);
        var test = repo.Projects.First(p => p.IsTest);
        repo.BodyEdit(repo.Libraries.First(p => p.Name == test.References[0]));
        string[] filter = ["--include", $"*/{test.Name}.csproj"];

        var (code, output) = Test(repo, ["--no-build", .. filter, "--", "--no-ansi"]);
        await Assert.That(code).IsEqualTo(0).Because(output);
        await Assert.That(output).Contains(TestSummary(1, 0, 0));

        (code, output) = Test(repo, [.. filter, "--", "--no-ansi"]);
        await Assert.That(code).IsNotEqualTo(0);
        await Assert.That(output).Contains(TestSummary(1, 1, 0));

        (code, output) = Test(repo, "--no-build");
        await Assert.That(code).IsEqualTo(2).Because(output);
        await Assert.That(output).Contains($"{repo.Projects.Count(p => p.IsTest)} test projects run");
    }

    [Test]
    public async Task NoBuildRefusesIncompleteTestDiscovery()
    {
        var repo = Generate("a");
        var test = repo.Projects.First(p => p.IsTest);
        var (code, output) = Test(repo, "-c", "Release");
        await Assert.That(code).IsEqualTo(0).Because(output);
        (code, output) = Test(repo, "--no-build");
        await Assert.That(code).IsEqualTo(1).Because(output);
        await Assert.That(output).Contains("has no built assembly to test");
        (code, output) = Test(repo, "--no-build", "-c", "Release");
        await Assert.That(code).IsEqualTo(0).Because(output);
        await Assert.That(output).Contains(TestSummary(repo.Projects.Count(p => p.IsTest), 0, 0));

        var obj = Path.Combine(repo.Root, test.Name, "obj");
        var props = Path.Combine(obj, $"{test.Name}.csproj.nuget.g.props");
        File.WriteAllText(props, File.ReadAllText(props).Replace("TUnit.Engine.props", "Missing.props", StringComparison.OrdinalIgnoreCase));
        (code, output) = Test(repo, "--no-build", "-c", "Release");
        await Assert.That(code).IsEqualTo(1).Because(output);
        await Assert.That(output).Contains("restore");
        Directory.Delete(obj, recursive: true);
        (code, output) = Test(repo, "--no-build", "-c", "Release");
        await Assert.That(code).IsEqualTo(1).Because(output);
        await Assert.That(output).Contains($"{test.Name}.csproj");
        await Assert.That(output).Contains("restore");
        await Assert.That(Directory.Exists(obj)).IsFalse();
    }

    [Test]
    public async Task NoBuildRequiresOnlyTheSelectedFrameworks()
    {
        Skip.When(Environment.Version.Major < 11, "Multi-targeted projects need SDK 11.");
        var repo = Generate("a");
        var test = repo.Projects.First(p => p.IsTest);
        var path = Path.Combine(repo.Root, test.Name, $"{test.Name}.csproj");
        File.WriteAllText(path, File.ReadAllText(path).Replace("<TargetFramework>net10.0</TargetFramework>",
            "<TargetFrameworks>net10.0;net11.0</TargetFrameworks>", StringComparison.Ordinal));
        Build(repo);
        File.Delete(Path.Combine(repo.Root, test.Name, "bin", "Debug", "net11.0", $"{test.Name}.dll"));
        string[] args = ["--no-build", "--include", $"*/{test.Name}.csproj"];
        var (code, output) = Test(repo, args);
        await Assert.That(code).IsEqualTo(1).Because(output);
        await Assert.That(output).Contains(TestSummary(2, 1, 0));
        (code, output) = Test(repo, [.. args, "-p:TargetFramework=net10.0"]);
        await Assert.That(code).IsEqualTo(0).Because(output);
        await Assert.That(output).Contains(TestSummary(1, 0, 0));
    }

    [Test]
    public async Task BuildAllRestoresTheWholeSolutionEvenWhenTheSelectedTestAlreadyPassed()
    {
        var repo = Generate("a");
        var test = repo.Projects.First(p => p.IsTest);
        string[] args = ["--build-all", "--include", $"*/{test.Name}.csproj"];

        var (exitCode, output) = Test(repo, args);
        await Assert.That(exitCode).IsEqualTo(0).Because(output);
        await Assert.That(output).Contains($"0 hits, {Count} misses");
        await Assert.That(output).Contains(TestSummary(1, 0, 0));

        (exitCode, output) = Test(Generate("b"), args);
        await Assert.That(exitCode).IsEqualTo(0).Because(output);
        await Assert.That(output).Contains($"{Count} hits, 0 misses");
        await Assert.That(output).Contains(TestSummary(0, 0, 1));
    }

    [Test]
    public async Task FilterRunsOnlyTheSelectedTestAndBuildsOnlyWhatItNeeds()
    {
        var repo = Generate("a");
        var tests = repo.Projects.Where(p => p.IsTest).ToList();
        var test = tests[0];
        var needed = repo.Dependencies([test]).Count;
        await Assert.That(needed).IsLessThan(Count);
        string[] filter = ["--include", $"*/{test.Name}.csproj"];

        var (exitCode, output) = Test(repo, filter);
        await Assert.That(output).Contains($"0 hits, {needed} misses");
        await Assert.That(output).Contains(TestSummary(1, 0, 0));
        await Assert.That(output).Contains($"mida: {test.Name}/{test.Name}.csproj passed");
        await Assert.That(output).DoesNotContain("evaluated again");
        await Assert.That(exitCode).IsEqualTo(0).Because(output);

        // What the filtered run stored is what a whole run looks for, and the other way round: the keys do not depend on the filter.
        (_, output) = Test(repo);
        var remaining = repo.Dependencies(tests.Skip(1));
        var hits = remaining.Intersect(repo.Dependencies([test])).Count();
        await Assert.That(output).Contains($"{hits} hits, {remaining.Count - hits} misses");
        await Assert.That(output).Contains(TestSummary(tests.Count - 1, 0, 1));

        var other = Path.Combine(temp, "other");
        await Assert.That(TestWithCache(Generate("b"), other).Output).Contains($"0 hits, {repo.Dependencies(tests).Count} misses");
        (exitCode, output) = TestWithCache(Generate("c"), other, filter);
        await Assert.That(output).Contains("0 hits, 0 misses");
        await Assert.That(output).Contains(TestSummary(0, 0, 1));
        await Assert.That(exitCode).IsEqualTo(0).Because(output);

        // Everything else, and nothing of it built again.
        (_, output) = Test(repo, "--exclude", $"*/{test.Name}.csproj");
        await Assert.That(output).Contains(TestSummary(0, 0, tests.Count - 1));
    }

    [Test]
    public async Task ProjectPropertiesChooseCategoriesAndWhichPassesAreStored()
    {
        var repo = Generate("a");
        var tests = repo.Projects.Where(p => p.IsTest).ToList();
        var (stored, slow) = (tests[0], tests[1]);

        // Opt-in: no test project stores a pass but the one that says so.
        Write(repo.Root, "Directory.Build.props", $"""
            <Project>
              <PropertyGroup>
                <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
                <MidaStoreTestPasses>false</MidaStoreTestPasses>
                <MidaStoreTestPasses Condition="'$(MSBuildProjectName)' == '{stored.Name}'">true</MidaStoreTestPasses>
                <MidaTestCategory Condition="'$(MSBuildProjectName)' == '{slow.Name}'">slow; db</MidaTestCategory>
              </PropertyGroup>
            </Project>
            """);
        await Assert.That(Test(repo).Output).Contains(TestSummary(tests.Count, 0, 0));
        await Assert.That(Test(repo).Output).Contains(TestSummary(tests.Count - 1, 0, 1));

        var (exitCode, output) = Test(repo, "--category", "DB");
        await Assert.That(output).Contains(TestSummary(1, 0, 0));
        await Assert.That(output).Contains($"mida: {slow.Name}/{slow.Name}.csproj passed");
        await Assert.That(exitCode).IsEqualTo(0).Because(output);

        // A filter that selects nothing fails, so a typo cannot pass for a green run.
        (exitCode, output) = Test(repo, "--category", "none");
        await Assert.That(output).Contains("select no test project");
        await Assert.That(output).DoesNotContain("test projects run");
        await Assert.That(exitCode).IsEqualTo(1);
    }

    /// <summary>
    /// A project outside the chosen closure that asks a library inside it for one more target, as a web app asks a Razor
    /// library for its static web assets. In a filtered run that library is asked for fewer targets, so it has another
    /// key: the second filtered run must still hit it. With multiTargetEvery, multi-targeted nodes go through the smaller graph too.
    /// </summary>
    [Test]
    [Arguments(0)]
    [Arguments(3)]
    public async Task FilteredRunHitsWhereOnlyAProjectOutsideItAddsTargets(int multiTargetEvery)
    {
        // net10.0;net11.0 needs SDK 11, which only the net11.0 host loads.
        Skip.When(multiTargetEvery > 0 && Environment.Version.Major < 11, "Multi-targeted projects need SDK 11.");
        const int Projects = 16;
        var repo = GeneratedRepo.Generate(Path.Combine(temp, "a"), Projects, multiTargetEvery: multiTargetEvery);
        var (test, needed, asker) = repo.Projects.Where(p => p.IsTest)
            .Select(t => (Test: t, Needed: repo.Dependencies([t])))
            .Where(t => multiTargetEvery == 0 || t.Needed.Any(n => repo.Projects.First(p => p.Name == n).Frameworks.Contains(';', StringComparison.Ordinal)))
            .Select(t => (t.Test, t.Needed, Asker: repo.Projects.FirstOrDefault(p => !t.Needed.Contains(p.Name) && p.References.Any(t.Needed.Contains))))
            .First(t => t.Asker is not null);
        Write(repo.Root, "Directory.Build.targets", $"""
            <Project>
              <Target Name="MidaExtra" />
              <ItemGroup Condition="'$(MSBuildProjectName)' == '{asker!.Name}'">
                <ProjectReferenceTargets Include="Build" Targets="MidaExtra" />
              </ItemGroup>
            </Project>
            """);
        string[] filter = ["--include", $"*/{test.Name}.csproj"];

        var (exitCode, output) = Test(repo, filter);
        await Assert.That(exitCode).IsEqualTo(0).Because(output);
        var misses = int.Parse(HitsLine().Match(output).Groups[2].Value, CultureInfo.InvariantCulture);

        var clone = GeneratedRepo.Generate(Path.Combine(temp, "b"), Projects, multiTargetEvery: multiTargetEvery);
        Write(clone.Root, "Directory.Build.targets", File.ReadAllText(Path.Combine(repo.Root, "Directory.Build.targets")));
        (exitCode, output) = Test(clone, [.. filter, "--all"]);
        await Assert.That(output).Contains($"{misses} hits, 0 misses");
        await Assert.That(output).Contains(TestSummary(1, 0, 0));
        await Assert.That(output).DoesNotContain("evaluated again");
        await Assert.That(exitCode).IsEqualTo(0).Because(output);

        // A whole run asks those libraries for the extra target, so their filtered entries, built without it, must not
        // be their hits: in a web repo that target would be the static web assets'. Everything else in the closure hits.
        // A multi-targeted reference gets the extra target on both its outer node and the matching inner node.
        var extra = asker.References.Where(needed.Contains).Sum(r => repo.Projects.First(p => p.Name == r).Frameworks.Contains(';', StringComparison.Ordinal) ? 2 : 1);
        if (multiTargetEvery == 0)
        {
            await Assert.That(extra).IsGreaterThan(0);
        }

        var whole = GeneratedRepo.Generate(Path.Combine(temp, "c"), Projects, multiTargetEvery: multiTargetEvery);
        Write(whole.Root, "Directory.Build.targets", File.ReadAllText(Path.Combine(repo.Root, "Directory.Build.targets")));
        output = Build(whole);
        await Assert.That(output).Contains($"{misses - extra} hits, ");
    }

    [GeneratedRegex(@"(\d+) hits, (\d+) misses")]
    private static partial Regex HitsLine();

    private static async Task AssertTestsFail(GeneratedRepo repo, HashSet<GeneratedRepo.Project> failing)
    {
        foreach (var test in repo.Projects.Where(p => p.IsTest))
        {
            var (exitCode, output) = Run(repo.Root, null, "test", "--project", $"{test.Name}/{test.Name}.csproj", "--no-build");
            await Assert.That(exitCode != 0).IsEqualTo(failing.Contains(test)).Because($"{test.Name}: {output}");
        }
    }

    [Test]
    public async Task CleanCloneAtAnotherPathIsAllHitsAndItsTestsPass()
    {
        await Assert.That(Build(Generate("a"))).Contains($"0 hits, {Count} misses");

        var clone = Generate("some deeper/path (b)");
        var output = Build(clone);
        await Assert.That(output).Contains($"{Count} hits, 0 misses");

        // The tests below run on restore outputs that came from the store, not from a restore.
        await Assert.That(output).Contains("Graph from the store, restore skipped");
        await AssertTestsFail(clone, []);
    }

    [Test]
    [Arguments("body", "leaf")]
    [Arguments("body", "mid")]
    [Arguments("body", "root")]
    [Arguments("api", "leaf")]
    [Arguments("api", "mid")]
    [Arguments("api", "root")]
    public async Task EditMissesExactlyTheExpectedProjectsAndReachesTheirTests(string kind, string position)
    {
        var repo = Generate("a");
        Build(repo);
        var top = repo.Libraries.Max(p => p.Layer);
        var project = position switch
        {
            "leaf" => repo.Libraries.Where(p => p.Layer == 0).MaxBy(p => repo.Dependents(p).Count)!,
            "mid" => repo.Libraries.First(p => p.Layer == top / 2),
            _ => repo.Libraries.First(p => p.Layer == top),
        };
        var dependents = repo.Dependents(project);

        int misses;
        HashSet<GeneratedRepo.Project> failing;
        if (kind == "body")
        {
            repo.BodyEdit(project);
            misses = 1;
            failing = [.. dependents.Where(p => p.IsTest)];
        }
        else
        {
            repo.ApiEdit(project);
            misses = dependents.Count;
            failing = [];
        }

        await Assert.That(Build(repo)).Contains($"{Count - misses} hits, {misses} misses").Because($"{kind} edit of {project.Name}");
        await AssertTestsFail(repo, failing);
    }
}
