using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using static Mida.Tests.TestRepo;

namespace Mida.Tests;

/// <summary>Real builds and real test runs. The Tests project hits on a library's body edit, which is the stale-copy trap.</summary>
public sealed class CacheEndToEndTests : IDisposable
{
    private const string AllHits = "5 hits, 0 misses";

    private readonly string temp = Temp();

    [ClassDataSource<GcsEmulator>(Shared = SharedType.PerTestSession)]
    public required GcsEmulator Emulator { get; init; }

    public void Dispose() => Directory.Delete(temp, recursive: true);

    // Outside git the implementation names the checkout, so netstandard2.0, which has no reference assembly by default, needs one.
    private const string MultiTarget =
        "<TargetFrameworks>net10.0;netstandard2.0</TargetFrameworks><ProduceReferenceAssembly>true</ProduceReferenceAssembly><LangVersion>latest</LangVersion>";

    private string Checkout(string relativePath, bool multiTarget = false)
    {
        var root = TestRepo.Checkout(Path.Combine(temp, relativePath));
        Write(root, "Repo.slnx", Solution("Tests"));
        Write(root, "Directory.Packages.props", """
            <Project>
              <ItemGroup>
                <PackageVersion Include="Newtonsoft.Json" Version="13.0.3" />
                <PackageVersion Include="TUnit" Version="1.81.5" />
              </ItemGroup>
            </Project>
            """);
        Write(root, "LibB/LibB.csproj", Project("""
            <PackageReference Include="Newtonsoft.Json" />
            <None Update="data.txt" CopyToOutputDirectory="PreserveNewest" />
            """).Replace("<TargetFramework>net10.0</TargetFramework>", multiTarget ? MultiTarget : "<TargetFramework>net10.0</TargetFramework>", StringComparison.Ordinal));
        Write(root, "LibB/data.txt", "data");
        Write(root, "Tests/Tests.csproj", Project(
            Reference("LibA") + """<PackageReference Include="TUnit" />""",
            "<OutputType>Exe</OutputType><ImplicitUsings>enable</ImplicitUsings>"));
        Write(root, "Tests/Cover.cs", """
            public class Cover
            {
                [Test]
                public async Task Name() => await Assert.That(LibA.A.Name()).IsEqualTo("b");

                [Test]
                public async Task Data() => await Assert.That(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "data.txt"))).IsEqualTo("data");
            }
            """);
        return root;
    }

    // No solution: the default finds the only one in the directory.
    private string Build(string root, params string[] arguments) =>
        Dotnet(root, null, [Path.Combine(AppContext.BaseDirectory, "Mida.dll"), "build", "--cache", Path.Combine(temp, "cache"), .. arguments]);

    private static (int ExitCode, string Output) RunTests(string root, params string[] arguments) =>
        Run(root, null, ["test", "--project", "Tests/Tests.csproj", "--no-build", .. arguments]);

    private static void Edit(string root, string file, string find, string replace)
    {
        var path = Path.Combine(root, file);
        var content = File.ReadAllText(path);
        if (!content.Contains(find, StringComparison.Ordinal))
        {
            Assert.Fail($"{find} is not in {file}");
        }

        File.WriteAllText(path, content.Replace(find, replace, StringComparison.Ordinal));
    }

    private static async Task AssertTestsPass(string root)
    {
        var (exitCode, output) = RunTests(root);
        await Assert.That(exitCode).IsEqualTo(0).Because(output);
    }

    private static async Task AssertTestsFailOn(string root, string edited)
    {
        var (exitCode, output) = RunTests(root);
        await Assert.That(exitCode).IsNotEqualTo(0).Because(output);
        await Assert.That(output).Contains(edited);
    }

    [Test]
    [Arguments(false, "0 hits, 5 misses", AllHits)]
    [Arguments(true, "0 hits, 7 misses", "7 hits, 0 misses")]
    public async Task CleanCloneAtAnotherPathIsAllHitsAndItsTestsPass(bool multiTarget, string first, string second)
    {
        await Assert.That(Build(Checkout("a", multiTarget))).Contains(first);

        var clone = Checkout("some deeper/path (b)", multiTarget);
        var output = Build(clone);
        await Assert.That(output).Contains(second);
        await Assert.That(output).DoesNotContain("without a key");
        await Assert.That(output).Contains("Graph from the store, restore skipped");
        await AssertTestsPass(clone);
    }

    // One framework in TargetFrameworks. Such a project has an outer node and one inner node, and both are cached.
    [Test]
    public async Task OneFrameworkInTargetFrameworksIsCached()
    {
        string Single(string relativePath)
        {
            var root = Checkout(relativePath);
            // LibB is a normal reference of LibA, and Gen its build-time one.
            foreach (var project in new[] { "LibB", "Gen" })
            {
                Edit(root, $"{project}/{project}.csproj", "<TargetFramework>net10.0</TargetFramework>", "<TargetFrameworks>net10.0</TargetFrameworks>");
            }

            return root;
        }

        await Assert.That(Build(Single("a"))).Contains("0 hits, 7 misses");

        var clone = Single("some deeper/path (b)");
        await Assert.That(Build(clone)).Contains("7 hits, 0 misses");
        await AssertTestsPass(clone);

        // A body edit of the build-time reference misses its inner node and all above it: their keys hold that node's key,
        // which the outer node's key does not. The outer node and LibB's two hit.
        Edit(clone, "Gen/G.cs", "\"g\"", "\"edited\"");
        await Assert.That(Build(clone)).Contains("3 hits, 4 misses");

        // A body edit of the library misses its inner node alone and reaches the tests through hits.
        Edit(clone, "LibB/B.cs", """=> "b";""", """=> "edited";""");
        await Assert.That(Build(clone)).Contains("6 hits, 1 misses");
        await AssertTestsFailOn(clone, "edited");
    }

    // A hit writes no package: with TargetFrameworks pack runs in the outer build, which replays target results, and with
    // TargetFramework the package lands in bin/Debug, outside the outputs a hit restores. So no node of LibB has a key.
    [Test]
    [Arguments("<TargetFrameworks>net10.0</TargetFrameworks>", 2)]
    [Arguments("<TargetFramework>net10.0</TargetFramework>", 1)]
    public async Task ProjectThatPacksOnBuildIsBuiltAndKeepsItsPackage(string framework, int nodes)
    {
        string Packing(string relativePath)
        {
            var root = Checkout(relativePath);
            Edit(root, "LibB/LibB.csproj", "<TargetFramework>net10.0</TargetFramework>", $"{framework}<GeneratePackageOnBuild>True</GeneratePackageOnBuild>");
            return root;
        }

        var first = Build(Packing("a"));
        var clone = Packing("some deeper/path (b)");
        var output = Build(clone);

        var packages = Directory.GetFiles(Path.Combine(clone, "LibB", "bin"), "*.nupkg", SearchOption.AllDirectories);
        await Assert.That(packages.Length).IsEqualTo(1).Because(output);
        using (var package = ZipFile.OpenRead(packages[0]))
        {
            using var packed = new MemoryStream();
            await using (var entry = await package.GetEntry("lib/net10.0/LibB.dll")!.OpenAsync())
            {
                await entry.CopyToAsync(packed);
            }

            await Assert.That(packed.ToArray().SequenceEqual(File.ReadAllBytes(Path.Combine(clone, "LibB", "bin", "Debug", "net10.0", "LibB.dll")))).IsTrue();
        }

        await Assert.That(first).Contains("0 hits, 4 misses");
        await Assert.That(output).Contains("4 hits, 0 misses");
        await Assert.That(output).Contains($"{nodes} nodes without a key: {nodes} packs on build");
        await AssertTestsPass(clone);
    }

    // LibA needs the generated source in obj/Debug/Scripts even when LibB hits.
    [Test]
    public async Task HitRestoresGeneratedCopySourceForRebuiltDependent()
    {
        string Writing(string relativePath)
        {
            var root = Checkout(relativePath);
            // Where such a file lands when a build SDK sets IntermediateOutputPath early, and a property takes it before
            // the .NET SDK appends the framework.
            Edit(root, "LibB/LibB.csproj", "</Project>", """
                  <PropertyGroup><GenDir>$(BaseIntermediateOutputPath)$(Configuration)/Scripts/</GenDir></PropertyGroup>
                  <ItemGroup><Content Include="$(GenDir)Gen.txt" CopyToOutputDirectory="PreserveNewest" Link="Scripts/Gen.txt" /></ItemGroup>
                  <Target Name="WriteGen" BeforeTargets="CoreCompile;GetCopyToOutputDirectoryItems">
                    <WriteLinesToFile File="$(GenDir)Gen.txt" Lines="gen" Overwrite="true" WriteOnlyWhenDifferent="true" />
                  </Target>
                </Project>
                """);
            return root;
        }

        var writer = Writing("a");
        Write(writer, "LibB/obj/Debug/Scripts/unrelated.txt", "stale");
        await Assert.That(Build(writer)).Contains("0 hits, 5 misses");
        var clone = Writing("some deeper/path (b)");
        Edit(clone, "LibA/A.cs", "=> LibB.B.Name();", "=> LibB.B.Name() + string.Empty;");
        var output = Build(clone);

        await Assert.That(output).Contains("4 hits, 1 misses");
        await Assert.That(File.Exists(Path.Combine(clone, "LibB/obj/Debug/Scripts/unrelated.txt"))).IsFalse();
        await Assert.That(File.ReadAllText(Path.Combine(clone, "LibB/obj/Debug/Scripts/Gen.txt")).Trim()).IsEqualTo("gen");
        await Assert.That(File.ReadAllText(Path.Combine(clone, "LibA", "bin", "Debug", "net10.0", "Scripts", "Gen.txt")).Trim()).IsEqualTo("gen");
        await AssertTestsPass(clone);

        var existing = Writing("existing");
        Write(existing, "LibB/obj/Debug/Scripts/Gen.txt", "preexisting");
        await Assert.That(Build(existing)).Contains("existed before the build");
    }

