using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using static Mida.Tests.TestRepo;

namespace Mida.Tests;

/// <summary>
/// Wall-clock runs of the scenarios in docs/notes/benchmarks.md under BenchmarkDotNet, one per test, each beside a
/// plain dotnet build of the same repo on the same machine. Never part of the suite:
/// dotnet test --project tests/Mida.Tests -f net10.0 --treenode-filter "/*/*/Benchmarks/Unchanged" --output Detailed
/// MIDA_BENCH_COUNT is the number of projects, 128 unless set. .github/workflows/bench.yml runs them on the packed tool.
/// </summary>
[Explicit]
[NotInParallel]
public sealed class Benchmarks : IDisposable
{
    // Between single runs of one commit the ratio moved by 7%. MIDA_BENCH_ITERATIONS sets it.
    internal static readonly int Iterations = int.Parse(Environment.GetEnvironmentVariable("MIDA_BENCH_ITERATIONS") ?? "3", CultureInfo.InvariantCulture);

    private const string UnknownCpu = "unknown CPU";

    private static readonly int Count = int.Parse(Environment.GetEnvironmentVariable("MIDA_BENCH_COUNT") ?? "128", CultureInfo.InvariantCulture);

    private readonly string temp = Temp();

    public void Dispose() => Directory.Delete(temp, recursive: true);

    [Test]
    public Task Fresh() => Measure(filled: false, clone => clone.Projects);

    [Test]
    public Task Unchanged() => Measure(filled: true, _ => []);

    [Test]
    public Task BodyEdit() => Measure(filled: true, clone =>
    {
        var leaf = WidestLeaf(clone);
        clone.BodyEdit(leaf);
        return [leaf];
    });

    [Test]
    public Task ApiEdit() => Measure(filled: true, EditApi);

    // mida test beside dotnet test, which builds as well. BodyEdit's tests fail, and a failed run has no time worth
    // comparing, so TestBodyEdit changes a body without changing what it returns.
    [Test]
    public Task TestFresh() => Measure(filled: false, clone => clone.Projects, "test");

    [Test]
    public Task TestUnchanged() => Measure(filled: true, _ => [], "test");

    [Test]
    public Task TestBodyEdit() => Measure(filled: true, clone =>
    {
        var leaf = WidestLeaf(clone);
        clone.RefactorEdit(leaf);
        return [leaf];
    }, "test");

    [Test]
    public Task TestApiEdit() => Measure(filled: true, EditApi, "test");

    [Test]
    public void PublishOne() => MeasurePublish(1, [1]);

    [Test]
    public void PublishThree() => MeasurePublish(3, [1, 3]);

    [Test]
    public void PublishFifty() => MeasurePublish(50, [1, 8, 16, 50]);

    [Test]
    public void PublishContainer() => MeasurePublish(1, [1], container: true);

