using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Mida;

internal sealed partial class Telemetry : IDisposable
{
    internal const string PublishWorkerVariable = "MIDA_PUBLISH_WORKER";
    private const string Name = "Mida";
    private const int ShutdownTimeoutMilliseconds = 5_000;
    private readonly ActivitySource source;
    private readonly Meter meter;
    private readonly Histogram<double> restore;
    private readonly Histogram<double> compile;
    private readonly Histogram<double> materialize;
    private readonly Histogram<double> publishProject;
    private readonly bool publishWorker;
    private readonly OpenTelemetrySdk sdk;
    private readonly ILogger logger;
    private readonly string command;
    private readonly string backend;
    private readonly Activity? root;
    private readonly long start = Stopwatch.GetTimestamp();

    private Telemetry(BuildOptions options, bool publish, bool publishWorker)
    {
        sdk = OpenTelemetrySdk.Create(builder => builder
            .ConfigureResource(r => r.AddService("mida").AddEnvironmentVariableDetector())
            .WithTracing(t => t.AddSource(Name).AddOtlpExporter())
            .WithMetrics(m => m.AddMeter(Name).AddOtlpExporter())
            .WithLogging(l => l.AddOtlpExporter(), o => o.IncludeFormattedMessage = true));

        logger = sdk.GetLoggerFactory().CreateLogger(Name);
        source = new ActivitySource(Name);
        meter = new Meter(Name);
        restore = Duration("mida.restore.duration");
        compile = Duration("mida.compile.duration");
        materialize = Duration("mida.cache.materialize.duration");
        publishProject = Duration("mida.publish.duration");
        this.publishWorker = publishWorker;
        command = publish ? "publish" : options.Test is null ? "build" : "test";
        backend = options.Bucket is null ? "local" : "gcs";
        root = publish && ActivityContext.TryParse(Environment.GetEnvironmentVariable("TRACEPARENT"), null, true, out var parent)
            ? source.StartActivity("mida.publish", ActivityKind.Internal, parent)
            : StartActivity("mida." + command);
        if (publish)
        {
            root?.SetTag("mida.project", Path.GetFileName(options.Solution));
        }
        else
        {
            root?.SetTag("mida.cache.backend", backend);
            root?.SetTag("mida.cache.read_only", options.ReadOnly);
        }
    }

    public int ExitCode { private get; set; } = 1;

    public static Telemetry? Start(BuildOptions options, bool publish)
    {
        var publishWorker = publish && Environment.GetEnvironmentVariable(PublishWorkerVariable) == "1";
        if (publishWorker)
        {
            Environment.SetEnvironmentVariable(PublishWorkerVariable, null);
        }

        var value = Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT");
        if (string.IsNullOrWhiteSpace(value)
            || string.Equals(Environment.GetEnvironmentVariable("OTEL_SDK_DISABLED"), "true", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var endpoint) || endpoint.Scheme is not ("http" or "https"))
        {
            Console.Error.WriteLine("warning: OTEL_EXPORTER_OTLP_ENDPOINT must be a valid http:// or https:// URL. OpenTelemetry is off.");
            return null;
        }

        try
        {
            return new Telemetry(options, publish, publishWorker);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Console.Error.WriteLine("warning: could not start OpenTelemetry, continuing without it");
            return null;
        }
    }

    public static Activity? Current => Activity.Current is { Source.Name: Name, IsAllDataRequested: true } activity ? activity : null;

    public Activity? StartActivity(string name) => source.StartActivity(name);

    public void Failed(Activity? activity, string operation)
    {
        activity?.SetStatus(ActivityStatusCode.Error);
        OperationFailed(operation);
    }

    private Histogram<double> Duration(string name) => meter.CreateHistogram<double>(name, "s",
        advice: new() { HistogramBucketBoundaries = [0.001, 0.005, 0.01, 0.05, 0.1, 0.25, 0.5, 1, 2, 5, 10, 30, 60, 120, 300, 600, 1800] });

    private static KeyValuePair<string, object?> Result(bool success) => new("mida.result", success ? "success" : "failure");

    public void Restored(long start, bool success) => restore.Record(Stopwatch.GetElapsedTime(start).TotalSeconds, Result(success));

    public void Compiled(TimeSpan elapsed, bool success) => compile.Record(elapsed.TotalSeconds, Result(success));

    public void Materialized(long start) =>
        materialize.Record(Stopwatch.GetElapsedTime(start).TotalSeconds, new KeyValuePair<string, object?>("mida.cache.backend", backend));

    public void Published(long start, bool success)
    {
        if (!publishWorker)
        {
            publishProject.Record(Stopwatch.GetElapsedTime(start).TotalSeconds, Result(success));
        }
    }

