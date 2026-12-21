using System.IO.Compression;
using System.Security.Cryptography;
using static Mida.Tests.TestRepo;

namespace Mida.Tests;

public sealed class NuGetCacheTests : IDisposable
{
    [ClassDataSource<GcsEmulator>(Shared = SharedType.PerTestSession)]
    public required GcsEmulator Emulator { get; init; }

    private const string Imported = "Fixture.Import";
    private const string Download = "Fixture.Download";
    private const string Installed = "NuGet cache restored";
    private readonly string temp = Temp();

    public NuGetCacheTests()
    {
        Directory.CreateDirectory(Feed);
        Package(Feed, Imported);
        Package(Feed, Download);
    }

    private string Feed => Path.Combine(temp, "feed");
    private string Store => Path.Combine(temp, "store");
    private string Objects => Path.Combine(Store, "v1", "nuget");
    private string Plan => Directory.GetFiles(Objects).Single();

    public void Dispose() => Directory.Delete(temp, recursive: true);

    private static void Package(string feed, string name)
    {
        using var package = ZipFile.Open(Path.Combine(feed, name + ".1.0.0.nupkg"), ZipArchiveMode.Create);
        using (var spec = new StreamWriter(package.CreateEntry(name + ".nuspec").Open()))
        {
            spec.Write($"<package><metadata><id>{name}</id><version>1.0.0</version><authors>test</authors><description>fixture</description></metadata></package>");
        }

        if (name == Download)
        {
            package.CreateEntry("tools/subdir/empty/");
            foreach (var file in new[] { "Fixture.dll", "Fixture.xml", "fr/Fixture.xml", "config.xml" })
            {
                using var entry = new StreamWriter(package.CreateEntry($"lib/netstandard2.0/{file}").Open());
                entry.Write("fixture");
            }
        }

        using var props = new StreamWriter(package.CreateEntry($"build/{name}.props").Open());
        props.Write("<Project><PropertyGroup><FromFixture>yes</FromFixture></PropertyGroup></Project>");
    }