    [Test]
    public async Task StoredManifestsHaveNoMachinePaths()
    {
        var writer = Checkout("a");
        await Assert.That(Build(writer)).Contains("0 hits, 5 misses");
        // Replayed target results with package paths would need a {NugetPackageRoot} token. This root exists here, so only this check sees one.
        var root = Environment.GetEnvironmentVariable("NUGET_PACKAGES")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
        var manifests = Directory.GetFiles(Path.Combine(temp, "cache", "v3", "ac"));
        await Assert.That(manifests).IsNotEmpty();
        await Assert.That(manifests.Select(File.ReadAllText).Where(m => m.Contains(root, StringComparison.OrdinalIgnoreCase))).IsEmpty();
        await Assert.That(manifests.Select(File.ReadAllText).Where(m => m.Contains(writer + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))).IsEmpty();
    }

    [Test]
    public async Task CloneOnAnotherMachineHitsThroughTheBucket()
    {
        var bucket = $"gs://{Emulator.Bucket}/{Emulator.Prefix()}";
        string[] mida = [Path.Combine(AppContext.BaseDirectory, "Mida.dll"), "build", "Repo.slnx", "--cache", bucket];
        await Assert.That(Dotnet(Checkout("a"), null, mida)).Contains("0 hits, 5 misses");

        var clone = Checkout("b");
        var packages = Path.Combine(temp, "packages");
        var output = Dotnet(clone, packages, mida);
        await Assert.That(output).Contains(AllHits);

        var (exitCode, testOutput) = Run(clone, packages, "test", "--project", "Tests/Tests.csproj", "--no-build");
        await Assert.That(exitCode).IsEqualTo(0).Because(testOutput);

        // A third machine with the writer's package folder: the graph and the restore outputs come through the bucket as well.
        var third = Checkout("c");
        (exitCode, output) = Start("dotnet", third, null, new Dictionary<string, string> { ["MIDA_TIMINGS"] = "1" }, mida);
        await Assert.That(exitCode).IsEqualTo(0).Because(output);
        await Assert.That(output).Contains("solution entries: 5").Because(output);
        await Assert.That(output).Contains("Graph from the store, restore skipped");
        await Assert.That(output).Contains(AllHits);
        await AssertTestsPass(third);
    }

    [Test]
    public async Task PackagingAfterABucketHitCanOverwriteTheRestoredAssemblyAndSymbols()
    {
        var bucket = $"gs://{Emulator.Bucket}/{Emulator.Prefix()}";
        string[] mida = [Path.Combine(AppContext.BaseDirectory, "Mida.dll"), "build", "--cache", bucket];
        string Library(string name)
        {
            var root = Path.Combine(temp, name);
            Write(root, "Repo.slnx", """<Solution><Project Path="Lib/Lib.csproj" /></Solution>""");
            Write(root, "Lib/Lib.csproj", Project(string.Empty, "<GenerateDocumentationFile>true</GenerateDocumentationFile>"));
            Write(root, "Lib/Lib.cs", "internal class Lib {}");
            return root;
        }

        await Assert.That(Dotnet(Library("writer"), null, mida)).Contains("0 hits, 1 misses");
        var clone = Library("clone");
        await Assert.That(Dotnet(clone, null, mida)).Contains("1 hits, 0 misses");
        Write(clone, "Lib/Lib.cs", "internal class Changed {}");
        Dotnet(clone, null, [.. mida, "-p:GeneratePackageOnBuild=true"]);
        await Assert.That(Directory.GetFiles(Path.Combine(clone, "Lib", "bin"), "*.nupkg", SearchOption.AllDirectories)).IsNotEmpty();
    }

    [Test]
    public async Task TestPassOnAnotherMachineComesThroughTheBucket()
    {
        var bucket = $"gs://{Emulator.Bucket}/{Emulator.Prefix()}";
        string[] mida = [Path.Combine(AppContext.BaseDirectory, "Mida.dll"), "test", "--cache", bucket];
        var output = Dotnet(Checkout("a"), null, mida);
        await Assert.That(output).Contains(TestSummary(1, 0, 0));

        var clone = Checkout("b");
        var (exitCode, replay) = Start("dotnet", clone, null, new Dictionary<string, string> { ["MIDA_TIMINGS"] = "1" }, [.. mida, "--read-only"]);
        await Assert.That(exitCode).IsEqualTo(0).Because(replay);
        output = replay;
        await Assert.That(output).Contains("solution entries: 1").Because(output);
        await Assert.That(output).Contains("0 hits, 0 misses");
        await Assert.That(output).Contains(TestSummary(0, 0, 1));
        await Assert.That(Directory.Exists(Path.Combine(clone, "Tests", "bin"))).IsFalse();
    }

    // A task in mida's process binds to mida's copies of assemblies the SDK also ships, such as System.CodeDom, and fails.
    [Test]
    public async Task NoTargetRunsInMidasProcess()
    {
        var root = Checkout("a");
        Write(root, "Directory.Build.targets", """
            <Project>
              <Target Name="NotInMida" BeforeTargets="CollectPackageReferences;CoreCompile">
                <Error Condition="$([System.Environment]::CommandLine.Contains('Mida.dll'))" Text="Ran in mida's process" />
              </Target>
            </Project>
            """);

        await Assert.That(Build(root)).Contains("0 hits, 5 misses");
    }

    [Test]
    public async Task ReadOnlyRunStoresNothing()
    {
        var root = Checkout("a");
        await Assert.That(Build(root, "--read-only")).Contains("0 hits, 5 misses");

        await Assert.That(Build(root, "--read-only")).Contains("0 hits, 5 misses");
    }

    [Test]
    public async Task ReleaseCloneIsAllHitsAndItsTestsPass()
    {
        await Assert.That(Build(Checkout("a"), "-c", "Release")).Contains("0 hits, 5 misses");

        var clone = Checkout("b");
        await Assert.That(Build(clone, "-c", "Release")).Contains(AllHits);

        var (exitCode, output) = RunTests(clone, "-c", "Release");
        await Assert.That(exitCode).IsEqualTo(0).Because(output);
    }

    [Test]
    [Arguments("LibB/B.cs", """=> "b";""", """=> "edited";""", "4 hits, 1 misses", false)]
    [Arguments("LibB/data.txt", "data", "edited", "1 hits, 4 misses", false)]
    [Arguments("LibB/B.cs", """=> "b";""", """=> "edited";""", "5 hits, 2 misses", true)]
    [Arguments("LibB/data.txt", "data", "edited", "1 hits, 6 misses", true)]
    public async Task EditReachesTestsWhenTheLibraryMisses(string file, string find, string replace, string expected, bool multiTarget)
    {
        var root = Checkout("a", multiTarget);
        Build(root);

        Edit(root, file, find, replace);

        await Assert.That(Build(root)).Contains(expected);
        await AssertTestsFailOn(root, "edited");
    }

    // Stamps versions at build time from a file outside the key, the way version tools do from git.
    private const string StampVersion = """
        <Target Name="StampVersion" BeforeTargets="GetAssemblyVersion">
          <ReadLinesFromFile File="version.txt"><Output TaskParameter="Lines" PropertyName="Stamped" /></ReadLinesFromFile>
          <PropertyGroup>
            <FileVersion>$(Stamped)</FileVersion>
            <InformationalVersion>$(Stamped)-alpha.1</InformationalVersion>
            <AssemblyVersion>$([System.Version]::Parse($(Stamped)).Major).0.0.0</AssemblyVersion>
          </PropertyGroup>
        </Target>
        </Project>
        """;

    [Test]
    [Arguments("1.0.1", "4 hits, 1 misses")]
    // A lower AssemblyVersion than a dependent was built against fails to load, so it must miss.
    [Arguments("2.0.0", "1 hits, 4 misses")]
    public async Task BodyEditUnderAStampedVersionMissesDependentsOnlyOnAnAssemblyVersionChange(string version, string expected)
    {
        var root = Checkout("a");
        Edit(root, "LibB/LibB.csproj", "</Project>", StampVersion);
        Write(root, "LibB/version.txt", "1.0.0");
        Build(root);

        Write(root, "LibB/version.txt", version);
        Edit(root, "LibB/B.cs", """=> "b";""", """=> "edited";""");

        await Assert.That(Build(root)).Contains(expected);
        await AssertTestsFailOn(root, "edited");
    }

    [Test]
    [Arguments("LibB/B.cs", """=> "b";""", """=> "edited";""", false)]
    [Arguments("LibB/data.txt", "data", "edited", false)]
    [Arguments("LibB/B.cs", """=> "b";""", """=> "edited";""", true)]
    [Arguments("LibB/data.txt", "data", "edited", true)]
    public async Task EditReachesTestsWhenTheLibraryHitsFromANewerEntryThanItsDependents(string file, string find, string replace, bool multiTarget)
    {
        var writer = Checkout("a", multiTarget);
        Build(writer);
        Edit(writer, file, find, replace);
        Build(writer);

        var clone = Checkout("b", multiTarget);
        Edit(clone, file, find, replace);

        await Assert.That(Build(clone)).Contains(multiTarget ? "7 hits, 0 misses" : AllHits);
        await AssertTestsFailOn(clone, "edited");
    }

    [Test]
    public async Task PerFrameworkContentEditInOneFrameworkReachesDependent()
    {
        const string PerFrameworkData = """
            <Target Name="GenerateData" BeforeTargets="AssignTargetPaths;GetCopyToOutputDirectoryItems">
              <Copy SourceFiles="data-$(TargetFramework).txt" DestinationFiles="$(IntermediateOutputPath)data.txt" SkipUnchangedFiles="true" />
              <ItemGroup>
                <ContentWithTargetPath Include="$(IntermediateOutputPath)data.txt" TargetPath="data.txt" CopyToOutputDirectory="PreserveNewest" />
              </ItemGroup>
            </Target>
            </Project>
            """;
        string MultiWithPerFrameworkData(string relativePath)
        {
            var root = Checkout(relativePath, multiTarget: true);
            Edit(root, "LibB/LibB.csproj", """<None Update="data.txt" CopyToOutputDirectory="PreserveNewest" />""", string.Empty);
            Edit(root, "LibB/LibB.csproj", "</Project>", PerFrameworkData);
            File.Delete(Path.Combine(root, "LibB", "data.txt"));
            Write(root, "LibB/data-net10.0.txt", "data");
            Write(root, "LibB/data-netstandard2.0.txt", "data");
            return root;
        }

        await Assert.That(Build(MultiWithPerFrameworkData("a"))).Contains("0 hits, 7 misses");

        var clone = MultiWithPerFrameworkData("b");
        await Assert.That(Build(clone)).Contains("7 hits, 0 misses");
        await AssertTestsPass(clone);

        // Only net10.0's generated content changes; netstandard2.0's stays "data". Dependents must not hit with the stale copy.
        Edit(clone, "LibB/data-net10.0.txt", "data", "edited");
        await Assert.That(Build(clone)).Contains("1 hits, 6 misses");
        await AssertTestsFailOn(clone, "edited");

        // Once the two frameworks differ, DependencyCopies names net10.0's copy and a later edit hits with the new bytes.
        Edit(clone, "LibB/data-net10.0.txt", "edited", "second");
        await Assert.That(Build(clone)).Contains("5 hits, 2 misses");
        await AssertTestsFailOn(clone, "second");
    }

