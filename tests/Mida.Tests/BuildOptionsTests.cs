namespace Mida.Tests;

public sealed class BuildOptionsTests : IDisposable
{
    private readonly string temp = Directory.CreateTempSubdirectory("mida-tests-").FullName;
    private readonly string solution;

    public BuildOptionsTests()
    {
        solution = Path.Combine(temp, "repo.sln");
        File.WriteAllText(solution, string.Empty);
    }

    public void Dispose() => Directory.Delete(temp, recursive: true);

    [Test]
    public async Task NoBuildRejectsBuildAndKeyRequests()
    {
        var result = BuildOptions.TestCommand.Parse([solution, "--no-build"]);
        await Assert.That(result.Errors).IsEmpty();
        await Assert.That(BuildOptions.From(result, []).Test?.NoBuild).IsTrue();
        await Assert.That(BuildOptions.TestCommand.Parse([solution, "--no-build", "--build-all"]).Errors).IsNotEmpty();
        await Assert.That(BuildOptions.TestCommand.Parse([solution, "--no-build", "--print-keys"]).Errors).IsNotEmpty();
        await Assert.That(BuildOptions.TestCommand.Parse([solution, "--no-build", "--key-details", "out"]).Errors).IsNotEmpty();
    }

    [Test]
    public async Task ParsesEveryOption()
    {
        var options = BuildOptions.Parse([solution, "--print-keys", "--key-details", "out", "--cache", "store", "--evaluate"]);

        Assert.NotNull(options);
        await Assert.That(options.Solution).IsEqualTo(Path.GetFullPath(solution));
        await Assert.That(options.PrintKeys).IsTrue();
        await Assert.That(options.Evaluate).IsTrue();
        await Assert.That(options.KeyDetailsDirectory).IsEqualTo(Path.GetFullPath("out"));
        await Assert.That(options.CacheDirectory).IsEqualTo(Path.GetFullPath("store"));
    }

    [Test]
    [Arguments("gs://bucket", "")]
    [Arguments("gs://bucket/", "")]
    [Arguments("gs://bucket/team/mida/", "team/mida/")]
    public async Task ParsesARemoteCache(string remote, string prefix)
    {
        var options = BuildOptions.Parse([solution, "--cache", remote, "--read-only"]);

        Assert.NotNull(options);
        await Assert.That(options.Bucket).IsEqualTo("bucket");
        await Assert.That(options.BucketPrefix).IsEqualTo(prefix);
        await Assert.That(options.CacheDirectory).IsNull();
        await Assert.That(options.ReadOnly).IsTrue();
    }

    [Test]
    public async Task UsesOneCacheAndDefaultsToLocal()
    {
        await Assert.That(BuildOptions.Parse([solution, "--cache", "gs://bucket", "--cache", "store"])).IsNull();
        await Assert.That(BuildOptions.Parse([solution])?.CacheDirectory).IsNotNull();
    }

    [Test]
    public async Task ParsesProperties()
    {
        var options = BuildOptions.Parse([solution, "-p:Configuration=Release", "-p:DefineConstants=A;B", "-p:Empty=", "--configuration", "Debug", "-p", "Spaced=yes"]);

        Assert.NotNull(options);
        await Assert.That(options.Properties).IsEquivalentTo(new Dictionary<string, string>
        {
            ["Configuration"] = "Debug",
            ["DefineConstants"] = "A;B",
            ["Empty"] = string.Empty,
            ["Spaced"] = "yes",
        });
    }

    [Test]
    [Arguments("--unknown")]
    [Arguments("--no-build")]
    [Arguments("--key-details")]
    [Arguments("--cache")]
    [Arguments("-c")]
    [Arguments("-p:NoValue")]
    [Arguments("-p:=value")]
    public async Task RejectsBadArguments(string badOption) =>
        await Assert.That(BuildOptions.Parse([solution, badOption])).IsNull();

    [Test]
    public async Task RejectsTwoSolutions()
    {
        var second = Path.Combine(temp, "two.sln");
        File.WriteAllText(second, string.Empty);

        await Assert.That(BuildOptions.Parse([solution, second])).IsNull();
    }

    [Test]
    public async Task RejectsMissingSolutionOrDirectory()
    {
        var missing = Path.Combine(temp, "missing", "App.sln");
        var missingResult = BuildOptions.Command.Parse([missing]);
        await Assert.That(missingResult.Errors).IsNotEmpty();
        await Assert.That(missingResult.Errors[0].Message).Contains("does not exist");

        var dirResult = BuildOptions.Command.Parse([temp]);
        await Assert.That(dirResult.Errors).IsNotEmpty();
        await Assert.That(dirResult.Errors[0].Message).Contains("does not exist");
    }

    [Test]
    [Arguments("")]
    [Arguments("   ")]
    [Arguments("gs://")]
    [Arguments("gs:///prefix")]
    public async Task RejectsABucketWithoutAName(string remote) =>
        await Assert.That(BuildOptions.Parse([solution, "--cache", remote])).IsNull();

    [Test]
    public async Task RejectsTwoConfigurations() =>
        await Assert.That(BuildOptions.Parse([solution, "-c", "Release", "-c", "Debug"])).IsNull();

    [Test]
    public async Task SdkProblemIgnoresStderrWhenDotnetVersionMatches()
    {
        await Assert.That(Program.SdkProblem(0, "10.0.100\n", "warning: loader notice\n", "10.0.100")).IsNull();
        await Assert.That(Program.SdkProblem(0, "11.0.100\n", "warning\n", "10.0.100")).Contains("11.0.100");
        await Assert.That(Program.SdkProblem(1, string.Empty, "fatal error\n", "10.0.100")).IsEqualTo("fatal error");
        await Assert.That(Program.SdkProblem(1, "stdout err\n", "stderr err\n", "10.0.100")).IsEqualTo("stdout err\nstderr err");
    }

    [Test]
    public async Task StorageScopeRespectsReadOnly()
    {
        await Assert.That(BuildRunner.StorageScope(readOnly: true)).IsEqualTo("https://www.googleapis.com/auth/devstorage.read_only");
        await Assert.That(BuildRunner.StorageScope(readOnly: false)).IsEqualTo("https://www.googleapis.com/auth/devstorage.read_write");
    }
}