    private string Clone(string folder)
    {
        var path = Path.Combine(temp, folder);
        Write(path, "global.json", GlobalJson);
        Write(path, "NuGet.Config", $"""<configuration><packageSources><clear/><add key="test" value="{System.Security.SecurityElement.Escape(Feed)}"/></packageSources></configuration>""");
        Write(path, "Repo.slnx", """<Solution><Project Path="A/A.csproj"/><Project Path="B/B.csproj"/></Solution>""");
        foreach (var project in new[] { "A", "B" })
        {
            Write(path, $"{project}/{project}.csproj", $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net{Environment.Version.Major}.0</TargetFramework>
                    <NuGetAudit>false</NuGetAudit>
                    <OutputType>Exe</OutputType>
                    <IsTestingPlatformApplication>true</IsTestingPlatformApplication>
                  </PropertyGroup>
                  <ItemGroup>
                    <None Include="optional.txt" Condition="Exists('optional.txt')" />
                    <PackageReference Include="{Imported}" Version="1.0.0" />
                    <PackageDownload Include="{Download}" Version="[1.0.0]" />
                  </ItemGroup>
                  <Target Name="RequirePackage" BeforeTargets="Build;Publish">
                    <Error Condition="'$(FromFixture)' != 'yes'" Text="Missing package import" />
                  </Target>
                </Project>
                """);
            Write(path, $"{project}/Program.cs", "return 0;");
        }

        return path;
    }

    private string Packages(string job) => Path.Combine(temp, "packages", job);

    private (int ExitCode, string Output) Mida(string root, string packages, string command, params string[] flags) =>
        Start("dotnet", root, packages, [Path.Combine(AppContext.BaseDirectory, "Mida.dll"), command, "--cache", Store, "--print-keys", .. flags]);

    private string Build(string name, params string[] flags)
    {
        var (code, output) = Mida(Clone(name), Packages(name), "build", flags);
        if (code != 0)
        {
            Assert.Fail(output);
        }

        return output;
    }

    private static Dictionary<string, string> Files(string root) =>
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(root, f), f => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(f))), StringComparer.Ordinal);

    private static Dictionary<string, string> InstalledFiles(string root) =>
        Files(root).Where(p => !p.Key.EndsWith(".nupkg", StringComparison.Ordinal)).ToDictionary(StringComparer.Ordinal);

    [Test]
    public async Task RepeatedSeparatorsInstallToTheSamePathAsNuGet()
    {
        using (var package = ZipFile.Open(Path.Combine(Feed, Download + ".1.0.0.nupkg"), ZipArchiveMode.Update))
        {
            using var file = new StreamWriter(package.CreateEntry("build//extra.targets").Open());
            file.Write("<Project />");
        }

        Build("writer");
        Directory.Move(Feed, Feed + "-gone");
        await Assert.That(Build("reader", "--read-only")).Contains(Installed);
        await Assert.That(Files(Packages("reader"))).IsEquivalentTo(InstalledFiles(Packages("writer")));
        await Assert.That(File.Exists(Path.Combine(Packages("reader"), "fixture.download", "1.0.0", "build", "extra.targets"))).IsTrue();
    }

    [Test]
    public async Task RelocatedCloneBuildsAndPublishesFromTheCacheWithoutAFeed()
    {
        Build("a");
        var stored = Files(Store);
        Directory.Move(Feed, Feed + "-gone");
        var clone = Path.Combine("other", "b");
        var output = Build(clone, "--read-only");

        await Assert.That(output).Contains(Installed);
        await Assert.That(output).Contains("2 hits, 0 misses");
        await Assert.That(output).DoesNotContain("restore skipped");
        await Assert.That(Files(Packages(clone))).IsEquivalentTo(InstalledFiles(Packages("a")));
        var empty = Path.Combine("fixture.download", "1.0.0", "tools", "subdir", "empty");
        await Assert.That(Directory.Exists(Path.Combine(Packages("a"), empty))).IsTrue();
        await Assert.That(Directory.Exists(Path.Combine(Packages(clone), empty))).IsTrue();
        await Assert.That(Files(Store)).IsEquivalentTo(stored);
        Dotnet(Path.Combine(temp, clone), Packages(clone), "build", "Repo.slnx", "--no-restore");
        Dotnet(Path.Combine(temp, clone), Packages(clone), "publish", "A/A.csproj", "-c", "Debug", "--no-build");
    }

    [Test]
    [Arguments("--read-only", false)]
    [Arguments("--evaluate", false)]
    [Arguments("--read-only", true)]
    public async Task FailedRestoreRequiresSuccessfulRetryBeforeReplay(string option, bool partiallyInstalled)
    {
        Build("writer");
        if (partiallyInstalled)
        {
            Directory.CreateDirectory(Packages("reader"));
            Directory.Move(Path.Combine(Packages("writer"), "fixture.download"), Path.Combine(Packages("reader"), "fixture.download"));
        }

        var blocked = Clone("blocked");
        Directory.CreateDirectory(Path.Combine(blocked, "A", "obj", "project.assets.json"));
        var failed = Mida(blocked, Packages("reader"), "build", option);
        await Assert.That(failed.ExitCode).IsNotEqualTo(0);
        await Assert.That(File.Exists(Path.Combine(Packages("reader"), "fixture.import", "1.0.0", ".nupkg.metadata"))).IsTrue();

        if (partiallyInstalled)
        {
            var other = Start("dotnet", Clone("other"), Packages("reader"),
                [Path.Combine(AppContext.BaseDirectory, "Mida.dll"), "build", "--cache", Path.Combine(temp, "other-store")]);
            await Assert.That(other.ExitCode).IsEqualTo(0).Because(other.Output);
        }

        var retry = Mida(Clone("retry"), Packages("reader"), "build", "--read-only");
        await Assert.That(retry.ExitCode).IsEqualTo(0).Because(retry.Output);
        await Assert.That(retry.Output).Contains("Graph from the store");
        await Assert.That(retry.Output).DoesNotContain("restore skipped");
        var warm = Mida(Clone("warm"), Packages("reader"), "build", "--read-only");
        await Assert.That(warm.ExitCode).IsEqualTo(0).Because(warm.Output);
        await Assert.That(warm.Output).Contains("restore skipped");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DamagedSnapshotLeavesNoPartialPackages(bool corrupt)
    {
        Build("a");
        var hash = File.ReadAllLines(Plan)[1];
        var part = Directory.GetFiles(Store, hash, SearchOption.AllDirectories).Single();
        if (corrupt)
        {
            File.WriteAllText(part, "corrupt");
        }
        else
        {
            File.Delete(part);
        }

        var before = Files(Store);
        var result = Build("reader", "--read-only");
        await Assert.That(result).Contains("NuGet cache unavailable");
        await Assert.That(result).DoesNotContain(Installed);
        await Assert.That(Files(Packages("reader"))).IsEquivalentTo(Files(Packages("a")));
        await Assert.That(Files(Store)).IsEquivalentTo(before);
    }

    [Test]
    public async Task SkipsOnlyXmlDocumentationWhenTheSdkRequestsIt()
    {
        string WithSkip(string name, params string[] flags)
        {
            var (code, output) = Start("dotnet", Clone(name), Packages(name), new Dictionary<string, string> { ["NUGET_XMLDOC_MODE"] = "skip" },
                [Path.Combine(AppContext.BaseDirectory, "Mida.dll"), "build", "--cache", Store, .. flags]);
            if (code != 0)
            {
                Assert.Fail(output);
            }

            return output;
        }

        WithSkip("a");
        Directory.Move(Feed, Feed + "-gone");
        await Assert.That(WithSkip("reader", "--read-only")).Contains(Installed);
        var lib = Path.Combine(Packages("reader"), "fixture.download", "1.0.0", "lib", "netstandard2.0");
        await Assert.That(File.Exists(Path.Combine(lib, "config.xml"))).IsTrue();
        await Assert.That(File.Exists(Path.Combine(lib, "Fixture.xml"))).IsFalse();
        await Assert.That(File.Exists(Path.Combine(lib, "fr", "Fixture.xml"))).IsFalse();
        await Assert.That(Files(Packages("reader"))).IsEquivalentTo(InstalledFiles(Packages("a")));
    }

    [Test]
    public async Task LockedRestoreRechecksChangedLocksBeforeUsingPackages()
    {
        var seed = Clone("seed");
        Dotnet(seed, Packages("seed"), "restore", "Repo.slnx", "--use-lock-file");
        string Locked(string name)
        {
            var clone = Clone(name);
            foreach (var project in new[] { "A", "B" })
            {
                File.Copy(Path.Combine(seed, project, "packages.lock.json"), Path.Combine(clone, project, "packages.lock.json"));
            }

            return clone;
        }

        const string LockedMode = "-p:RestoreLockedMode=true";
        var writer = Mida(Locked("writer"), Packages("writer"), "build", LockedMode);
        await Assert.That(writer.ExitCode).IsEqualTo(0).Because(writer.Output);
        var hit = Mida(Locked("reader"), Packages("reader"), "build", LockedMode, "--read-only");
        await Assert.That(hit.ExitCode).IsEqualTo(0).Because(hit.Output);
        await Assert.That(hit.Output).Contains(Installed);
        var changed = Locked("changed");
        Write(changed, "A/packages.lock.json", """{"version":1,"dependencies":{}}""");
        var miss = Mida(changed, Packages("changed"), "build", LockedMode, "--read-only");
        await Assert.That(miss.ExitCode).IsNotEqualTo(0);
        await Assert.That(miss.Output).Contains("NU1004");
        await Assert.That(miss.Output).DoesNotContain(Installed);
    }

    [Test]
    public async Task FreshRunnerFindsPackagesForALaterGraphAfterAddingSource()
    {
        Build("original");
        string WithSource(string name)
        {
            var root = Clone(name);
            Write(root, "A/Added.cs", "public class Added { }");
            return root;
        }

        var writer = Mida(WithSource("writer"), Packages("writer"), "build");
        await Assert.That(writer.ExitCode).IsEqualTo(0).Because(writer.Output);
        await Assert.That(writer.Output).DoesNotContain(Installed);
        Directory.Move(Feed, Feed + "-gone");

        var reader = Mida(WithSource("reader"), Packages("reader"), "build", "--read-only");
        await Assert.That(reader.ExitCode).IsEqualTo(0).Because(reader.Output);
        await Assert.That(reader.Output).Contains(Installed);
        await Assert.That(reader.Output).Contains("Graph from the store");
        await Assert.That(reader.Output).Contains("2 hits, 0 misses");
    }

    [Test]
    public async Task BackfillsExistingGraphAndServesTests()
    {
        Directory.CreateDirectory(Path.Combine(Packages("a"), "existing"));
        var first = Mida(Clone("a"), Packages("a"), "build");
        await Assert.That(first.ExitCode).IsEqualTo(0).Because(first.Output);
        await Assert.That(Directory.Exists(Objects)).IsFalse();

        await Assert.That(Build("b")).Contains("Graph from the store");
        Directory.Move(Feed, Feed + "-gone");
        var tests = Mida(Clone("c"), Packages("c"), "test", "--read-only");
        await Assert.That(tests.ExitCode).IsEqualTo(0).Because(tests.Output);
        await Assert.That(tests.Output).Contains(Installed);
        await Assert.That(tests.Output).Contains(TestSummary(2, 0, 0));
    }

    [Test]
    public async Task AnEmbeddedPackageIsPreservedAsContent()
    {
        using (var package = ZipFile.Open(Path.Combine(Feed, Download + ".1.0.0.nupkg"), ZipArchiveMode.Update))
        {
            using var nested = new StreamWriter(package.CreateEntry("tools/nested.nupkg").Open());
            nested.Write("template");
        }

        Build("writer");
        Directory.Move(Feed, Feed + "-gone");
        await Assert.That(Build("reader", "--read-only")).Contains(Installed);
        await Assert.That(File.ReadAllText(Path.Combine(Packages("reader"), "fixture.download", "1.0.0", "tools", "nested.nupkg"))).IsEqualTo("template");
    }

    [Test]
    public async Task ExistingFilesAreNeitherReplacedNorPublished()
    {
        var packages = Directory.CreateDirectory(Packages("a"));
        var existing = Path.Combine(packages.FullName, "existing");
        File.WriteAllText(existing, "untouched");
        await Assert.That(Build("a")).DoesNotContain(Installed);
        await Assert.That(Directory.Exists(Objects)).IsFalse();
        Build("writer");
        var other = Directory.CreateDirectory(Packages("reader"));
        File.Move(existing, Path.Combine(other.FullName, "existing"));
        await Assert.That(Build("reader", "--read-only")).DoesNotContain(Installed);
        await Assert.That(File.ReadAllText(Path.Combine(other.FullName, "existing"))).IsEqualTo("untouched");
    }

    [Test]
    public async Task StricterVerificationUsesSdkInstallation()
    {
        var (code, output) = Start("dotnet", Clone("writer"), Packages("writer"), new Dictionary<string, string> { ["DOTNET_NUGET_SIGNATURE_VERIFICATION"] = "true" },
            [Path.Combine(AppContext.BaseDirectory, "Mida.dll"), "build", "--cache", Store]);
        await Assert.That(code).IsEqualTo(0).Because(output);
        await Assert.That(Directory.Exists(Objects)).IsFalse();
        Build("a");

        Directory.Move(Feed, Feed + "-gone");
        var (reader, log) = Start("dotnet", Clone("strict"), Packages("strict"), new Dictionary<string, string> { ["DOTNET_NUGET_SIGNATURE_VERIFICATION"] = "true" },
            [Path.Combine(AppContext.BaseDirectory, "Mida.dll"), "build", "--read-only", "--cache", Store]);
        await Assert.That(reader).IsNotEqualTo(0);
        await Assert.That(log).DoesNotContain(Installed);
    }

    [Test]
    public async Task SolutionInSubfolderUsesSharedConfigButRejectsProjectConfig()
    {
        string Solution(string job)
        {
            var root = Clone(job);
            Directory.CreateDirectory(Path.Combine(root, ".git"));
            Write(root, "build/Repo.slnx", """<Solution><Project Path="../A/A.csproj"/></Solution>""");
            return Path.Combine(root, "build");
        }

        var writer = Mida(Solution("writer"), Packages("writer"), "build");
        await Assert.That(writer.ExitCode).IsEqualTo(0).Because(writer.Output);
        Directory.Move(Feed, Feed + "-gone");
        var reader = Mida(Solution("reader"), Packages("reader"), "build", "--read-only");
        await Assert.That(reader.ExitCode).IsEqualTo(0).Because(reader.Output);
        await Assert.That(reader.Output).Contains(Installed);

        var changed = Solution("changed");
        Write(Path.Combine(temp, "changed"), "A/NuGet.Config", "<configuration/>");
        var nested = Mida(changed, Packages("changed"), "build", "--read-only");
        await Assert.That(nested.ExitCode).IsNotEqualTo(0);
        await Assert.That(nested.Output).DoesNotContain(Installed);
        await Assert.That(nested.Output).Contains("NU1301");
    }

    [Test]
    public async Task FailedGraphWriteSkipsPackagePublicationAndStillBuilds()
    {
        var directory = Directory.CreateDirectory(Path.Combine(Store, "v5"));
        File.WriteAllText(Path.Combine(directory.FullName, "graph"), "block graph writes");
        var output = Build("writer");
        await Assert.That(output).Contains(". Not stored:");
        await Assert.That(output).DoesNotContain("NuGet packages not stored");
        await Assert.That(Directory.Exists(Objects)).IsFalse();
    }

    [Test]
    public async Task FailedPackagePublicationDoesNotReportGraphFailure()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Objects)!);
        File.WriteAllText(Objects, "block publication");

        var output = Build("writer");
        await Assert.That(output).Contains("warning: NuGet packages not stored");
        await Assert.That(output).DoesNotContain(". Not stored:");
        var retry = Build("retry");
        await Assert.That(retry).Contains("Graph from the store");
        await Assert.That(retry).Contains("warning: NuGet packages not stored");
        await Assert.That(retry).DoesNotContain(". Not stored:");
    }

    [Test]
    [Arguments("Directory.Solution.props")]
    [Arguments("before.Repo.slnx.targets")]
    public async Task SolutionImportsPreventPublishingPackages(string name)
    {
        var root = Clone("writer");
        Write(root, name, "<Project/>");
        var writer = Mida(root, Packages("writer"), "build");
        await Assert.That(writer.ExitCode).IsEqualTo(0).Because(writer.Output);
        await Assert.That(Directory.Exists(Objects)).IsFalse();
    }

    [Test]
    public async Task NestedIntermediateDirectoriesAllowPackageReuse()
    {
        string WithNestedOutputs(string job)
        {
            var root = Clone(job);
            Write(root, "Directory.Build.props", "<Project><PropertyGroup><BaseIntermediateOutputPath>artifacts/obj/</BaseIntermediateOutputPath></PropertyGroup></Project>");
            return root;
        }

        var writer = Mida(WithNestedOutputs("writer"), Packages("writer"), "build");
        await Assert.That(writer.ExitCode).IsEqualTo(0).Because(writer.Output);
        Directory.Move(Feed, Feed + "-gone");
        var reader = Mida(WithNestedOutputs("reader"), Packages("reader"), "build", "--read-only");
        await Assert.That(reader.ExitCode).IsEqualTo(0).Because(reader.Output);
        await Assert.That(reader.Output).Contains(Installed);
    }

    [Test]
    public async Task NestedConfigBypassesTheSnapshot()
    {
        Build("a");
        Directory.Move(Feed, Feed + "-gone");
        var b = Clone("b");
        Write(b, "B/NuGet.Config", "<configuration/>");
        var changed = Mida(b, Packages("b"), "build", "--read-only");
        await Assert.That(changed.ExitCode).IsNotEqualTo(0);
        await Assert.That(changed.Output).DoesNotContain(Installed);
        await Assert.That(changed.Output).Contains("NU1301");
    }

    [Test]
    public async Task SnapshotPrecedesChangesMadeByBuildTargets()
    {
        string WithTarget(string name)
        {
            var clone = Clone(name);
            var project = Path.Combine(clone, "A", "A.csproj");
            var changed = File.ReadAllText(project).Replace("</Project>", """
                <Target Name="ChangePackage" AfterTargets="Build">
                  <WriteLinesToFile File="$(NuGetPackageRoot)/fixture.download/1.0.0/lib/netstandard2.0/config.xml" Lines="changed" Overwrite="true" />
                </Target></Project>
                """, StringComparison.Ordinal);
            File.WriteAllText(project, changed);
            return clone;
        }

        string Config(string job) => Path.Combine(Packages(job), "fixture.download", "1.0.0", "lib", "netstandard2.0", "config.xml");
        var writer = Mida(WithTarget("a"), Packages("a"), "build");
        await Assert.That(writer.ExitCode).IsEqualTo(0).Because(writer.Output);
        await Assert.That(File.ReadAllText(Config("a")).Trim()).IsEqualTo("changed");
        var reader = Mida(WithTarget("b"), Packages("b"), "build", "--read-only");
        await Assert.That(reader.ExitCode).IsEqualTo(0).Because(reader.Output);
        await Assert.That(reader.Output).Contains(Installed);
        await Assert.That(File.ReadAllText(Config("b"))).IsEqualTo("fixture");
    }

    [Test]
    public async Task ConditionalRestoreSourceCannotBeMaskedByPrefetch()
    {
        var other = Directory.CreateDirectory(Path.Combine(temp, "other"));
        string WithOverride(string name)
        {
            var clone = Clone(name);
            Write(clone, "Directory.Build.props", $"""
                <Project><PropertyGroup>
                  <RestoreSources Condition="Exists('$(MSBuildProjectDirectory)/obj/use-other')">{System.Security.SecurityElement.Escape(other.FullName)}</RestoreSources>
                </PropertyGroup></Project>
                """);
            return clone;
        }

        var writer = Mida(WithOverride("a"), Packages("a"), "build");
        await Assert.That(writer.ExitCode).IsEqualTo(0).Because(writer.Output);
        await Assert.That(Directory.Exists(Objects)).IsFalse();
        var clone = WithOverride("b");
        Write(clone, "A/obj/use-other", "yes");
        Write(clone, "B/obj/use-other", "yes");
        var reader = Mida(clone, Packages("b"), "build");
        await Assert.That(reader.ExitCode).IsNotEqualTo(0);
        await Assert.That(reader.Output).Contains("NU1101");
        await Assert.That(reader.Output).DoesNotContain(Installed);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ImportThatOnlyRunsBeforeRestoreCanChangeTheSource(bool nested)
    {
        string WithImport(string name, string props)
        {
            var root = Clone(name);
            Write(root, "cold.props", props);
            Write(root, "Directory.Build.props", nested ? """
                <Project>
                  <Choose>
                    <When Condition="'x' == 'x'">
                      <PropertyGroup>
                        <Cold Condition="!Exists('$(MSBuildProjectDirectory)/obj/project.assets.json')">true</Cold>
                      </PropertyGroup>
                    </When>
                  </Choose>
                  <Import Project="cold.props" Condition="'$(Cold)' == 'true'"/>
                </Project>
                """ : """
                <Project>
                  <Import Project="cold.props" Condition="!Exists('$(MSBuildProjectDirectory)/obj/project.assets.json')"/>
                </Project>
                """);
            return root;
        }

        var writer = Mida(WithImport("a", "<Project/>"), Packages("a"), "build");
        await Assert.That(writer.ExitCode).IsEqualTo(0).Because(writer.Output);
        await Assert.That(Directory.Exists(Objects)).IsFalse();
        var other = Directory.CreateDirectory(Path.Combine(temp, "other"));
        var changed = WithImport("b", $"<Project><PropertyGroup><RestoreSources>{System.Security.SecurityElement.Escape(other.FullName)}</RestoreSources></PropertyGroup></Project>");
        var reader = Mida(changed, Packages("b"), "build", "--read-only");
        await Assert.That(reader.ExitCode).IsNotEqualTo(0);
        await Assert.That(reader.Output).Contains("NU1101");
        await Assert.That(reader.Output).DoesNotContain(Installed);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task NewConditionalImportIsCheckedBeforeInstallingPackages(bool wildcard)
    {
        string WithImport(string name)
        {
            var clone = Clone(name);
            var import = wildcard
                ? """<Import Project="$(MSBuildProjectDirectory)/*/other.props"/>"""
                : """<Import Project="$(MSBuildProjectDirectory)/obj/other.props" Condition="Exists('$(MSBuildProjectDirectory)/obj/other.props')"/>""";
            Write(clone, "Directory.Build.props", $"<Project>{import}</Project>");
            return clone;
        }

        var writer = Mida(WithImport("a"), Packages("a"), "build");
        await Assert.That(writer.ExitCode).IsEqualTo(0).Because(writer.Output);
        await Assert.That(Directory.Exists(Objects)).IsEqualTo(wildcard);
        var other = Directory.CreateDirectory(Path.Combine(temp, "other"));
        var clone = WithImport("b");
        var props = $"<Project><PropertyGroup><RestoreSources>{System.Security.SecurityElement.Escape(other.FullName)}</RestoreSources></PropertyGroup></Project>";
        var directory = wildcard ? "new" : "obj";
        Write(clone, $"A/{directory}/other.props", props);
        Write(clone, $"B/{directory}/other.props", props);
        var reader = Mida(clone, Packages("b"), "build", "--read-only");
        await Assert.That(reader.ExitCode).IsNotEqualTo(0);
        await Assert.That(reader.Output).Contains("NU1101");
        await Assert.That(reader.Output).DoesNotContain(Installed);
    }

    [Test]
    public async Task BucketServesAPackageColdReader()
    {
        var cache = $"gs://{Emulator.Bucket}/{Emulator.Prefix()}";
        string[] args = [Path.Combine(AppContext.BaseDirectory, "Mida.dll"), "build", "--cache", cache];
        Dotnet(Clone("a"), Packages("a"), args);
        Directory.Move(Feed, Feed + "-gone");
        var output = Dotnet(Clone("b"), Packages("b"), [.. args, "--read-only"]);
        await Assert.That(output).Contains(Installed);
        await Assert.That(output).Contains("2 hits, 0 misses");
        await Assert.That(Files(Packages("b"))).IsEquivalentTo(InstalledFiles(Packages("a")));
    }

    [Test]
    public async Task EvaluateAndInvalidDescriptorsFallBackToRealRestore()
    {
        Build("a");
        File.WriteAllText(Plan, "invalid snapshot");
        var output = Build("invalid", "--read-only");
        await Assert.That(output).Contains("NuGet cache unavailable");
        await Assert.That(output).Contains("2 hits, 0 misses");
        var evaluated = Build("evaluated", "--evaluate");
        await Assert.That(evaluated).DoesNotContain(Installed);
        await Assert.That(evaluated).DoesNotContain("NuGet cache unavailable");
        await Assert.That(evaluated).Contains("Graph evaluated: --evaluate");
    }
}