    public void Cache(ProjectCache cache, int unkeyed)
    {
        root?.SetTag("mida.cache.hits", cache.Hits);
        root?.SetTag("mida.cache.misses", cache.Misses);
        var projects = meter.CreateCounter<long>("mida.cache.projects", "{project}");
        projects.Add(cache.Hits, new("mida.cache.backend", backend), new("mida.cache.result", "hit"));
        projects.Add(cache.Misses, new("mida.cache.backend", backend), new("mida.cache.result", "miss"));
        projects.Add(unkeyed, new("mida.cache.backend", backend), new("mida.cache.result", "unkeyed"));
        meter.CreateCounter<long>("mida.cache.key_failures", "{failure}").Add(cache.Failures);
        meter.CreateCounter<double>("mida.cache.time_saved", "s").Add(cache.TimeSaved.TotalSeconds);
        CacheSummary(cache.Hits, cache.Misses, unkeyed, cache.Failures, cache.TimeSaved.TotalSeconds);
    }

    private static string ProjectName(string project) =>
        Path.IsPathRooted(project) || project.StartsWith("../", StringComparison.Ordinal) ? Path.GetFileName(project) : project;

    public Activity? CacheActivity(string name, string project, string framework) =>
        StartActivity(name)?.SetTag("mida.project", ProjectName(project)).SetTag("mida.target_framework", framework);

    public void TestProject(Activity? activity, string project, string targetFramework, int? exitCode)
    {
        project = ProjectName(project);
        activity?.SetTag("mida.project", project);
        activity?.SetTag("mida.target_framework", targetFramework);
        if (exitCode is { } code)
        {
            var level = RecordExit(activity, code);
            TestProjectFinished(level, project, targetFramework, code);
        }
        else
        {
            activity?.SetStatus(ActivityStatusCode.Error);
        }
    }

    public void Tests(Activity? activity, int run, int failed, int cached, TimeSpan saved)
    {
        if (failed > 0)
        {
            activity?.SetStatus(ActivityStatusCode.Error);
        }

        activity?.SetTag("mida.test.run", run);
        activity?.SetTag("mida.test.cached", cached);
        activity?.SetTag("mida.test.failed", failed);
        var projects = meter.CreateCounter<long>("mida.test.projects", "{project}");
        projects.Add(run - failed, new KeyValuePair<string, object?>("mida.test.result", "passed"));
        projects.Add(failed, new KeyValuePair<string, object?>("mida.test.result", "failed"));
        projects.Add(cached, new KeyValuePair<string, object?>("mida.test.result", "cached"));
        meter.CreateCounter<double>("mida.test.time_saved", "s").Add(saved.TotalSeconds);
        TestSummary(run, failed, cached, saved.TotalSeconds);
    }

    private static LogLevel RecordExit(Activity? activity, int exitCode)
    {
        activity?.SetTag("process.exit.code", exitCode);
        if (exitCode == 0)
        {
            return LogLevel.Information;
        }

        activity?.SetStatus(ActivityStatusCode.Error);
        return LogLevel.Error;
    }

    public void Dispose()
    {
        try
        {
            if (!publishWorker)
            {
                meter.CreateHistogram<double>("mida.command.duration", "s",
                    advice: new() { HistogramBucketBoundaries = [1, 2, 5, 10, 30, 60, 120, 300, 600, 1800] }).Record(
                    Stopwatch.GetElapsedTime(start).TotalSeconds, new("mida.command", command), Result(ExitCode == 0));
            }
            var level = RecordExit(root, ExitCode);
            Finished(level, command, ExitCode);
            root?.Dispose();

            var shutdown = ShutdownAsync();
            if (!shutdown.Wait(ShutdownTimeoutMilliseconds) || !shutdown.Result)
            {
                Console.Error.WriteLine("warning: OpenTelemetry export timed out or failed");
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Console.Error.WriteLine("warning: could not finish OpenTelemetry export");
        }
    }

    private async Task<bool> ShutdownAsync()
    {
        try
        {
            using (meter)
            using (source)
            using (sdk)
            {
                var results = await Task.WhenAll(
                    Task.Run(() => sdk.TracerProvider.Shutdown(ShutdownTimeoutMilliseconds)),
                    Task.Run(() => sdk.MeterProvider.Shutdown(ShutdownTimeoutMilliseconds)),
                    Task.Run(() => sdk.LoggerProvider.Shutdown(ShutdownTimeoutMilliseconds)));
                return results.All(ok => ok);
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Hits} hits, {Misses} misses, {Unkeyed} unkeyed, {Failures} key failures, {SecondsSaved} s of project build time saved")]
    private partial void CacheSummary(int hits, int misses, int unkeyed, int failures, double secondsSaved);

    [LoggerMessage(Message = "Test project {Project} ({TargetFramework}) finished with exit code {ExitCode}")]
    private partial void TestProjectFinished(LogLevel level, string project, string targetFramework, int exitCode);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Run} test projects run, {Failed} failed, {Cached} passed before, {SecondsSaved} s of test time saved")]
    private partial void TestSummary(int run, int failed, int cached, double secondsSaved);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cache operation failed during {Operation}")]
    public partial void CacheWarning(string operation);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed during {Operation}")]
    private partial void OperationFailed(string operation);

    [LoggerMessage(Message = "mida {Command} finished with exit code {ExitCode}")]
    private partial void Finished(LogLevel level, string command, int exitCode);
}
