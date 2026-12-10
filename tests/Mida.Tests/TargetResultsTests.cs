namespace Mida.Tests;

public sealed class TargetResultsTests
{
    private static readonly string Disk = Path.GetPathRoot(Path.GetTempPath())!;

    private static string At(params string[] parts) => Path.Combine([Disk, .. parts]);

    private static string Moved(string value, (string Repo, string? Packages) here, (string Repo, string? Packages) there) =>
        TargetResults.Detokenize(
            TargetResults.Tokenize(value, new TargetResults(here.Repo).Roots(here.Packages)),
            new TargetResults(there.Repo).Roots(there.Packages));

    // A container's checkout at /src, with a project that has a src directory of its own.
    [Test]
    public async Task DirectoryNamedAsTheCheckoutStaysWhereItIs() =>
        await Assert.That(Moved(At("src", "MyApp", "src", "bin", "MyApp.dll"), (At("src"), null), (At("work", "repo"), null)))
            .IsEqualTo(At("work", "repo", "MyApp", "src", "bin", "MyApp.dll"));

    [Test]
    public async Task SiblingOfTheCheckoutIsNotInIt() =>
        await Assert.That(Moved(At("src2", "a.dll"), (At("src"), null), (At("work", "repo"), null))).IsEqualTo(At("src2", "a.dll"));

    [Test]
    public async Task PackageFolderInsideTheRepoComesBackAsThePackageFolder() =>
        await Assert.That(Moved($"{At("src", "packages", "x", "1.0.0")}|{At("src", "A", "a.dll")}", (At("src"), At("src", "packages")), (At("work", "repo"), At("opt", "packages"))))
            .IsEqualTo($"{At("opt", "packages", "x", "1.0.0")}|{At("work", "repo", "A", "a.dll")}");

    [Test]
    public async Task ManifestOfAnEarlierVersionStillComesBack() =>
        await Assert.That(TargetResults.Detokenize("{RepoRoot}/A/a.dll|{NuGetPackageRoot}/x", new TargetResults(At("work", "repo")).Roots(At("opt", "packages"))))
            .IsEqualTo($"{At("work", "repo", "A")}/a.dll|{At("opt", "packages", "x")}");

    [Test]
    public async Task RootAtTopOfDiskDoesNotDoubleItsSeparator() =>
        await Assert.That(TargetResults.Detokenize("{RepoRoot}/A/a.dll", new TargetResults(Disk).Roots(null)))
            .IsEqualTo($"{Disk}A/a.dll");
}