    private void MeasurePublish(int count, int[] limits, bool container = false, [CallerMemberName] string scenario = "")
    {
        var root = Path.Combine(temp, "repo");
        var seed = Path.Combine(temp, "built");
        var output = Path.Combine(root, "out");
        var cache = Path.Combine(temp, "image-cache");
        var apps = Enumerable.Range(1, count).Select(i => $"Web{i}").ToArray();
        Write(root, "Repo.slnx", "<Solution>" + string.Concat(apps.Select(a => $"<Project Path=\"{a}/{a}.csproj\" />")) + "</Solution>");
        foreach (var app in apps)
        {
            Write(root, $"{app}/{app}.csproj", """
                <Project Sdk="Microsoft.NET.Sdk.Web">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <PublishDir>../out/$(MSBuildProjectName)/</PublishDir>
                    <UseAppHost>false</UseAppHost>
                    <ImplicitUsings>enable</ImplicitUsings>
                  </PropertyGroup>
                </Project>
                """);
            Write(root, $"{app}/Program.cs", "var app = WebApplication.CreateBuilder(args).Build(); app.MapStaticAssets(); app.Run();");
            Write(root, $"{app}/wwwroot/site.js", string.Concat(Enumerable.Repeat($"console.log('{app}');\n", 1024)));
        }
        Dotnet(root, null, "build", "Repo.slnx", "-c", "Release");
        Directory.Move(root, seed);

        var rows = new List<string>();
        var target = count == 1 ? "Web1/Web1.csproj" : "Repo.slnx";
        var image = Path.Combine(root, "image.tar");
        string[] profile = container
            ? ["-p:PublishProfile=DefaultContainer", "-p:ContainerRepository=web", $"-p:ContainerArchiveOutputPath={image}"]
            : [];
        var environment = new Dictionary<string, string>();
        if (container)
        {
            environment["XDG_CACHE_HOME"] = cache;
        }
        var tool = Environment.GetEnvironmentVariable("MIDA_BENCH_TOOL");
        SortedDictionary<string, string>? expected = null;
        foreach (var state in container ? new[] { "cold", "warm" } : ["n/a"])
        {
            foreach (var jobs in limits.Prepend(0))
            {
                var label = jobs == 0 ? "dotnet" : count == 1 ? "mida" : $"mida --jobs {jobs}";
                string[] parallel = count == 1 ? [] : ["--jobs", jobs.ToString(CultureInfo.InvariantCulture)];
                string[] args = ["publish", target, "-c", "Release", .. profile];
                if (jobs == 0)
                {
                    args = [.. args, "--no-build", "--no-restore"];
                }
                else
                {
                    args = [.. args, .. parallel];
                    if (string.IsNullOrEmpty(tool))
                    {
                        args = [Path.Combine(AppContext.BaseDirectory, "Mida.dll"), .. args];
                    }
                }
                var file = jobs == 0 || string.IsNullOrEmpty(tool) ? "dotnet" : tool;
                var load = new List<string>();
                long[] before = [];
                Timer? sample = null;
                long peak = 0;

                void Setup()
                {
                    if (Directory.Exists(root))
                    {
                        Directory.Delete(root, recursive: true);
                    }
                    Copy(seed, root);
                    if (state == "cold" && Directory.Exists(cache))
                    {
                        Directory.Delete(cache, recursive: true);
                    }
                    if (state == "warm" && !Directory.EnumerateFiles(cache, "*.tar.gz", SearchOption.AllDirectories).Any())
                    {
                        Assert.Fail("No cached base image layers for the warm publish.");
                    }
                    before = ShutDown(root);
                    peak = 0;
                    sample = new Timer(_ => peak = Math.Max(peak, AnonymousMemory()), null, 0, 100);
                }

                string Publish()
                {
                    var (code, log) = Start(file, root, null, environment, args);
                    if (code != 0)
                    {
                        Assert.Fail(log);
                    }
                    return log;
                }

                void Verify(string _)
                {
                    sample!.DisposeAsync().AsTask().GetAwaiter().GetResult();
                    load.Add($"{Load(before)}, peak anon {(peak == 0 ? "n/a" : $"{peak / 1048576} MiB")}");
                    var files = PublishHashes(output);
                    foreach (var app in apps)
                    {
                        if (!files.ContainsKey($"{app}/{app}.dll") || !files.ContainsKey($"{app}/wwwroot/site.js"))
                        {
                            Assert.Fail($"Incomplete publish of {app}.");
                        }
                    }
                    if (container)
                    {
                        VerifyArchive(image, files);
                    }
                    // The SDK dates compressed assets at publish time. Keep every header and compare all other values.
                    foreach (var app in apps)
                    {
                        var key = $"{app}/{app}.staticwebassets.endpoints.json";
                        var document = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(output, key)))!;
                        foreach (var endpoint in document["Endpoints"]!.AsArray())
                        {
                            foreach (var header in endpoint!["ResponseHeaders"]!.AsArray())
                            {
                                if ((string?)header!["Name"] == "Last-Modified")
                                {
                                    header["Value"] = string.Empty;
                                }
                            }
                        }
                        files[key] = document.ToJsonString();
                    }
                    expected ??= files;
                    if (!expected.SequenceEqual(files))
                    {
                        Assert.Fail($"Publish differed from dotnet: {string.Join(", ", expected.Except(files).Concat(files.Except(expected)).Take(5).Select(p => p.Key))}");
                    }
                }

                TestContext.Current!.Output.WriteLine($"{scenario}: {label}, {state}");
                var run = Timed.Run(Iterations, Path.Combine(temp, "BenchmarkDotNet"), new Side(Setup, Publish, Verify), publish: true);
                rows.Add($"| {label} | {state} | {run.Plain:F3} s | {string.Join("<br>", load)} |");
            }
        }
        var report = $"""
            ### Publish {count} web app(s)

            {Iterations} iterations, {Environment.ProcessorCount} processors, {expected!.Count} matching files per publish (ignoring generated Last-Modified dates)

            | command | SDK image cache | median | machine load and sampled memory by iteration |
            |---|---|---:|---|
            {string.Join('\n', rows)}

            """;
        File.WriteAllText(Path.Combine(TestContext.ResultsDirectory, $"bench-{scenario}.md"), report);
        TestContext.Current!.Output.WriteLine(report);
    }

    private static long AnonymousMemory()
    {
        var v2 = File.Exists("/sys/fs/cgroup/memory.stat");
        var path = v2 ? "/sys/fs/cgroup/memory.stat" : "/sys/fs/cgroup/memory/memory.stat";
        if (!File.Exists(path))
        {
            return 0;
        }
        var key = v2 ? "anon " : "total_rss ";
        var line = File.ReadLines(path).FirstOrDefault(l => l.StartsWith(key, StringComparison.Ordinal));
        return line == null ? 0 : long.Parse(line.AsSpan(key.Length), CultureInfo.InvariantCulture);
    }

    private static SortedDictionary<string, string> PublishHashes(string root)
    {
        var hashes = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            using var stream = File.OpenRead(file);
            hashes.Add(Path.GetRelativePath(root, file).Replace('\\', '/'), Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)));
        }
        return hashes;
    }

    private static void VerifyArchive(string path, SortedDictionary<string, string> files)
    {
        using var archive = File.OpenRead(path);
        using var manifestReader = new System.Formats.Tar.TarReader(archive, leaveOpen: true);
        var manifest = Entry(manifestReader, "manifest.json");
        using var json = System.Text.Json.JsonDocument.Parse(manifest);
        var layers = json.RootElement[0].GetProperty("Layers");
        archive.Position = 0;
        using var reader = new System.Formats.Tar.TarReader(archive);
        var layer = Entry(reader, layers[layers.GetArrayLength() - 1].GetString()!);
        using var gzip = new System.IO.Compression.GZipStream(layer, System.IO.Compression.CompressionMode.Decompress);
        using var payload = new System.Formats.Tar.TarReader(gzip);
        var remaining = new Dictionary<string, string>(files, StringComparer.Ordinal);
        while (payload.GetNextEntry() is { } entry)
        {
            if (entry.DataStream is not { } data)
            {
                continue;
            }
            var name = entry.Name.TrimStart('.', '/');
            if (!name.StartsWith("app/", StringComparison.Ordinal) || !remaining.Remove("Web1/" + name[4..], out var hash)
                || hash != Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)))
            {
                Assert.Fail($"Unexpected archive payload: {name}");
            }
        }
        if (remaining.Count != 0)
        {
            Assert.Fail($"Missing archive payload: {remaining.Keys.First()}");
        }

        static Stream Entry(System.Formats.Tar.TarReader tar, string name)
        {
            while (tar.GetNextEntry() is { } entry)
            {
                if (entry.Name == name)
                {
                    return entry.DataStream!;
                }
            }
            throw new InvalidDataException($"Missing archive entry: {name}");
        }
    }

    private static HashSet<GeneratedRepo.Project> EditApi(GeneratedRepo clone)
    {
        var leaf = WidestLeaf(clone);
        clone.ApiEdit(leaf);
        return clone.Dependents(leaf);
    }

    private static GeneratedRepo.Project WidestLeaf(GeneratedRepo repo) =>
        repo.Libraries.Where(p => p.Layer == 0).MaxBy(p => repo.Dependents(p).Count)!;

    // shortcut: multi-targeting off, since net10.0;net11.0 needs SDK 11, which only the net11.0 host loads, and the
    // numbers are on SDK 10. Pass multiTargetEvery: 5 when the benchmark moves to -f net11.0.
    private GeneratedRepo Generate(string name) => GeneratedRepo.Generate(Path.Combine(temp, name), Count);

    // MIDA_BENCH_BUCKET, gs://<bucket>[/<prefix>], puts a bucket behind every cache, as CI has it. Each cache directory
    // gets a prefix of its own, under one for this process.
    internal static readonly string? Bucket = Environment.GetEnvironmentVariable("MIDA_BENCH_BUCKET") is { Length: > 0 } bucket
        ? $"{bucket.TrimEnd('/')}/bench/{Guid.NewGuid():N}"
        : null;

    /// <summary>For a report: where a filled cache comes from.</summary>
    internal static string Through => Bucket is null
        ? string.Empty
        : ", through a bucket: filled runs are read-only with no persistent local cache";

    internal static string[] Caches(string cache) => ["--cache", Bucket is null ? cache : Remote(cache)];

    internal static string CacheSize(string cache) => Bucket is null
        ? $", cache {Directory.EnumerateFiles(cache, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length) / 1_000_000} MB"
        : string.Empty;

    /// <summary>Read a local copy or the writer's bucket prefix, read-only as on a pull request.</summary>
    internal static string[] FromFilled(string filled, string cache) => Bucket is null
        ? ["--cache", cache]
        : ["--cache", Remote(filled), "--read-only"];

    private static string Remote(string cache) => $"{Bucket}/{Path.GetFileName(Path.GetDirectoryName(cache))}/{Path.GetFileName(cache)}";

    // CI names the packed tool it installed, which is what users run. Without one, the build beside the tests runs.
    internal static (int ExitCode, string Output) RunMida(string root, string solution, string[] caches, string verb, params string[] arguments)
    {
        string[] build = [verb, solution, .. caches, .. arguments];
        return Environment.GetEnvironmentVariable("MIDA_BENCH_TOOL") is { Length: > 0 } tool
            ? Start(tool, root, null, build)
            : Run(root, null, [Path.Combine(AppContext.BaseDirectory, "Mida.dll"), .. build]);
    }

    internal static string Mida(string root, string solution, string[] caches, string verb = "build", params string[] arguments)
    {
        var (exitCode, output) = RunMida(root, solution, caches, verb, arguments);
        if (exitCode != 0)
        {
            Assert.Fail(output);
        }

        return output;
    }

    /// <summary>
    /// Times a clean clone, which <paramref name="edit"/> changes and says which projects must then miss. With the
    /// verb test, the test projects that reference any of those must run: a test key has no early cutoff.
    /// </summary>
    private async Task Measure(bool filled, Func<GeneratedRepo, IReadOnlyCollection<GeneratedRepo.Project>> edit, string verb = "build", [CallerMemberName] string scenario = "")
    {
        string[] plainArguments = verb == "test" ? ["test", "--solution", "Repo.slnx"] : [verb, "Repo.slnx"];
        // Package downloads and dotnet's first-run setup are not what is measured, so a small repo pays for them first.
        Dotnet(GeneratedRepo.Generate(Path.Combine(temp, "prime"), 8).Root, null, "restore", "Repo.slnx");

        // What an earlier CI run left: the cache a runner restores before it builds its own clean clone at another path.
        var filledCache = Path.Combine(temp, "cache");
        // A built checkout goes as soon as it is timed: at 1024 projects a hosted runner's disk held six of them, not seven.
        if (filled)
        {
            var writer = Generate("a");
            Mida(writer.Root, "Repo.slnx", Caches(filledCache), verb);
            Directory.Delete(writer.Root, recursive: true);
        }

        // The same repo without mida, on the same machine: seconds differ between machines, the ratio to this far less.
        GeneratedRepo baseline = null!, clone = null!;
        IReadOnlyCollection<GeneratedRepo.Project> missed = [];
        var (cache, before, plainLoads) = (filledCache, Array.Empty<long>(), new List<string>());
        var runs = new List<(string Output, string Load, string Expected, string? Tests)>();
        var plainSide = new Side(
            () => (baseline, before) = (Generate("baseline"), ShutDown()),
            () => Dotnet(baseline.Root, null, plainArguments),
            _ =>
            {
                plainLoads.Add(Load(before));
                Directory.Delete(baseline.Root, recursive: true);
            });
        var midaSide = new Side(
            () =>
            {
                // Its own copy of the cache, since a run with misses adds to it.
                cache = Path.Combine(temp, $"cache{runs.Count}");
                if (Bucket is null)
                {
                    Copy(filledCache, cache);
                }

                clone = Generate("some/deeper/path/b");
                missed = edit(clone);
                before = ShutDown();
            },
            () => Mida(clone.Root, "Repo.slnx", filled ? FromFilled(filledCache, cache) : Caches(cache), verb),
            output =>
            {
                var tests = clone.Projects.Count(p => p.IsTest);
                var pending = clone.Dependents(missed).Where(p => p.IsTest).ToList();
                var needed = verb == "test" ? clone.Dependencies(pending) : null;
                var misses = missed.Count(p => needed is null || needed.Contains(p.Name));
                runs.Add((output, Load(before), $"{(needed?.Count ?? Count) - misses} hits, {misses} misses", verb == "test" ? TestSummary(pending.Count, 0, tests - pending.Count) : null));
                Directory.Delete(clone.Root, recursive: true);
            });
        var timed = Timed.Run(Iterations, Path.Combine(temp, "BenchmarkDotNet"), plainSide, filled ? null : midaSide, filled ? midaSide : null);
        var (plain, seconds, timings) = (timed.Plain, filled ? timed.Filled : timed.Empty, timed.Table);

        // A run that hits or misses the wrong projects, or runs the wrong tests, has no time worth comparing.
        foreach (var run in runs)
        {
            await Assert.That(run.Output).Contains(run.Expected);
            if (run.Tests is not null)
            {
                await Assert.That(run.Output).Contains(run.Tests);
            }
        }

        var output = runs[^1].Output;
        var ratio = seconds / plain;
        // The pools share a CPU model and differ in processors, which change the ratio as much.
        var cpu = $"{Cpu()}, {Environment.ProcessorCount} processors";
        var path = Path.Combine(TestContext.ResultsDirectory, $"bench-{scenario}-{Count}");

        // CI puts the last run's files here. Unset, the directory is one that holds none.
        var previous = Path.Combine(Environment.GetEnvironmentVariable("MIDA_BENCH_PREVIOUS") ?? temp, Path.GetFileName(path));
        var change = "none";
        if (File.Exists(previous + ".ratio"))
        {
            var last = double.Parse(await File.ReadAllTextAsync(previous + ".ratio"), CultureInfo.InvariantCulture);

            // A ratio from other hardware says nothing about the commit, so that hardware is named: on another CPU model
            // with a disk half as fast, ApiEdit moved by 18% with mida unchanged.
            var lastCpu = File.Exists(previous + ".cpu") ? await File.ReadAllTextAsync(previous + ".cpu") : UnknownCpu;
            change = $"{last:F2} ({(ratio - last) / last:+0%;-0%}){(lastCpu == cpu ? string.Empty : $", on {lastCpu}")}";
        }

        var result = SummaryLines(output);
        var table = $"""
            | scenario | projects | dotnet {verb} | mida {verb} | mida / dotnet | last run | result |
            |---|---|---|---|---|---|---|
            | {scenario} | {Count} | {plain:F1} s | {seconds:F1} s | {ratio:F2} | {change} | {result} |

            Medians of {Iterations} runs under BenchmarkDotNet{CacheSize(cache)}{Through}, {RuntimeInformation.OSDescription} {RuntimeInformation.OSArchitecture}, {Environment.ProcessorCount} processors, {cpu}

            {timings}

            | run | machine meanwhile, dotnet {verb} | machine meanwhile, mida {verb} |
            |---|---|---|
            {string.Join('\n', runs.Select((r, i) => $"| {i + 1} | {plainLoads[i]} | {r.Load} |"))}

            """;
        await File.WriteAllTextAsync(path + ".md", table);
        await File.WriteAllTextAsync(path + ".ratio", ratio.ToString("F3", CultureInfo.InvariantCulture));
        await File.WriteAllTextAsync(path + ".cpu", cpu);
        TestContext.Current!.Output.WriteLine($"{path}.md\n{table}");
    }

    /// <summary>The machine's ticks so far, for <see cref="Load"/>.</summary>
    private long[] ShutDown() => ShutDown(temp);

    internal static long[] ShutDown(string directory)
    {
        // A CI runner starts with no build servers, and a compiler server left by the run before would flatter this one.
        Run(directory, null, "build-server", "shutdown");
        return CpuTicks();
    }

    /// <summary>
    /// What the whole machine did since <paramref name="before"/>, which tells a slow disk or a crowded host from slow
    /// code: on hosted runners one commit's Fresh ratio moved by 23%. Empty off Linux.
    /// </summary>
    internal static string Load(long[] before)
    {
        if (before.Length == 0)
        {
            return string.Empty;
        }

        // Of the numbers on the first line of /proc/stat, the fourth, fifth and eighth are idle, iowait and steal.
        var ticks = CpuTicks().Zip(before, (now, was) => now - was).ToArray();
        double total = ticks.Sum();
        var available = File.ReadLines("/proc/meminfo").First(l => l.StartsWith("MemAvailable:", StringComparison.Ordinal));
        var gigabytes = long.Parse(available.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1], CultureInfo.InvariantCulture) / 1048576.0;
        return $"{100 * (total - ticks[3] - ticks[4]) / total:F0}% busy, {100 * ticks[4] / total:F0}% iowait, {100 * ticks[7] / total:F0}% steal, {gigabytes:F1} GB available after";
    }

    private static long[] CpuTicks() => File.Exists("/proc/stat")
        ? [.. File.ReadLines("/proc/stat").First().Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Take(8).Select(t => long.Parse(t, CultureInfo.InvariantCulture))]
        : [];

    // Only Linux on x64 names the model there.
    private static string Cpu() =>
        (File.Exists("/proc/cpuinfo") ? File.ReadLines("/proc/cpuinfo").FirstOrDefault(l => l.StartsWith("model name", StringComparison.Ordinal)) : null)
            ?.Split(':', 2)[1].Trim() ?? UnknownCpu;

    internal static void Copy(string source, string destination)
    {
        foreach (var file in Directory.Exists(source) ? Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories) : [])
        {
            var target = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }
}
