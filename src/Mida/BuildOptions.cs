using System.CommandLine;

namespace Mida;

internal sealed record BuildOptions(
    string Solution,
    bool PrintKeys,
    string? KeyDetailsDirectory,
    string? CacheDirectory,
    IReadOnlyDictionary<string, string> Properties,
    string? Bucket = null,
    string BucketPrefix = "",
    bool ReadOnly = false,
    bool Evaluate = false,
    TestRun? Test = null,
    bool BuildAll = false,
    string? PublishDirectory = null,
    int PublishJobs = 0)
{
    private const string GcsScheme = "gs://";

    private static readonly Argument<string?> SolutionArgument = new("solution")
    {
        Description = "The .sln or .slnx to build. Defaults to the only one in the current directory.",
        Arity = ArgumentArity.ZeroOrOne,
        DefaultValueFactory = _ => FindSolution(),
    };

    private static readonly Option<string?> ConfigurationOption = new("--configuration", "-c")
    {
        Description = "The build configuration.",
    };

    // One property per -p, unlike dotnet build: splitting on ';' would break values such as DefineConstants.
    private static readonly Option<string[]> PropertyOption = new("--property", "-p")
    {
        Description = "A global property, <name>=<value>. One per -p.",
        Validators =
        {
            result =>
            {
                foreach (var token in result.Tokens.Where(t => t.Value.IndexOf('=', StringComparison.Ordinal) <= 0))
                {
                    result.AddError($"-p takes <name>=<value>, not '{token.Value}'.");
                }
            },
        },
    };

    private static readonly Argument<FileInfo> ProjectArgument = new Argument<FileInfo>("project-or-solution").AcceptExistingOnly();
    private static readonly Option<string?> FrameworkOption = new("--framework", "-f") { Description = "The target framework to publish." };
    private static readonly Option<string?> RuntimeOption = new("--runtime", "-r") { Description = "A restored runtime for the framework-dependent app." };
    private static readonly Option<DirectoryInfo> OutputOption = new("--output", "-o") { Description = "Override PublishDir for one project." };
    internal static readonly Option<int> JobsOption = new("--jobs")
    {
        Description = "Maximum parallel publishes. Defaults to the processor count, with a minimum of two.",
        DefaultValueFactory = _ => Math.Max(2, Environment.ProcessorCount),
        Validators =
        {
            result =>
            {
                if (result.Tokens.Count == 1 && int.TryParse(result.Tokens[0].Value, System.Globalization.CultureInfo.InvariantCulture, out var jobs)
                    && jobs < 1)
                {
                    result.AddError("--jobs must be a positive integer.");
                }
            },
        },
    };

    private static readonly Option<string?> CacheOption = new("--cache")
    {
        Description = "A local directory (default ~/.mida/cache) or gs://<bucket>[/<prefix>].",
        Validators =
        {
            result =>
            {
                var cache = result.Tokens.Count == 1 ? result.Tokens[0].Value : null;
                if (string.IsNullOrWhiteSpace(cache))
                {
                    result.AddError("Specify one non-empty --cache.");
                }
                else if (IsRemote(cache) && cache[GcsScheme.Length..].Split('/')[0].Length == 0)
                {
                    result.AddError($"--cache '{cache}' names no bucket.");
                }
            },
        },
    };

    private static readonly Option<bool> ReadOnlyOption = new("--read-only") { Description = "Do not publish new cache entries." };

    private static readonly Option<bool> EvaluateOption = new("--evaluate")
    {
        Description = "Restore and evaluate every project, even when the store holds a graph that fits. No graph is stored either.",
    };

    private static readonly Option<bool> PrintKeysOption = new("--print-keys") { Description = "Print each project's cache key." };

    private static readonly Option<string?> KeyDetailsOption = new("--key-details")
    {
        Description = "Write the lines of each key to this directory.",
    };

    private static readonly Option<bool> AllOption = new("--all")
    {
        Description = "Run every test project, also one whose pass is in the store.",
    };

    private static readonly Option<bool> BuildAllOption = new("--build-all")
    {
        Description = "Build the whole solution even when only some tests need to run.",
    };

    private static readonly Option<bool> NoBuildOption = new("--no-build")
    {
        Description = "Run existing test assemblies without restoring packages or building projects.",
    };

    private static readonly Option<string[]> IncludeOption = new("--include")
    {
        Description = "Run only the test projects whose path from the repo root matches one of these globs, such as 'tests/Unit/*'. '*' matches '/' too.",
    };

    private static readonly Option<string[]> ExcludeOption = new("--exclude")
    {
        Description = "Do not run the test projects whose path from the repo root matches this glob.",
    };

    private static readonly Option<string[]> CategoryOption = new("--category")
    {
        Description = "Run only the test projects whose MidaTestCategory property names one of these.",
    };

    public static Command Command { get; } = CreateCommand("build", "Restore and build a solution through the cache.");

    public static Command PublishCommand { get; } = new("publish", "Publish built web apps from a project or solution without restoring or compiling. Use --next <project> [options] for separate settings.")
    {
        ProjectArgument, ConfigurationOption, FrameworkOption, RuntimeOption, OutputOption, PropertyOption, JobsOption,
    };

    /// <summary>Everything <c>build</c> takes, and after a <c>--</c> the arguments for each test project's runner, which the parser never sees.</summary>
    public static Command TestCommand { get; } = CreateCommand(
        "test",
        "Build as 'mida build' does, then run the test projects whose pass is not in the store. Arguments after -- go to each test project's runner.",
        AllOption,
        BuildAllOption,
        NoBuildOption,
        IncludeOption,
        ExcludeOption,
        CategoryOption);

    private static string DefaultCacheDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".mida", "cache");

    /// <summary>The arguments after <c>build</c>. Null if they do not parse.</summary>
    public static BuildOptions? Parse(IReadOnlyList<string> args) =>
        Command.Parse(args) is { Errors.Count: 0 } result ? From(result) : null;

    private static Dictionary<string, string> ReadProperties(ParseResult result)
    {
        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in result.GetValue(PropertyOption) ?? [])
        {
            var equals = property.IndexOf('=', StringComparison.Ordinal);
            properties[property[..equals]] = property[(equals + 1)..];
        }

        if (result.GetValue(ConfigurationOption) is { } configuration)
        {
            properties["Configuration"] = configuration;
        }

        return properties;
    }

    public static BuildOptions ForPublish(ParseResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var properties = ReadProperties(result);
        if (result.GetValue(FrameworkOption) is { } framework)
        {
            properties["TargetFramework"] = framework;
        }
        if (result.GetValue(RuntimeOption) is { } runtime)
        {
            properties["RuntimeIdentifier"] = runtime;
            properties.TryAdd("AppendRuntimeIdentifierToOutputPath", "false");
            properties.TryAdd("UseAppHost", "false");
        }
        return new BuildOptions(result.GetRequiredValue(ProjectArgument).FullName, false, null, null, properties,
            PublishDirectory: result.GetValue(OutputOption)?.FullName, PublishJobs: result.GetValue(JobsOption));
    }

    /// <param name="runnerArguments">Not null for <c>mida test</c>: what followed its <c>--</c>.</param>
    public static BuildOptions From(ParseResult result, IReadOnlyList<string>? runnerArguments = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        var cache = result.GetValue(CacheOption) ?? DefaultCacheDirectory;
        var parts = IsRemote(cache) ? cache[GcsScheme.Length..].Split('/', 2) : null;
        var prefix = parts is [_, var folder] && folder.Trim('/') is { Length: > 0 } trimmed ? trimmed + "/" : string.Empty;
        return new BuildOptions(
            Path.GetFullPath(result.GetValue(SolutionArgument)!),
            result.GetValue(PrintKeysOption),
            result.GetValue(KeyDetailsOption) is { } details ? Path.GetFullPath(details) : null,
            parts is null ? Path.GetFullPath(cache) : null,
            ReadProperties(result),
            parts?[0],
            prefix,
            result.GetValue(ReadOnlyOption),
            result.GetValue(EvaluateOption),
            runnerArguments is null ? null : new TestRun(
                result.GetValue(AllOption),
                runnerArguments,
                result.GetValue(IncludeOption) ?? [],
                result.GetValue(ExcludeOption) ?? [],
                result.GetValue(CategoryOption) ?? [],
                result.GetValue(NoBuildOption)),
            runnerArguments is not null && result.GetValue(BuildAllOption));
    }

    private static Command CreateCommand(string name, string description, params Option[] more)
    {
        var command = new Command(name, description)
        {
            SolutionArgument, ConfigurationOption, PropertyOption, CacheOption, ReadOnlyOption, EvaluateOption, PrintKeysOption, KeyDetailsOption,
        };
        foreach (var option in more)
        {
            command.Options.Add(option);
        }

        command.Validators.Add(result =>
        {
            if (name == "test" && result.GetValue(NoBuildOption))
            {
                if (result.GetValue(BuildAllOption))
                {
                    result.AddError("--no-build and --build-all cannot be used together.");
                }
                if (result.GetValue(PrintKeysOption) || result.GetValue(KeyDetailsOption) is not null)
                {
                    result.AddError("--no-build cannot produce --print-keys or --key-details.");
                }
            }

            // A validator's GetValue skips DefaultValueFactory, so the default is looked up again here.
            var solution = result.GetValue(SolutionArgument) ?? FindSolution();
            if (solution is null)
            {
                result.AddError("No solution given, and the current directory does not hold exactly one .sln or .slnx.");
            }
            else if (!File.Exists(solution))
            {
                result.AddError($"Solution '{solution}' does not exist.");
            }
        });
        return command;
    }

    private static bool IsRemote(string cache) => cache.StartsWith(GcsScheme, StringComparison.Ordinal);

    private static string? FindSolution()
    {
        var found = Directory.EnumerateFiles(Directory.GetCurrentDirectory(), "*.sln*")
            .Where(f => Path.GetExtension(f) is ".sln" or ".slnx")
            .ToList();
        return found.Count == 1 ? found[0] : null;
    }
}