    [Test]
    public async Task MultiTargetedMixedBuildReplaysOuterAndInnerResults()
    {
        await Assert.That(Build(Checkout("a", multiTarget: true))).Contains("0 hits, 7 misses");

        var clone = Checkout("some deeper/path (b)", multiTarget: true);
        Edit(clone, "LibA/A.cs", "LibB.B.Name()", "LibB.B.Name() + string.Empty");
        var output = Build(clone);
        await Assert.That(output).Contains("6 hits, 1 misses");
        await AssertTestsPass(clone);
    }

    [Test]
    [Arguments("<AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath><IntermediateOutputPath>obj/Debug/$(TargetFramework)/</IntermediateOutputPath><AssemblyName>LibB-$(TargetFramework)</AssemblyName>", "3 shares output directories across target frameworks", false)]
    [Arguments("<DocumentationFile>bin/Debug/LibB-$(TargetFramework).xml</DocumentationFile>", "3 writes documentation outside its outputs", true)]
    public async Task MultiTargetedProjectWithSharedInnerOutputsIsLeftUnkeyed(string extraProperty, string reason, bool expectDependentsHit)
    {
        string Shared(string relativePath)
        {
            var root = Checkout(relativePath, multiTarget: true);
            Edit(root, "LibB/LibB.csproj", "<LangVersion>latest</LangVersion>", $"<LangVersion>latest</LangVersion>{extraProperty}");
            return root;
        }

        await Assert.That(Build(Shared("a"))).Contains("0 hits, 4 misses");

        var clone = Shared("some deeper/path (b)");
        var output = Build(clone);
        if (expectDependentsHit)
        {
            await Assert.That(output).Contains("4 hits, 0 misses");
        }

        await Assert.That(output).Contains($"3 nodes without a key: {reason}");
        await AssertTestsPass(clone);
    }

    [Test]
    public async Task MultiTargetedSingleInnerMissKeepsSiblingIntact()
    {
        var root = Checkout("a", multiTarget: true);
        Edit(root, "LibB/LibB.csproj", "</Project>", """
              <ItemGroup Condition="'$(TargetFramework)' != 'net10.0'">
                <Compile Remove="OnlyNet10.cs" />
              </ItemGroup>
              <ItemGroup>
                <None Remove="OnlyNet10.cs" />
              </ItemGroup>
            </Project>
            """);
        Write(root, "LibB/OnlyNet10.cs", "namespace LibB; internal static class OnlyNet10 { public static string V => \"1\"; }");
        await Assert.That(Build(root)).Contains("0 hits, 7 misses");

        var ns20Bytes = await File.ReadAllBytesAsync(Path.Combine(root, "LibB", "bin", "Debug", "netstandard2.0", "LibB.dll"));
        Write(root, "LibB/OnlyNet10.cs", "namespace LibB; internal static class OnlyNet10 { public static string V => \"2\"; }");
        await Assert.That(Build(root)).Contains("6 hits, 1 misses");
        await Assert.That(await File.ReadAllBytesAsync(Path.Combine(root, "LibB", "bin", "Debug", "netstandard2.0", "LibB.dll"))).IsEquivalentTo(ns20Bytes);
        await Assert.That(Build(root)).Contains("7 hits, 0 misses");
        await AssertTestsPass(root);
    }

