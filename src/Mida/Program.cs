using System.CommandLine;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Build.Locator;

namespace Mida;

internal static class Program
{
    private static int Main(string[] args)
    {
        // Cut off before parsing: after a -- the parser would take the runner's first argument for the solution.
        // shortcut: a response file is expanded after this, so a -- inside one reaches mida's parser, which then refuses
        // the runner's arguments. Split the expanded tokens when someone needs runner arguments in a response file.
        var separator = args is ["test", ..] ? Array.IndexOf(args, "--") : -1;
        var (own, runner) = separator < 0 ? (args, []) : (args[..separator], args[(separator + 1)..]);

        BuildOptions.Command.SetAction(result => Run(BuildOptions.From(result)));
        BuildOptions.TestCommand.SetAction(result => Run(BuildOptions.From(result, runner)));
        BuildOptions.PublishCommand.SetAction(result => Publish([BuildOptions.ForPublish(result)]));
        var root = new RootCommand("Builds and tests .NET solutions through a relocatable cache and publishes web apps.")
        {
            BuildOptions.Command, BuildOptions.TestCommand, BuildOptions.PublishCommand,
        };
        return own is ["publish", ..] && own.Contains("--next", StringComparer.Ordinal)
            ? PublishAll(root, own)
            : root.Parse(own).Invoke();
    }

    private static int PublishAll(RootCommand root, string[] args)
    {
        var groups = new List<BuildOptions>();
        for (var index = 1; index <= args.Length;)
        {
            var end = Array.IndexOf(args, "--next", index);
            if (end < 0)
            {
                end = args.Length;
            }
            string[] command = ["publish", .. args[index..end]];
            var result = root.Parse(command);
            if (result.Errors.Count != 0 || result.Action != BuildOptions.PublishCommand.Action)
            {
                return result.Invoke();
            }

            if (groups.Count != 0 && result.GetResult(BuildOptions.JobsOption) is { Implicit: false })
            {
                Console.Error.WriteLine("mida: specify --jobs once before --next.");
                return 1;
            }
            groups.Add(BuildOptions.ForPublish(result));
            index = end + 1;
        }
        return Publish(groups);
    }

    private static int Publish(List<BuildOptions> groups) => Run(groups[0], groups);

    internal static async Task<int> RunPublisherAsync(BuildOptions job, CancellationToken cancellationToken)
    {
        var host = Environment.ProcessPath!;
        var start = new ProcessStartInfo(host, ["publish", job.Solution, "-o", job.PublishDirectory!])
        {
            WorkingDirectory = Path.GetDirectoryName(job.Solution)!,
        };
        foreach (var (key, value) in job.Properties)
        {
            start.ArgumentList.Add($"-p:{key}={value}");
        }
        if (Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            start.ArgumentList.Insert(0, Environment.GetCommandLineArgs()[0]);
        }

        // Concurrent SDK downloads can race when moving a base image layer into a shared cache.
        using var cache = OperatingSystem.IsLinux() ? new BuildRunner.EphemeralDirectory() : null;
        if (cache != null)
        {
            start.Environment["XDG_CACHE_HOME"] = cache.Path;
        }
        start.Environment[Telemetry.PublishWorkerVariable] = "1";
        if (Telemetry.Current?.Id is { } parent)
        {
            start.Environment["TRACEPARENT"] = parent;
        }
        using var worker = Process.Start(start)!;
        await worker.WaitForExitAsync(cancellationToken);
        return worker.ExitCode;
    }

    private static int Run(BuildOptions options, List<BuildOptions>? publish = null)
    {
        using var telemetry = Telemetry.Start(options, publish is not null);

        // For every process mida starts: NuGet's restore, the worker nodes and the compiler server, which a CI build starts cold.
        // Without PGO's instrumented tier, a repo of 270 projects on the 8-processor pool restored in 11.8 s, not 21.4 s, and built in 60.1 s, not
        // 74.5 s. A value the user set stays. See docs/notes/benchmarks.md
        if (Environment.GetEnvironmentVariable("DOTNET_TieredPGO") is null)
        {
            Environment.SetEnvironmentVariable("DOTNET_TieredPGO", "0");
        }

        var sdk = MSBuildLocator.RegisterDefaults();
        // The folder name keeps the prerelease label that sdk.Version, a System.Version, drops.
        var version = Path.GetFileName(Path.TrimEndingDirectorySeparator(sdk.MSBuildPath));
        var dotnetRoot = Path.GetFullPath(Path.Combine(sdk.MSBuildPath, "..", ".."));

        // Asked beside the build's first steps, which only read: starting dotnet takes as long as finding a stored graph.
        var problem = Task.Run(() => SdkProblemAsync(dotnetRoot, Path.GetDirectoryName(options.Solution)!, version));
        var exitCode = publish is null
            ? Build(options, version, sdk.MSBuildPath, problem, telemetry)
            : MSBuildHost.PublishProjects(publish, problem, telemetry);
        telemetry?.ExitCode = exitCode;
        return exitCode;
    }

    /// <summary>Null when the loaded SDK is the one the solution's directory selects.</summary>
    private static async Task<string?> SdkProblemAsync(string dotnetRoot, string directory, string version)
    {
        // The SDK that dotnet resolves for the solution's directory, as dotnet build would pick it.
        var (exitCode, output, error) = await DotnetAsync(dotnetRoot, directory, ["--version"], CancellationToken.None);
        return SdkProblem(exitCode, output, error, version);
    }

    internal static string? SdkProblem(int exitCode, string output, string error, string version)
    {
        if (exitCode != 0)
        {
            return (output + error).Trim();
        }

        var selected = output.Trim();
        // The Locator skips an SDK newer than the runtime it runs on and loads an older one without a word.
        return selected == version
            ? null
            : $"global.json selects SDK {selected}, but mida runs on .NET {Environment.Version} and could only load SDK {version}. Run mida on the runtime of SDK {selected}.";
    }

    /// <summary>Runs the dotnet under <paramref name="dotnetRoot"/> to its end, in this directory when none is given.</summary>
    public static async Task<(int ExitCode, string Output, string Error)> DotnetAsync(
        string dotnetRoot, string? directory, IEnumerable<string> arguments, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(Path.Combine(dotnetRoot, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"), arguments)
        {
            WorkingDirectory = directory ?? string.Empty,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        // Set by a dotnet test above this one, it crashes the reporter of a test application started here.
        start.Environment.Remove("TESTINGPLATFORM_DOTNETTEST_EXECUTIONID");
        using var process = Process.Start(start)!;

        // Both at once: a process that fills one pipe while the other is being read to its end would never finish.
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        return (process.ExitCode, await output, await error);
    }

    // Not inlined: the JIT would bind Microsoft.Build types before the Locator registers the SDK.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Build(BuildOptions options, string sdkVersion, string sdkPath, Task<string?> sdkProblem, Telemetry? telemetry) =>
        new BuildRunner(options, sdkVersion, sdkPath, sdkProblem, telemetry).Run();
}