    [Test]
    public async Task CopyOfARenamedDependencyTracksBodyEdits()
    {
        string WithCopy(string name)
        {
            var root = Checkout(name);
            Edit(root, "App/App.csproj", "</Project>", """
                <Target Name="Rename" AfterTargets="Build"><Copy SourceFiles="$(TargetDir)LibB.dll" DestinationFiles="$(TargetDir)renamed.dll" /></Target>
                </Project>
                """);
            return root;
        }

        Build(WithCopy("a"));
        var clone = WithCopy("b");
        Edit(clone, "LibB/B.cs", """=> "b";""", """=> "edited";""");
        Build(clone);

        var bin = Path.Combine(clone, "App", "bin", "Debug", "net10.0");
        await Assert.That(File.ReadAllBytes(Path.Combine(bin, "renamed.dll")).SequenceEqual(File.ReadAllBytes(Path.Combine(bin, "LibB.dll")))).IsTrue();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task TwoReferencesCopyingTheSamePathCacheTheFileMSBuildChose(bool generated, bool buildOnly)
    {
        string Clone(string name, string a, string b)
        {
            var root = Path.Combine(temp, name);
            Write(root, "global.json", GlobalJson);
            Write(root, "Repo.slnx", """<Solution><Project Path="App/App.csproj"/></Solution>""");
            var second = buildOnly ? """<ProjectReference Include="../B/B.csproj" ReferenceOutputAssembly="false" Private="false" />""" : Reference("B");
            Write(root, "App/App.csproj", Project(Reference("A") + second));
            var library = generated ? """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup><None Include="obj/generated.txt" TargetPath="data.txt" CopyToOutputDirectory="PreserveNewest"/></ItemGroup>
                  <Target Name="Generate" BeforeTargets="PrepareForBuild">
                    <Copy SourceFiles="seed.txt" DestinationFiles="obj/generated.txt"/>
                  </Target>
                </Project>
                """ : Project("""<None Update="seed.txt" TargetPath="data.txt" CopyToOutputDirectory="PreserveNewest" />""");
            Write(root, "A/A.csproj", library);
            Write(root, "B/B.csproj", library);
            Write(root, "A/seed.txt", a);
            Write(root, "B/seed.txt", b);
            return root;
        }

        static string Copied(string root) => File.ReadAllText(Path.Combine(root, "App/bin/Debug/net10.0/data.txt"));

        Build(Clone("same", "same", "same"));
        await Assert.That(Build(Clone("equal", "same", "same"))).Contains("3 hits, 0 misses");

        var other = buildOnly ? "same" : "second";
        var writer = Clone("writer", "first", other);
        Build(writer);
        await Assert.That(Copied(writer)).IsNotEqualTo("same");
        var reader = Clone("reader", "first", other);
        await Assert.That(Build(reader, "--read-only")).Contains("3 hits, 0 misses");
        await Assert.That(Copied(reader)).IsEqualTo(Copied(writer));
    }

    [Test]
    public async Task CopiedContentKeepsItsNameAndPermissions()
    {
        const string FileName = "Templates/project.assets.json";
        string WithCopy(string name)
        {
            var root = Checkout(name);
            Write(root, "App/App.csproj", Project(Reference("LibA") + $"""<None Update="{FileName}" CopyToOutputDirectory="Always" />"""));
            Write(root, $"App/{FileName}", "template");
            return root;
        }

        Build(WithCopy("a"));
        var clone = WithCopy("b");
        await Assert.That(Build(clone)).Contains(AllHits);
        var output = Path.Combine(clone, "App", "bin", "Debug", "net10.0", FileName);
        await Assert.That(File.ReadAllText(output)).IsEqualTo("template");

        if (!OperatingSystem.IsWindows())
        {
            var source = Path.Combine(clone, "App", FileName);
            File.SetUnixFileMode(source, File.GetUnixFileMode(source) | UnixFileMode.UserExecute);
            await Assert.That(Build(clone)).Contains("4 hits, 1 misses");
            await Assert.That(File.GetUnixFileMode(output).HasFlag(UnixFileMode.UserExecute)).IsTrue();
        }
    }

    // A project's own copy wins over a dependency's at the same path, so an edit to the dependency's must not reach it.
    [Test]
    public async Task OwnCopyIsNotTakenFromADependency()
    {
        string WithOwnData(string root)
        {
            Write(root, "App/App.csproj", Project(Reference("LibA") + """<None Update="data.txt" CopyToOutputDirectory="PreserveNewest" />"""));
            Write(root, "App/data.txt", "data");
            return root;
        }

        Build(WithOwnData(Checkout("a")));

        var clone = WithOwnData(Checkout("b"));
        Edit(clone, "LibB/data.txt", "data", "edited");
        await Assert.That(Build(clone)).Contains("1 hits, 4 misses");

        await Assert.That(File.ReadAllText(Path.Combine(clone, "App", "bin", "Debug", "net10.0", "data.txt"))).IsEqualTo("data");
    }

    // A file a target writes to bin/ is in no dependent's key, so the dependent hits while the dependency's file changes.
    [Test]
    public async Task OwnCopyIsNotTakenFromAFileADependencyGenerates()
    {
        const string Generate = """
            <Target Name="Generate" AfterTargets="Build"><Copy SourceFiles="B.cs" DestinationFiles="$(OutDir)gen.txt" /></Target>
            </Project>
            """;
        string WithGenerated(string root)
        {
            Edit(root, "LibB/LibB.csproj", "</Project>", Generate);
            Write(root, "App/App.csproj", Project(Reference("LibA") + """<None Update="gen.txt" CopyToOutputDirectory="PreserveNewest" />"""));
            File.Copy(Path.Combine(root, "LibB", "B.cs"), Path.Combine(root, "App", "gen.txt"));
            return root;
        }

        Build(WithGenerated(Checkout("a")));

        var clone = WithGenerated(Checkout("b"));
        Edit(clone, "LibB/B.cs", """=> "b";""", """=> "edited";""");
        await Assert.That(Build(clone)).Contains("4 hits, 1 misses");

        await Assert.That(File.ReadAllText(Path.Combine(clone, "App", "bin", "Debug", "net10.0", "gen.txt"))).DoesNotContain("edited");
    }

    [Test]
    public async Task HitRemovesOutputsOfAnotherRevisionAndKeepsDependentsHitting()
    {
        var root = Checkout("a");
        Build(root);
        const string Copied = """<None Update="data.txt" CopyToOutputDirectory="PreserveNewest" />""";

        Edit(root, "LibB/LibB.csproj", Copied, Copied + """<None Update="extra.txt" CopyToOutputDirectory="PreserveNewest" />""");
        Write(root, "LibB/extra.txt", "extra");
        Build(root);
        var extra = Path.Combine(root, "Tests", "bin", "Debug", "net10.0", "extra.txt");
        await Assert.That(File.Exists(extra)).IsTrue();

        Edit(root, "LibB/LibB.csproj", """<None Update="extra.txt" CopyToOutputDirectory="PreserveNewest" />""", string.Empty);
        File.Delete(Path.Combine(root, "LibB", "extra.txt"));

        await Assert.That(Build(root)).Contains(AllHits);
        await Assert.That(File.Exists(extra)).IsFalse();
        await Assert.That(File.Exists(Path.Combine(root, "LibB", "bin", "Debug", "net10.0", "extra.txt"))).IsFalse();
        await AssertTestsPass(root);
    }

    [Test]
    public async Task MissDoesNotStoreWhatAHitRestored()
    {
        const string Copied = """<None Update="data.txt" CopyToOutputDirectory="PreserveNewest" />""";
        const string Extra = """<None Update="extra.txt" CopyToOutputDirectory="PreserveNewest" />""";
        void AddExtra(string root)
        {
            Edit(root, "LibB/LibB.csproj", Copied, Copied + Extra);
            Write(root, "LibB/extra.txt", "extra");
        }

        var writer = Checkout("a");
        AddExtra(writer);
        Build(writer);

        var clone = Checkout("b");
        AddExtra(clone);
        await Assert.That(Build(clone)).Contains(AllHits);
        var naming = ManifestsNaming("extra.txt");

        Edit(clone, "LibB/LibB.csproj", Extra, string.Empty);
        File.Delete(Path.Combine(clone, "LibB", "extra.txt"));
        Build(clone);

        await Assert.That(File.Exists(Path.Combine(clone, "Tests", "bin", "Debug", "net10.0", "extra.txt"))).IsFalse();
        await AssertTestsPass(clone);
        await Assert.That(ManifestsNaming("extra.txt")).IsEqualTo(naming);
    }

    private int ManifestsNaming(string file) =>
        Directory.GetFiles(Path.Combine(temp, "cache", "v3", "ac")).Count(manifest => File.ReadAllText(manifest).Contains(file, StringComparison.Ordinal));

    [Test]
    public async Task FilesInAnOutDirOutsideBinAndObjSurvive()
    {
        var root = Path.Combine(temp, "a");
        Write(root, "Lib/Lib.csproj", Project(string.Empty, "<OutDir>out/</OutDir>"));
        Write(root, "Lib/C.cs", "public static class C { }");
        Write(root, "Repo.slnx", """<Solution><Project Path="Lib/Lib.csproj" /></Solution>""");
        var readme = Path.Combine(root, "Lib", "out", "README.md");
        Write(root, "Lib/out/README.md", "kept");

        await Assert.That(Build(root)).Contains("0 hits, 1 misses");
        await Assert.That(File.Exists(readme)).IsTrue();

        Edit(root, "Lib/C.cs", "class C", "class Edited");
        await Assert.That(Build(root)).Contains("0 hits, 1 misses");
        await Assert.That(File.Exists(readme)).IsTrue();

        // No build wrote it, so it is no output: a hit elsewhere would write this checkout's copy over that one's.
        await Assert.That(ManifestsNaming("README.md")).IsEqualTo(0);
    }

    // A test project that starts a web host: it takes its web root only from a wwwroot that exists. With one
    // framework in TargetFrameworks the outer build makes bin/Debug/wwwroot as well, outside every output directory.
    [Test]
    [Arguments("<TargetFramework>net10.0</TargetFramework>", "5 hits", false)]
    [Arguments("<TargetFrameworks>net10.0</TargetFrameworks>", "6 hits", true)]
    public async Task EmptyDirectoryTheBuildMakesIsThereAfterAHit(string framework, string hits, bool outer)
    {
        string Making(string relativePath)
        {
            var root = Checkout(relativePath);
            Edit(root, "Tests/Tests.csproj", "<TargetFramework>net10.0</TargetFramework>", framework);
            Edit(root, "Tests/Tests.csproj", "</Project>", """
                  <Target Name="MakeWebRoot" BeforeTargets="Build"><MakeDir Directories="$(OutputPath)wwwroot" /></Target>
                </Project>
                """);
            return root;
        }

        Build(Making("a"));
        var clone = Making("b");

        await Assert.That(Build(clone)).Contains($"{hits}, 0 misses");
        foreach (var directory in outer ? new[] { "net10.0/wwwroot", "wwwroot" } : ["net10.0/wwwroot"])
        {
            await Assert.That(Directory.Exists(Path.Combine(clone, "Tests", "bin", "Debug", directory))).IsTrue().Because(directory);
        }
    }

    // A web app that copies translations from packages into Localization/ and makes wwwroot/, in its own directory.
    // The second build in the writer finds both there already, and still stores them.
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task BuildThatWritesIntoItsSourceTreeIsStoredOnlyWhenItSaysWhere(bool declared)
    {
        string Writing(string relativePath)
        {
            var root = Checkout(relativePath);
            Edit(root, "LibB/LibB.csproj", "</Project>", $"""
                  <PropertyGroup>{(declared ? "<MidaSourceOutputs>Localization;wwwroot</MidaSourceOutputs>" : string.Empty)}</PropertyGroup>
                  <Target Name="WriteSource" AfterTargets="Build">
                    <MakeDir Directories="$(MSBuildProjectDirectory)/wwwroot" />
                    <Copy SourceFiles="data.txt" DestinationFolder="Localization/fr" SkipUnchangedFiles="true" />
                  </Target>
                </Project>
                """);
            return root;
        }

        var writer = Writing("a");
        var first = Build(writer);
        const string Edited = """=> "edited";""";
        Edit(writer, "LibB/B.cs", """=> "b";""", Edited);
        var output = Build(writer);

        var clone = Writing("b");
        Edit(clone, "LibB/B.cs", """=> "b";""", Edited);
        var hit = Build(clone);

        if (declared)
        {
            await Assert.That(output).DoesNotContain("not stored");
            await Assert.That(hit).Contains("5 hits, 0 misses");
            await Assert.That(File.ReadAllText(Path.Combine(clone, "LibB", "Localization", "fr", "data.txt"))).IsEqualTo("data");
            await Assert.That(Directory.Exists(Path.Combine(clone, "LibB", "wwwroot"))).IsTrue();
        }
        else
        {
            // Only a build that finds neither there yet can tell. The writer's second build finds both and stores, but under
            // a key with the copied file as an input, which the clone does not have yet: it misses and refuses again.
            // macOS names the temporary directory through /private, so only the end of the path is compared.
            await Assert.That(first).Contains($"{Path.Combine("a", "LibB", "LibB.csproj")} not stored: its build wrote");
            await Assert.That(hit).Contains("not stored: its build wrote");
        }
    }

    // A web app whose build runs it to write an API description into obj/, beside its intermediate directory.
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task BuildThatWritesIntoObjOutsideItsOutputsIsStoredOnlyWhenItSaysWhere(bool declared)
    {
        string Writing(string relativePath)
        {
            var root = Checkout(relativePath);
            Edit(root, "LibB/LibB.csproj", "</Project>", $"""
                  <PropertyGroup>{(declared ? "<MidaSourceOutputs>obj/api</MidaSourceOutputs>" : string.Empty)}</PropertyGroup>
                  <Target Name="WriteDescription" AfterTargets="Build" Inputs="$(MSBuildProjectFullPath)" Outputs="$(BaseIntermediateOutputPath)api/description.json">
                    <WriteLinesToFile File="$(BaseIntermediateOutputPath)api/description.json" Lines="description" Overwrite="true" />
                  </Target>
                </Project>
                """);
            return root;
        }

        var writer = Writing("a");
        var first = Build(writer);
        if (!declared)
        {
            await Assert.That(Build(writer)).Contains("not stored: its build wrote");
        }

        var clone = Writing("b");
        var second = Build(clone);

        await Assert.That(File.Exists(Path.Combine(clone, "LibB", "obj", "api", "description.json"))).IsTrue();
        if (declared)
        {
            await Assert.That(first).DoesNotContain("not stored");
            await Assert.That(second).Contains(AllHits);
        }
        else
        {
            await Assert.That(first).Contains($"{Path.Combine("a", "LibB", "LibB.csproj")} not stored: its build wrote");
            await Assert.That(second).Contains("4 hits, 1 misses");
        }
    }

    // A file listed only as an output can still be a checked-in source. Never overwrite an edit to it.
    // A Copy into it makes it a predicted output directory too, which must not change that.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task HitDoesNotWriteOverAnEditedFileThatMidaSourceOutputsNames(bool copiedInto)
    {
        Build(DeclaringSource("a", copiedInto));
        var clone = DeclaringSource("b", copiedInto);
        Write(clone, "LibB/wwwroot/site.txt", "edited");

        var output = Build(clone);

        await Assert.That(output).Contains("differs from what the entry holds");
        await Assert.That(File.ReadAllText(Path.Combine(clone, "LibB", "wwwroot", "site.txt"))).IsEqualTo("edited");
    }

    // A hit notes what it restored for the next miss to delete, which must leave the source files there alone, also once
    // MidaSourceOutputs no longer names them.
    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task MissAfterAHitKeepsTheSourceFilesThatMidaSourceOutputsNames(bool copiedInto, bool narrowed)
    {
        Build(DeclaringSource("a", copiedInto));
        var clone = DeclaringSource("b", copiedInto);
        await Assert.That(Build(clone)).Contains(AllHits);

        if (narrowed)
        {
            Edit(clone, "LibB/LibB.csproj", "<MidaSourceOutputs>wwwroot<", "<MidaSourceOutputs>wwwroot/data.txt<");
        }
        else
        {
            Edit(clone, "LibB/B.cs", """=> "b";""", """=> "edited";""");
        }

        // A project file is in its dependents' keys too.
        await Assert.That(Build(clone)).Contains(narrowed ? "1 hits, 4 misses" : "4 hits, 1 misses");
        await Assert.That(File.ReadAllText(Path.Combine(clone, "LibB", "wwwroot", "site.txt"))).IsEqualTo("source");
    }

    // A hit removes what the entry before it restored and this one does not hold, which must not take a source file.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task HitToAnEntryWithoutASourceFileKeepsIt(bool copiedInto)
    {
        var writer = DeclaringSource("a", copiedInto);
        Build(writer);
        Edit(writer, "LibB/B.cs", """=> "b";""", """=> "edited";""");
        File.Delete(Path.Combine(writer, "LibB", "wwwroot", "site.txt"));
        Build(writer);

        var clone = DeclaringSource("b", copiedInto);
        await Assert.That(Build(clone)).Contains(AllHits);
        Edit(clone, "LibB/B.cs", """=> "b";""", """=> "edited";""");

        await Assert.That(Build(clone)).Contains(AllHits);
        await Assert.That(File.ReadAllText(Path.Combine(clone, "LibB", "wwwroot", "site.txt"))).IsEqualTo("source");
    }

    private string DeclaringSource(string relativePath, bool copiedInto)
    {
        var root = Checkout(relativePath);
        Edit(root, "LibB/LibB.csproj", "</Project>", $"""
              <PropertyGroup><MidaSourceOutputs>wwwroot</MidaSourceOutputs></PropertyGroup>
              {(copiedInto ? """<Target Name="CopyIn" AfterTargets="Build"><Copy SourceFiles="data.txt" DestinationFolder="wwwroot" SkipUnchangedFiles="true" /></Target>""" : string.Empty)}
            </Project>
            """);
        Write(root, "LibB/wwwroot/site.txt", "source");
        return root;
    }

    // A local database, a log, a file put there by hand: MSBuild deletes only what it wrote, and so does mida.
    [Test]
    public async Task FileTheAppWroteIntoBinSurvivesMissesAndHits()
    {
        var root = Checkout("a");
        Build(root);
        var database = Path.Combine(root, "Tests", "bin", "Debug", "net10.0", "app.db");
        File.WriteAllText(database, "rows");

        Edit(root, "Tests/Cover.cs", "public class Cover", "public sealed class Cover");
        await Assert.That(Build(root)).Contains("4 hits, 1 misses");
        await Assert.That(ManifestsNaming("app.db")).IsEqualTo(0);

        var clone = Checkout("b");
        Edit(clone, "Tests/Cover.cs", "public class Cover", "public sealed class Cover");
        var relative = Path.GetRelativePath(root, database);
        Write(clone, relative, "local rows");
        await Assert.That(Build(clone)).Contains(AllHits);
        Edit(clone, "Tests/Cover.cs", "public sealed class Cover", "public partial class Cover");
        await Assert.That(Build(clone)).Contains("4 hits, 1 misses");
        await Assert.That(File.ReadAllText(Path.Combine(clone, relative))).IsEqualTo("local rows");

        Edit(root, "Tests/Cover.cs", "public sealed class Cover", "public class Cover");
        await Assert.That(Build(root)).Contains(AllHits);
        await Assert.That(File.ReadAllText(database)).IsEqualTo("rows");
    }

    [Test]
    public async Task SharedBinRestoresOnceAndFallsBackWhenAlreadyPresent()
    {
        string App(string relative)
        {
            var root = Checkout(relative);
            const string targets = """
                  <PropertyGroup>
                    <BaseOutputPath>$(MSBuildProjectDirectory)/../artifacts/bin/$(MSBuildProjectName)/</BaseOutputPath>
                    <ToolsDir>$([System.IO.Path]::GetFullPath('$(MSBuildProjectDirectory)/../artifacts/bin/tools'))</ToolsDir>
                  </PropertyGroup>
                  <Target Name="Install" AfterTargets="Build">
                    <ItemGroup><ToolEnv Include="TOOL_PATH=$(ToolsDir)" /></ItemGroup>
                    <Exec EnvironmentVariables="@(ToolEnv)" Command="dotnet --version" />
                    <WriteLinesToFile File="$(ToolsDir)/$(MSBuildProjectName)" Lines="ready-$(MSBuildProjectName)" Overwrite="true" />
                  </Target>
                </Project>
                """;
            Edit(root, "Tests/Tests.csproj", "</Project>", targets);
            Edit(root, "App/App.csproj", "</Project>", targets);
            return root;
        }

        Build(App("a"));
        var clone = App("b");
        var output = Build(clone);
        await Assert.That(output).Contains(AllHits);
        var installed = Path.Combine(clone, "artifacts/bin/tools/Tests");
        await Assert.That(File.ReadAllText(installed).Trim()).IsEqualTo("ready-Tests");
        await Assert.That(File.ReadAllText(Path.Combine(clone, "artifacts/bin/tools/App")).Trim()).IsEqualTo("ready-App");

        var existing = App("existing");
        Write(existing, "artifacts/bin/tools/other", "local");
        await Assert.That(Build(existing)).Contains("3 hits, 2 misses");
        await Assert.That(File.ReadAllText(Path.Combine(existing, "artifacts/bin/tools/other"))).IsEqualTo("local");

        var hash = Store.OutputCache.Hash(installed);
        var blob = Path.Combine(temp, "cache", "v1", "cas", hash[..2], hash);
        await Assert.That(File.Exists(blob)).IsTrue();
        File.Delete(blob);
        var incomplete = App("incomplete");
        await Assert.That(Build(incomplete)).Contains("3 hits, 2 misses");
        await Assert.That(File.ReadAllText(Path.Combine(incomplete, "artifacts/bin/tools/Tests")).Trim()).IsEqualTo("ready-Tests");
        await Assert.That(Directory.GetDirectories(Path.Combine(incomplete, "artifacts/bin"), "tools.*.tmp")).IsEmpty();
    }

    [Test]
    public async Task PublishCopyWithTargetLocalDirectoryDoesNotClaimDriveRoot()
    {
        string App(string relative)
        {
            var root = Checkout(relative);
            Edit(root, "LibB/LibB.csproj", "</Project>", """
                  <Target Name="Package" AfterTargets="Publish">
                    <PropertyGroup><_PackageDir>$(IntermediateOutputPath)package</_PackageDir></PropertyGroup>
                    <Copy SourceFiles="data.txt" DestinationFiles="$(_PackageDir)/data.txt" />
                  </Target>
                </Project>
                """);
            return root;
        }

        await Assert.That(Build(App("a"))).Contains("0 hits, 5 misses");
        await Assert.That(Build(App("b"))).Contains(AllHits);
    }

    // At the repo's root such a project's output directory holds .git, which no hit may write over.
    [Test]
    public async Task OutputDirectoryThatHoldsTheProjectIsNotCached()
    {
        var root = Path.Combine(temp, "a");
        Write(root, "App.csproj", Project(string.Empty, "<OutDir>$(MSBuildProjectDirectory)/</OutDir>"));
        Write(root, "C.cs", "public static class C { }");
        Write(root, ".git/config", "[core]");
        Write(root, "Repo.slnx", """<Solution><Project Path="App.csproj" /></Solution>""");

        var output = Build(root);

        await Assert.That(output).Contains("holds the project itself");
        await Assert.That(output).Contains("0 hits, 0 misses");
        await Assert.That(Directory.Exists(Path.Combine(temp, "cache", "v3", "ac"))).IsFalse();
    }

    [Test]
    public async Task ProjectsSharingADirectoryKeepEachOthersOutputs()
    {
        // The reference keeps them ordered: unrelated projects in one directory race on the files both store.
        var root = Path.Combine(temp, "a");
        const string Shared = "<OutDir>../shared/</OutDir>";
        Write(root, "First/First.csproj", Project(string.Empty, Shared));
        Write(root, "First/C.cs", """public static class First { public static string Name() => "first"; }""");
        Write(root, "Second/Second.csproj", Project(Reference("First"), Shared));
        Write(root, "Second/C.cs", """public static class Second { public static string Name() => First.Name() + "second"; }""");
        Write(root, "Repo.slnx", """<Solution><Project Path="First/First.csproj" /><Project Path="Second/Second.csproj" /></Solution>""");
        Build(root);

        // Second misses once more: the directory it reads for First's file names now holds its own outputs.
        await Assert.That(Build(root)).Contains("1 hits, 1 misses");
        await Assert.That(Build(root)).Contains("2 hits, 0 misses");

        // Compiling Second reads First.dll, so its miss must not clear the directory.
        Edit(root, "Second/C.cs", "\"second\"", "\"edited\"");

        await Assert.That(Build(root)).Contains("1 hits, 1 misses");
        await Assert.That(File.Exists(Path.Combine(root, "shared", "First.dll"))).IsTrue();
        await Assert.That(File.Exists(Path.Combine(root, "shared", "Second.dll"))).IsTrue();
    }

    private const string WebMisses = "0 hits, 3 misses";

    private const string WebHits = "3 hits, 0 misses";

    // Asset labels: a host's own, a library's, a library's scoped CSS, and a package's.
    private const string Site = "site.js";
    private const string Library = "_content/Rcl/a.css";
    private const string Scoped = "_content/Rcl/Rcl.bundle.scp.css";
    private const string Package = "_content/Microsoft.AspNetCore.Components.QuickGrid/Microsoft.AspNetCore.Components.QuickGrid.bundle.scp.css";

    /// <summary>Rcl is a Razor class library, Web its host, which also gets a package's assets, and WebTests runs Web in WebApplicationFactory.</summary>
    private string WebRepo(string relativePath, string rclItems = "")
    {
        var root = Path.Combine(temp, relativePath);
        Write(root, "global.json", GlobalJson);
        Write(root, "Repo.slnx", """<Solution><Project Path="Rcl/Rcl.csproj" /><Project Path="Web/Web.csproj" /><Project Path="WebTests/WebTests.csproj" /></Solution>""");
        Write(root, "Rcl/Rcl.csproj", $"""
            <Project Sdk="Microsoft.NET.Sdk.Razor">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><FrameworkReference Include="Microsoft.AspNetCore.App" />{rclItems}</ItemGroup>
            </Project>
            """);
        Write(root, "Rcl/wwwroot/a.css", "a { color: red }");
        Write(root, "Rcl/Comp.razor", "<p>comp</p>");
        Write(root, "Rcl/Comp.razor.css", "p { color: red }");
        Write(root, "Web/Web.csproj", """
            <Project Sdk="Microsoft.NET.Sdk.Web">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings></PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="../Rcl/Rcl.csproj" />
                <PackageReference Include="Microsoft.AspNetCore.Components.QuickGrid" Version="10.0.0" />
              </ItemGroup>
            </Project>
            """);
        Write(root, "Web/Program.cs", """
            var app = WebApplication.CreateBuilder(args).Build();
            app.MapStaticAssets();
            app.Run();

            public partial class Program { }
            """);
        Write(root, "Web/wwwroot/site.js", "var site = 'red';");
        Write(root, "WebTests/WebTests.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType><ImplicitUsings>enable</ImplicitUsings></PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="../Web/Web.csproj" />
                <PackageReference Include="Microsoft.AspNetCore.Mvc.Testing" Version="10.0.0" />
                <PackageReference Include="TUnit" Version="1.81.5" />
              </ItemGroup>
            </Project>
            """);
        Write(root, "WebTests/Serve.cs", """
            using Microsoft.AspNetCore.Mvc.Testing;

            public class Serve
            {
                [Test]
                [Arguments("/site.js")]
                [Arguments("/_content/Rcl/a.css")]
                public async Task Asset(string path)
                {
                    using var factory = new WebApplicationFactory<Program>();
                    using var client = factory.CreateClient();
                    await Assert.That(await client.GetStringAsync(path)).Contains("red");
                }
            }
            """);
        return root;
    }

    // Started without a build, as CI starts what it built. Port 0, so tests can run side by side.
    private static async Task Serve(string root, Func<HttpClient, Task> fetch)
    {
        var start = new ProcessStartInfo("dotnet", [Path.Combine("bin", "Debug", "net10.0", "Web.dll"), "--urls", "http://127.0.0.1:0"])
        {
            WorkingDirectory = Path.Combine(root, "Web"),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
        using var process = Process.Start(start)!;
        try
        {
            const string Listening = "Now listening on: ";
            string? line;
            while ((line = await process.StandardOutput.ReadLineAsync()) is not null && !line.Contains(Listening, StringComparison.Ordinal))
            {
            }

            if (line is null)
            {
                Assert.Fail(await process.StandardError.ReadToEndAsync());
                return;
            }

            using var client = new HttpClient { BaseAddress = new Uri(line[(line.IndexOf(Listening, StringComparison.Ordinal) + Listening.Length)..]) };
            await fetch(client);
        }
        finally
        {
            process.Kill(entireProcessTree: true);
        }
    }

    // As a page links it: by its plain URL, and by the fingerprinted one with the integrity the host's manifest gives it.
    private static async Task AssertServes(HttpClient client, string root, string label, string content)
    {
        var endpoints = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "Web", "bin", "Debug", "net10.0", "Web.staticwebassets.endpoints.json")))!["Endpoints"]!.AsArray();
        static string? Property(JsonNode endpoint, string list, string name) =>
            endpoint[list]!.AsArray().FirstOrDefault(p => (string?)p!["Name"] == name)?["Value"]?.GetValue<string>();
        var fingerprinted = endpoints.First(e => Property(e!, "EndpointProperties", "label") == label && Property(e!, "ResponseHeaders", "Content-Encoding") is null)!;

        foreach (var route in new[] { label, (string)fingerprinted["Route"]! })
        {
            var body = await client.GetByteArrayAsync(new Uri(route, UriKind.Relative));
            await Assert.That(Encoding.UTF8.GetString(body)).Contains(content).Because(route);
            await Assert.That($"sha256-{Convert.ToBase64String(SHA256.HashData(body))}").IsEqualTo(Property(fingerprinted, "EndpointProperties", "integrity")).Because(route);
        }
    }

    private static string PackageRoot(string? packages) => packages
        ?? Environment.GetEnvironmentVariable("NUGET_PACKAGES")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");

    // SDK 11 writes a hot reload script with a new key in it on every Debug build of a web app, and lists it among the
    // app's endpoints. A comment edit builds the app again, and its tests must still hit.
    [Test]
    public async Task WebAppBuiltAgainKeepsItsTestsHitting()
    {
        Build(WebRepo("a"));
        var clone = WebRepo("b");
        File.AppendAllText(Path.Combine(clone, "Web", "Program.cs"), "// edited\n");

        await Assert.That(Build(clone)).Contains("2 hits, 1 misses");
    }

    [Test]
    public async Task PublishSolutionResolvesNestedSdkFromAppDirectory()
    {
        var root = Path.Combine(temp, "nested");
        var web = Path.Combine(root, "Web");
        Write(root, "global.json", GlobalJson);
        Write(root, "Repo.slnx", """<Solution><Project Path="Web/Web.csproj" /></Solution>""");
        Write(web, "global.json", """{ "sdk": { "version": "10.0.100", "rollForward": "latestFeature" } }""");
        Write(web, "Web.csproj", """
            <Project Sdk="Microsoft.NET.Sdk.Web">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework><PublishDir>../published/</PublishDir></PropertyGroup>
            </Project>
            """);
        Write(web, "Program.cs", "System.Console.WriteLine(1);");
        Dotnet(web, null, "build", "Web.csproj", "-c", "Release");

        Dotnet(root, null, Path.Combine(AppContext.BaseDirectory, "Mida.dll"), "publish", "Repo.slnx", "-c", "Release");
        await Assert.That(File.Exists(Path.Combine(root, "published", "Web.dll"))).IsTrue();
    }

    [Test]
    public async Task PublishSolutionChecksAllAppsBeforeWriting()
    {
        var root = WebRepo("preflight");
        var mida = Path.Combine(AppContext.BaseDirectory, "Mida.dll");
        Build(root, "-c", "Release");
        Dotnet(root, null, "new", "sln", "--format", "sln", "-n", "Legacy");
        Dotnet(root, null, "sln", "Legacy.sln", "add", "Web/Web.csproj");
        Dotnet(root, null, mida, "publish", "Legacy.sln", "-c", "Release", "-p:Platform=AnyCPU", "-p:PublishDir=../legacy/");
        await Assert.That(File.Exists(Path.Combine(root, "legacy", "Web.dll"))).IsTrue();

        Edit(root, "Repo.slnx", "</Solution>", """<Project Path="Other/Other.csproj" /></Solution>""");
        foreach (var (framework, expected) in new[]
        {
            ("<TargetFrameworks>net10.0;net11.0</TargetFrameworks>", "with -f"),
            ("<TargetFramework>net10.0</TargetFramework>", "missing "),
        })
        {
            Write(root, "Other/Other.csproj", $"""
                <Project Sdk="Microsoft.NET.Sdk.Web">
                  <PropertyGroup>{framework}</PropertyGroup>
                </Project>
                """);
            var (code, error) = Run(root, null, mida, "publish", "Repo.slnx", "-c", "Release");
            await Assert.That(code).IsEqualTo(1);
            await Assert.That(error).Contains(expected);
            await Assert.That(Directory.Exists(Path.Combine(root, "Web/bin/Release/net10.0/publish"))).IsFalse();
        }
    }

    [Test]
    public async Task PublishSolutionUsesProjectSettings()
    {
        var root = WebRepo("solution");
        var mida = Path.Combine(AppContext.BaseDirectory, "Mida.dll");
        Edit(root, "Web/Web.csproj", "</Project>", """
              <PropertyGroup Condition="'$(Configuration)' == 'Release'">
                <PublishDir>../artifacts/$(MSBuildProjectName)/</PublishDir>
                <ContainerRepository>portal</ContainerRepository>
              </PropertyGroup>
              <Target Name="CheckSettings" BeforeTargets="Publish">
                <Error Condition="'$(ContainerRepository)' != 'portal' or '$(Setting)' != 'a b;c'" Text="Lost settings" />
              </Target>
            </Project>
            """);
        Build(root, "-c", "Release");
        Write(root, "Skipped/Skipped.csproj", """
            <Project Sdk="Microsoft.NET.Sdk.Web">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework><IsPublishable>false</IsPublishable></PropertyGroup>
            </Project>
            """);
        Edit(root, "Repo.slnx", "</Solution>", """<Project Path="Skipped/Skipped.csproj" /></Solution>""");

        Dotnet(root, null, mida, "publish", "Repo.slnx", "-c", "Release", "--jobs", "50", "-p:Setting=a b;c");
        await Assert.That(File.Exists(Path.Combine(root, "artifacts", "Web", "Web.dll"))).IsTrue();
        var (code, error) = Run(root, null, mida, "publish", "Web/Web.csproj", "-c", "Release");
        await Assert.That(code).IsNotEqualTo(0);
        await Assert.That(error).Contains("empty");
    }

    [Test]
    public async Task PublishSolutionRejectsSharedDestinationsAndInvalidJobs()
    {
        var root = WebRepo("overlap");
        var mida = Path.Combine(AppContext.BaseDirectory, "Mida.dll");
        Write(root, "Other/Other.csproj", """
            <Project Sdk="Microsoft.NET.Sdk.Web">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        Edit(root, "Repo.slnx", "</Solution>", """<Project Path="Other/Other.csproj" /></Solution>""");
        foreach (var property in new[] { "PublishDir", "ContainerArchiveOutputPath" })
        {
            Write(root, "Directory.Build.props", $"<Project><PropertyGroup><{property}>../shared</{property}></PropertyGroup></Project>");
            var (code, message) = Run(root, null, mida, "publish", "Repo.slnx");
            await Assert.That(code).IsNotEqualTo(0);
            await Assert.That(message).Contains("overlap");
            await Assert.That(message).DoesNotContain("missing ");
        }
        File.Delete(Path.Combine(root, "Other", "Other.csproj"));
        var (missing, error) = Run(root, null, mida, "publish", "Repo.slnx");
        await Assert.That(missing).IsEqualTo(1);
        await Assert.That(error).Contains("Other.csproj");
        await Assert.That(error).DoesNotContain("Unhandled exception");

        foreach (var jobs in new[] { "0", "-1", "abc" })
        {
            var (code, message) = Run(root, null, mida, "publish", "Repo.slnx", "--jobs", jobs);
            await Assert.That(code).IsEqualTo(1);
            await Assert.That(message).Contains("--jobs");
        }
    }

    [Test]
    public async Task PublishRunsIndependentAppsTogether()
    {
        var root = Path.Combine(temp, "parallel");
        var mida = Path.Combine(AppContext.BaseDirectory, "Mida.dll");
        Write(root, "global.json", GlobalJson);
        Write(root, "Repo.slnx", """<Solution><Project Path="A/A.csproj" /><Project Path="B/B.csproj" /></Solution>""");
        foreach (var app in new[] { "A", "B" })
        {
            Write(root, $"{app}/{app}.csproj", """
                <Project Sdk="Microsoft.NET.Sdk.Web">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <Target Name="CheckWorker" BeforeTargets="Publish">
                    <Error Condition="'$(FailPublish)' == 'true'" Text="Publish failed deliberately" />
                    <WriteLinesToFile File="../$(MSBuildProjectName).nodes" Lines="$(MSBuildNodeCount)" Overwrite="true" />
                    <WriteLinesToFile Condition="'$(ContainerArchiveOutputPath)' != ''" File="../$(MSBuildProjectName).cache" Lines="$(XDG_CACHE_HOME)" Overwrite="true" />
                  </Target>
                  <Target Name="Rendezvous" BeforeTargets="Publish" Condition="'$(Peer)' != ''">
                    <WriteLinesToFile File="../$(MSBuildProjectName).ready" Lines="$(Peer)" Overwrite="true" />
                    <Exec Condition="'$(OS)' != 'Windows_NT'" Timeout="30000"
                          Command="until test -f ../$(Peer).ready; do sleep 0.1; done" />
                  </Target>
                </Project>
                """);
            Write(root, $"{app}/Program.cs", "System.Console.WriteLine(1);");
        }
        Build(root, "-c", "Release");
        Write(root, "B/wwwroot/late.js", "let b = 1;");
        Dotnet(root, null, mida, "publish", "A/A.csproj", "-c", "Release", "--jobs", "2", "-o", "out A", "-p:Peer=B",
            "--next", "B/B.csproj", "-o", "out B", "-c", "Release", "-p:Peer=A");
        await Assert.That(File.Exists(Path.Combine(root, "out A", "A.dll"))).IsTrue();
        await Assert.That(File.Exists(Path.Combine(root, "out B", "B.dll"))).IsTrue();
        await Assert.That(File.ReadAllText(Path.Combine(root, "A.ready")).Trim()).IsEqualTo("B");
        await Assert.That(File.ReadAllText(Path.Combine(root, "B.ready")).Trim()).IsEqualTo("A");

        await Assert.That(File.Exists(Path.Combine(root, "out B", "wwwroot", "late.js.br"))).IsTrue();
        foreach (var app in new[] { "A", "B" })
        {
            await Assert.That(File.ReadAllText(Path.Combine(root, app + ".nodes")).Trim()).IsEqualTo("2");
        }

        if (OperatingSystem.IsLinux())
        {
            Dotnet(root, null, mida, "publish", "A/A.csproj", "-c", "Release", "-o", "image A", "-p:ContainerArchiveOutputPath=../a.tar",
                "--next", "B/B.csproj", "-c", "Release", "-o", "image B", "-p:ContainerArchiveOutputPath=../b.tar");
            var first = File.ReadAllText(Path.Combine(root, "A.cache")).Trim();
            var second = File.ReadAllText(Path.Combine(root, "B.cache")).Trim();
            await Assert.That(first).IsNotEqualTo(second);
            await Assert.That(Directory.Exists(first)).IsFalse();
            await Assert.That(Directory.Exists(second)).IsFalse();
        }

        var (code, error) = Run(root, null, mida, "publish", "A/A.csproj", "-o", "fail", "-c", "Release", "--jobs", "1", "-p:FailPublish=true",
            "--next", "B/B.csproj", "-o", "fresh", "-c", "Release");
        await Assert.That(code).IsNotEqualTo(0);
        await Assert.That(error).Contains("Publish failed deliberately");
        await Assert.That(File.Exists(Path.Combine(root, "fresh", "B.dll"))).IsTrue();
    }

    [Test]
    public async Task ParallelPublishRejectsConflictsBeforeStarting()
    {
        var root = WebRepo("conflicts");
        var mida = Path.Combine(AppContext.BaseDirectory, "Mida.dll");
        var archive = "-p:ContainerArchiveOutputPath=" + Path.Combine(root, "app.tar");
        async Task Reject(string second, string output, string expected, params string[] properties)
        {
            var (code, message) = Run(root, null, [mida, "publish", "Web/Web.csproj", "-o", "out", archive,
                "--next", second, "-o", output, .. properties]);
            await Assert.That(code).IsNotEqualTo(0);
            await Assert.That(message).Contains(expected);
            await Assert.That(message).DoesNotContain("missing ");
        }
        await Reject("Web/./Web.csproj", "other", "twice");
        await Reject("Rcl/Rcl.csproj", "out/sub", "overlap");
        await Reject("Rcl/Rcl.csproj", "other", "overlap", archive);
    }

    [Test]
    public async Task PublishRefreshesLateAssetsWithoutBuilding()
    {
        const string project = "Web/Web.csproj";
        var mida = Path.Combine(AppContext.BaseDirectory, "Mida.dll");
        foreach (var checkout in new[] { "cold", "warm" })
        {
            var root = WebRepo(checkout);
            Edit(root, project, "</Project>", """
                  <PropertyGroup><RuntimeIdentifiers>linux-x64</RuntimeIdentifiers></PropertyGroup>
                  <ItemGroup>
                    <StaticWebAssetContentTypeMapping Include="text/javascript" Pattern="*.immutable.js" Cache="max-age=31536000, immutable" Priority="1" />
                    <Content Include="obj/Release/net10.0/api.json" Link="api.json" CopyToPublishDirectory="PreserveNewest" />
                  </ItemGroup>
                  <Target Name="GenerateApi" AfterTargets="Build">
                    <WriteLinesToFile File="$(IntermediateOutputPath)api.json" Lines="{}" Overwrite="true" />
                  </Target>
                </Project>
                """);
            Write(root, "Directory.Build.targets", """
                <Project>
                  <Target Name="GuardPublish" BeforeTargets="Restore;CoreCompile;Build" Condition="'$(CheckPublish)' == 'true'">
                    <Error Text="Unexpected restore or build during publish" />
                  </Target>
                </Project>
                """);
            await Assert.That(Build(root, "-c", "Release")).Contains(checkout == "cold" ? WebMisses : WebHits);

            var output = Path.Combine(root, "published");
            var assets = Path.Combine(output, "wwwroot");
            var assembly = Path.Combine(root, "Web", "bin", "Release", "net10.0", "Web.dll");
            var modified = File.GetLastWriteTimeUtc(assembly);
            void Publish(string destination) => Dotnet(root, null, mida, "publish", project, "-c", "Release", "-f", "net10.0", "-r", "linux-x64",
                "-o", destination, "-p:CheckPublish=true");
            Write(root, "Web/wwwroot/old.immutable.js", "let a = 1;");
            Publish("previous");
            var (reuse, message) = Run(root, null, mida, "publish", project, "-c", "Release", "-o", "previous");
            await Assert.That(reuse).IsNotEqualTo(0);
            await Assert.That(message).Contains("empty");
            await Assert.That(File.Exists(Path.Combine(root, "previous", "wwwroot", "old.immutable.js.br"))).IsTrue();

            File.Delete(Path.Combine(root, "Web", "wwwroot", "old.immutable.js"));
            Write(root, "Web/wwwroot/new.immutable.js", "let a = 2;");
            Write(root, "Web/wwwroot/site.js", "let b = 3;");
            Publish("published");
            var manifest = File.ReadAllText(Path.Combine(output, "Web.staticwebassets.endpoints.json"));
            await Assert.That(manifest).Contains("new.immutable.js.br");
            await Assert.That(manifest).Contains("max-age=31536000, immutable");
            await Assert.That(manifest).DoesNotContain("old.immutable.js");
            await Assert.That(Directory.GetFiles(assets, "old.immutable.js*")).IsEmpty();
            await Assert.That(File.Exists(Path.Combine(assets, "new.immutable.js.gz"))).IsTrue();
            await Assert.That(File.ReadAllText(Path.Combine(assets, "site.js"))).IsEqualTo("let b = 3;");
            await Assert.That(File.ReadAllText(Path.Combine(output, "api.json")).Trim()).IsEqualTo("{}");
            await Assert.That(File.GetLastWriteTimeUtc(assembly)).IsEqualTo(modified);

            var (code, error) = Run(root, null, mida, "publish", project, "-c", "Debug", "-o", "missing");
            await Assert.That(code).IsNotEqualTo(0);
            await Assert.That(error).Contains("mida build");
            var unsupported = Run(root, null, mida, "publish", project, "-c", "Release", "-r", "linux-x64", "-p:SelfContained=True", "-o", "unsupported");
            await Assert.That(unsupported.ExitCode).IsNotEqualTo(0);
            await Assert.That(unsupported.Output).Contains("framework-dependent");
        }
    }

    [Test]
    public async Task WebCleanCloneAtAnotherPathIsAllHitsAndServesItsAssets()
    {
        var writer = WebRepo("a");
        await Assert.That(Build(writer)).Contains(WebMisses);
        Directory.Delete(writer, recursive: true);

        var clone = WebRepo("some deeper/path (b)");
        await Assert.That(Build(clone)).Contains(WebHits);

        var runtime = File.ReadAllText(Path.Combine(clone, "Web", "bin", "Debug", "net10.0", "Web.staticwebassets.runtime.json"));
        await Assert.That(runtime).Contains(clone);
        await Assert.That(runtime).DoesNotContain(writer + Path.DirectorySeparatorChar);
        // Outside git an assembly names its PDB and its sources, so only text is checked.
        var texts = Directory.GetFiles(Path.Combine(temp, "cache", "v1", "cas"), "*", SearchOption.AllDirectories)
            .Select(File.ReadAllBytes).Where(b => !b.Contains((byte)0)).Select(b => Encoding.UTF8.GetString(b)).ToList();
        foreach (var path in new[] { writer + Path.DirectorySeparatorChar, PackageRoot(null) })
        {
            await Assert.That(texts.Where(t => t.Contains(path, StringComparison.Ordinal))).IsEmpty().Because(path);
        }

        await Serve(clone, async client =>
        {
            await AssertServes(client, clone, Site, "red");
            await AssertServes(client, clone, Library, "red");
            await AssertServes(client, clone, Scoped, "red");
            await AssertServes(client, clone, Package, "{");
        });

        var (exitCode, output) = Run(clone, null, "test", "--project", "WebTests/WebTests.csproj", "--no-build");
        await Assert.That(exitCode).IsEqualTo(0).Because(output);

        Dotnet(clone, null, "publish", "Web/Web.csproj", "--no-build", "-c", "Debug", "-o", "published");
        await Assert.That(File.ReadAllText(Path.Combine(clone, "published", "wwwroot", "site.js"))).Contains("red");
        await Assert.That(File.ReadAllText(Path.Combine(clone, "published", "wwwroot", "_content", "Rcl", "a.css"))).Contains("red");
    }

    [Test]
    public async Task WebCloneOnAnotherMachineServesItsPackagesAssets()
    {
        await Assert.That(Build(WebRepo("a"))).Contains(WebMisses);

        var clone = WebRepo("b");
        var packages = Path.Combine(temp, "packages");
        var output = Dotnet(clone, packages, [Path.Combine(AppContext.BaseDirectory, "Mida.dll"), "build", "--cache", Path.Combine(temp, "cache")]);
        await Assert.That(output).Contains(WebHits);

        var runtime = File.ReadAllText(Path.Combine(clone, "Web", "bin", "Debug", "net10.0", "Web.staticwebassets.runtime.json"));
        await Assert.That(runtime).Contains(packages);
        await Assert.That(runtime).DoesNotContain(PackageRoot(null));
        await Serve(clone, client => AssertServes(client, clone, Package, "{"));
    }

    // The library's API and file names stay, so only its assets in the key make its host miss.
    [Test]
    [Arguments("Web/wwwroot/site.js", Site, "1 hits, 2 misses", false)]
    [Arguments("Rcl/wwwroot/a.css", Library, WebMisses, false)]
    [Arguments("Rcl/Comp.razor.css", Scoped, WebMisses, false)]
    [Arguments("Web/wwwroot/site.js", Site, "1 hits, 2 misses", true)]
    [Arguments("Rcl/wwwroot/a.css", Library, WebMisses, true)]
    [Arguments("Rcl/Comp.razor.css", Scoped, WebMisses, true)]
    public async Task EditedAssetIsServedWithItsNewIntegrity(string file, string label, string misses, bool fromNewerEntry)
    {
        var root = WebRepo("a");
        Build(root);
        Edit(root, file, "red", "green");
        await Assert.That(Build(root)).Contains(misses);

        if (fromNewerEntry)
        {
            // The library hits from the entry the build above stored, newer than the host's first one.
            root = WebRepo("b");
            Edit(root, file, "red", "green");
            await Assert.That(Build(root)).Contains(WebHits);
        }

        await Serve(root, client => AssertServes(client, root, label, "green"));
    }

    [Test]
    public async Task StaticWebAssetOutsideEveryRootIsNotStoredAndSaysSo()
    {
        Write(temp, "outside/b.css", "b { }");
        var root = WebRepo("a", """<Content Include="../../outside/b.css" Link="wwwroot/b.css" />""");

        var output = Build(root);

        await Assert.That(output).Contains("Rcl.csproj not stored:");
        await Assert.That(output).Contains("which no token covers");
        // The host's manifests name it too. The test project's copies of them are the host's.
        await Assert.That(Build(root)).Contains("1 hits, 2 misses");
    }

    [Test]
    [Arguments("[]")]
    [Arguments("""[{"name":"Build","items":[{"spec":"","metadata":{}}]}]""")]
    [Arguments("""[{"name":"Build","items":[{"spec":"s","metadata":{"FullPath":"x"}}]}]""")]
    [Arguments("""[{"name":"Build","items":[{"spec":"s","metadata":{"":"x"}}]}]""")]
    [Arguments("""[{"name":"Build","items":[{"spec":"s","metadata":{"ItemGroup":"x"}}]}]""")]
    public async Task TargetsMSBuildRejectsAreAMiss(string targets)
    {
        var root = Checkout("a");
        Build(root);
        foreach (var manifest in Directory.GetFiles(Path.Combine(temp, "cache", "v3", "ac")))
        {
            var json = File.ReadAllText(manifest);
            File.WriteAllText(manifest, $$"""{{json[..json.IndexOf("\"targets\":", StringComparison.Ordinal)]}}"targets":{{targets}}}""");
        }

        await Assert.That(Build(root)).Contains("0 hits, 5 misses");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task MissingBlobRebuildsWithoutDeletingSource(bool all)
    {
        string WithSource(string name)
        {
            var root = Checkout(name);
            Edit(root, "LibB/LibB.csproj", "</PropertyGroup>", "<MidaSourceOutputs>data.txt</MidaSourceOutputs></PropertyGroup>");
            return root;
        }

        var writer = WithSource("a");
        Build(writer);
        var blobs = Path.Combine(temp, "cache", "v1", "cas");
        if (all)
        {
            Directory.Delete(blobs, recursive: true);
        }
        else
        {
            var hash = Store.OutputCache.Hash(Path.Combine(writer, "LibB/data.txt"));
            File.Delete(Path.Combine(blobs, hash[..2], hash));
        }

        var clone = WithSource("b");
        await Assert.That(Build(clone)).Contains(all ? "0 hits, 5 misses" : "4 hits, 1 misses");
        await Assert.That(File.ReadAllText(Path.Combine(clone, "LibB/data.txt"))).IsEqualTo("data");
        await AssertTestsPass(clone);
        if (!all)
        {
            await Assert.That(Build(WithSource("c"))).Contains(AllHits);
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ChangedBuildInputCannotReuseAPassingTest(bool copiedFile)
    {
        string WithInput(string name)
        {
            var root = Checkout(name);
            Edit(root, "LibB/LibB.csproj", "</PropertyGroup>", """
                <MidaSourceOutputs>data.txt</MidaSourceOutputs>
                <DefineConstants Condition="Exists('$(MSBuildThisFileDirectory)../switch.flag')">$(DefineConstants);SWITCHED</DefineConstants>
                </PropertyGroup>
                """);
            Write(root, "LibB/B.cs", """
                namespace LibB;
                public static class B
                {
                #if SWITCHED
                    public static string Name() => "changed";
                #else
                    public static string Name() => "b";
                #endif
                }
                """);
            return root;
        }

        string[] command = [Path.Combine(AppContext.BaseDirectory, "Mida.dll"), "test", "--cache", Path.Combine(temp, "cache")];
        await Assert.That(Dotnet(WithInput("a"), null, command)).Contains(TestSummary(1, 0, 0));

        var clone = WithInput("b");
        Write(clone, copiedFile ? "LibB/data.txt" : "switch.flag", "changed");
        var (exit, output) = Run(clone, null, command);
        await Assert.That(exit).IsEqualTo(2).Because(output);
        await Assert.That(output).Contains(TestSummary(1, 1, 0));
    }

    [Test]
    public async Task FilteredTestBuildsAndRunsWhenTestProjectIsReachedThroughTraversalProject()
    {
        var root = Checkout("a");
        Write(root, "dirs.proj", """
            <Project>
              <ItemGroup>
                <ProjectReference Include="App/App.csproj" />
                <ProjectReference Include="Tests/Tests.csproj" />
              </ItemGroup>
              <Target Name="Restore"><MSBuild Projects="@(ProjectReference)" Targets="Restore" /></Target>
              <Target Name="Build"><MSBuild Projects="@(ProjectReference)" Targets="Build" /></Target>
            </Project>
            """);

        var cold = Dotnet(root, null, [Path.Combine(AppContext.BaseDirectory, "Mida.dll"), "test", "dirs.proj", "--cache", Path.Combine(temp, "cache"), "--include", "Tests/*"]);
        await Assert.That(cold).Contains(TestSummary(1, 0, 0));
        await Assert.That(File.Exists(Path.Combine(root, "Tests", "bin", "Debug", "net10.0", "Tests.dll"))).IsTrue();

        Edit(root, "LibB/B.cs", """=> "b";""", """=> "b".ToString();""");
        var partial = Dotnet(root, null, [Path.Combine(AppContext.BaseDirectory, "Mida.dll"), "test", "dirs.proj", "--cache", Path.Combine(temp, "cache"), "--include", "Tests/*"]);
        await Assert.That(partial).Contains("1 misses");
        await Assert.That(partial).Contains(TestSummary(1, 0, 0));
    }

    [Test]
    public async Task TempDirectoryWithSpecialCharactersDoesNotBreakMSBuildStartup()
    {
        var specialTemp = Path.Combine(temp, OperatingSystem.IsWindows() ? "tmp&dir" : "tmp&a;b");
        Directory.CreateDirectory(specialTemp);
        var env = new Dictionary<string, string>
        {
            ["TMPDIR"] = specialTemp,
            ["TEMP"] = specialTemp,
            ["TMP"] = specialTemp,
            ["NUGET_HTTP_CACHE_PATH"] = Path.Combine(temp, "http"),
        };

        var root = Checkout("a");
        var (exitCode, output) = Start(
            "dotnet",
            root,
            Path.Combine(temp, "packages"),
            env,
            Path.Combine(AppContext.BaseDirectory, "Mida.dll"),
            "build",
            "--cache",
            Path.Combine(temp, "cache"));
        await Assert.That(exitCode).IsEqualTo(0).Because(output);
        await Assert.That(output).Contains("0 hits, 5 misses");
    }
}
