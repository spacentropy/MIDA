using System.Net;
using System.Net.Sockets;
using System.Text;
using static Mida.Tests.TestRepo;

namespace Mida.Tests;

public sealed class TelemetryTests : IDisposable
{
    private readonly string temp = Temp();

    public void Dispose() => Directory.Delete(temp, recursive: true);

    [Test]
    public async Task ExportsAllSignalsOnAMissAndOnAHitWithoutMSBuild()
    {
        var first = await RunAsync("first", "build", timings: "");
        await Assert.That(first.Logs).Contains("0 hits, 1 misses");
        await Assert.That(first.Metrics).Contains("mida.cache.projects");
        await Assert.That(first.Metrics).Contains("mida.command.duration");
        await Assert.That(first.Metrics).Contains("mida.restore.duration");
        await Assert.That(first.Metrics).Contains("mida.compile.duration");
        await Assert.That(first.Metrics).DoesNotContain("mida.cache.materialize.duration");
        await Assert.That(first.Metrics).DoesNotContain("Tests.csproj");
        await Assert.That(first.Traces).Contains("mida.restore");
        await Assert.That(first.Output).DoesNotContain("mida-timing:");
        await Assert.That(first.Traces).Contains("mida.msbuild.project");
        await Assert.That(first.Traces).Contains("Tests/Tests.csproj");
        await Assert.That(first.Traces).Contains("mida.msbuild.target");
        await Assert.That(first.Traces).Contains("mida.target");
        await Assert.That(first.Traces).Contains("CoreCompile");
        await Assert.That(first.Traces).Contains("mida.cache.misses");
        await Assert.That(first.Traces).DoesNotContain("nodes.proj");

        var hit = await RunAsync("clone", "build");
        await Assert.That(hit.Output).Contains("MSBuild was not loaded");
        await Assert.That(hit.Logs).Contains("1 hits, 0 misses");
        await Assert.That(hit.Metrics).Contains("mida.cache.time_saved");
        await Assert.That(hit.Metrics).Contains("mida.cache.materialize.duration");
        await Assert.That(hit.Metrics).DoesNotContain("mida.restore.duration");
        await Assert.That(hit.Metrics).DoesNotContain("mida.compile.duration");
        await Assert.That(hit.Traces).Contains("mida.build");
        await Assert.That(hit.Traces).Contains("mida.cache.walk");
        await Assert.That(hit.Traces).Contains("mida.cache.lookup");
        await Assert.That(hit.Traces).Contains("mida.cache.hits");
        await Assert.That(hit.Traces).DoesNotContain("mida.msbuild");

        var existing = await RunAsync("clone", "build");
        await Assert.That(existing.Metrics).Contains("mida.cache.materialize.duration");
        await Assert.That(existing.Metrics).DoesNotContain("mida.compile.duration");
    }

    [Test]
    [Arguments(true, false)]
    [Arguments(false, false)]
    [Arguments(true, true)]
    public async Task IsolatedPublishWorkersShareOneCommandDuration(bool sample, bool failOne)
    {
        var root = Path.Combine(temp, "publish");
        Write(root, "global.json", GlobalJson);
        Write(root, "Repo.slnx", """<Solution><Project Path="Web/Web.csproj" /><Project Path="Api/Api.csproj" /></Solution>""");
        foreach (var app in new[] { "Web", "Api" })
        {
            Write(root, $"{app}/global.json", GlobalJson);
            Write(root, $"{app}/{app}.csproj", """
                <Project Sdk="Microsoft.NET.Sdk.Web">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                </Project>
                """);
            Write(root, $"{app}/Program.cs", "System.Console.WriteLine(1);");
        }
        Dotnet(root, null, "build", "Repo.slnx", "-c", "Release");

        if (failOne)
        {
            Write(root, "Api/Directory.Build.targets", """
                <Project>
                  <Target Name="FailPublish" BeforeTargets="Publish">
                    <Error Text="private-failure" />
                  </Target>
                </Project>
                """);
        }

        var result = await CaptureAsync(root, ["publish", "Repo.slnx", "-c", "Release", "--jobs", "2"],
            exitCode: failOne ? 1 : 0, sample: sample);
        await Assert.That(result.Metrics.Split("mida.command.duration").Length - 1).IsEqualTo(1);
        await Assert.That(result.Metrics.Split("mida.publish.duration").Length - 1).IsEqualTo(1);
        await Assert.That(result.Metrics).DoesNotContain(".csproj");
        await Assert.That(result.Metrics).Contains("success");
        if (failOne)
        {
            await Assert.That(result.Metrics.Split("failure").Length - 1).IsEqualTo(2);
        }
        if (!sample)
        {
            await Assert.That(result.Traces).IsEmpty();
            return;
        }
        await Assert.That(result.Traces).Contains("mida.publish");
        await Assert.That(result.Traces).Contains("Repo.slnx");
        await Assert.That(result.Traces).Contains("Web.csproj");
        await Assert.That(result.Traces).Contains("Api.csproj");
        await Assert.That(result.Traces).Contains("mida.msbuild.target");
        await Assert.That(result.Traces).DoesNotContain("mida.build");
        await Assert.That(result.Traces).DoesNotContain("mida.cache.backend");
    }

    [Test]
    public async Task FailedTargetsAreTracedWithoutTheirErrorMessage()
    {
        Write(temp, "broken/Directory.Build.targets", """
            <Project>
              <Target Name="CheckInputs" BeforeTargets="CoreCompile">
                <Error Text="private-failure" />
              </Target>
            </Project>
            """);
        var result = await RunAsync("broken", "build", exitCode: 1);
        await Assert.That(result.Output).Contains("private-failure");
        await Assert.That(result.Traces).Contains("CheckInputs");
    }

    [Test]
    public async Task ExportsProjectCacheWarningsWithoutTheFilePath()
    {
        Write(temp, "warning/Directory.Build.targets", """
            <Project>
              <Target Name="WriteExtraFile" AfterTargets="Build">
                <WriteLinesToFile File="$(BaseIntermediateOutputPath)private-file.txt" Lines="extra" Overwrite="true" />
              </Target>
            </Project>
            """);
        var result = await RunAsync("warning", "build");
        await Assert.That(result.Output).Contains("not stored: its build wrote");
        await Assert.That(result.Logs).Contains("Cache operation failed during project outputs");
    }

    [Test]
    public async Task DistinguishesPassedCachedAndFailedTestsWithoutExportingTheirOutput()
    {
        var first = await RunAsync("pass", "test");
        await Assert.That(first.Logs).Contains(TestSummary(1, 0, 0));
        await Assert.That(first.Logs).Contains("Tests/Tests.csproj (net10.0) finished with exit code 0");
        await Assert.That(first.Metrics).Contains("mida.test.projects");
        await Assert.That(first.Traces).Contains("mida.test.project");
        await Assert.That(first.Traces).Contains("Tests/Tests.csproj");
        await Assert.That(first.Traces).Contains("mida.target_framework");

        var hit = await RunAsync("cached", "test");
        await Assert.That(hit.Logs).Contains(TestSummary(0, 0, 1));
        await Assert.That(hit.Traces).Contains("mida.test.select");
        await Assert.That(hit.Traces).DoesNotContain("mida.test.project");

        var failed = await RunAsync("fail", "test", exitCode: 17, arguments: ["--", "private-argument"]);
        await Assert.That(failed.Output).Contains("private-output");
        await Assert.That(failed.Logs).Contains(TestSummary(1, 1, 0));
        await Assert.That(failed.Logs).Contains("mida test finished with exit code 17");
        await Assert.That(failed.Metrics).Contains("failure");
    }

    [Test]
    public async Task NoBuildFinishesSelectionBeforeRunningTests()
    {
        await RunAsync("existing", "build");
        var result = await RunAsync("existing", "test", exitCode: 17, arguments: ["--no-build", "--", "private-argument"]);
        await Assert.That(result.Traces).Contains("mida.test.pending");
        await Assert.That(result.Traces).Contains("mida.test.select");
        await Assert.That(result.Traces).Contains("mida.test.project");
        await Assert.That(result.Traces).Contains("mida.test.run");
        await Assert.That(result.Traces.IndexOf("mida.test.select", StringComparison.Ordinal))
            .IsLessThan(result.Traces.IndexOf("mida.test.project", StringComparison.Ordinal));
        await Assert.That(result.Traces).DoesNotContain("mida.restore");
        await Assert.That(result.Metrics).DoesNotContain("mida.restore.duration");
        await Assert.That(result.Metrics).DoesNotContain("mida.compile.duration");
        await Assert.That(result.Metrics).DoesNotContain("mida.cache.materialize.duration");
        await Assert.That(result.Traces).DoesNotContain("mida.cache.walk");
        await Assert.That(result.Logs).Contains("mida test finished with exit code 17");
    }

    [Test]
    public async Task InvalidEndpointWarnsAndLeavesTheBuildAlone()
    {
        var result = await RunAsync("invalid", "build", endpoint: "collector:4317");
        await Assert.That(result.Output).Contains("warning: OTEL_EXPORTER_OTLP_ENDPOINT must be a valid http:// or https:// URL");
        await Assert.That(result.Output).DoesNotContain("collector:4317");
    }

    [Test]
    public async Task BlankEndpointDisablesTelemetrySilently()
    {
        var result = await RunAsync("blank", "build", endpoint: "   ");
        await Assert.That(result.Output).DoesNotContain("OTEL_EXPORTER_OTLP_ENDPOINT");
        await Assert.That(result.Traces).IsEmpty();
    }

    [Test]
    public async Task RejectedExportsDoNotFailTheBuild()
    {
        var result = await RunAsync("rejected", "build", response: HttpStatusCode.BadRequest);
        await Assert.That(result.Output).Contains("0 hits, 1 misses");
        await Assert.That(result.Logs).Contains("mida build finished with exit code 0");
    }

    [Test]
    public async Task StalledTracesPreserveTheTestExitCodeAndAllowLogsAndMetrics()
    {
        var stalled = await RunAsync("stalled", "test", exitCode: 17, arguments: ["--", "private-argument"], stallTraces: true);
        await Assert.That(stalled.Output).Contains("OpenTelemetry export timed out");
        await Assert.That(stalled.Logs).Contains("mida test finished with exit code 17");
        await Assert.That(stalled.Metrics).Contains("mida.command.duration");
    }

    private async Task<(string Output, string Logs, string Metrics, string Traces)> RunAsync(
        string name, string command, int exitCode = 0, string[]? arguments = null,
        HttpStatusCode response = HttpStatusCode.OK, string? endpoint = null, bool stallTraces = false, string timings = "1")
    {
        var root = Path.Combine(temp, name);
        Write(root, "global.json", GlobalJson);
        Write(root, "Repo.slnx", """<Solution><Project Path="Tests/Tests.csproj" /></Solution>""");
        Write(root, "Tests/Tests.csproj", Project(string.Empty, "<OutputType>Exe</OutputType><IsTestingPlatformApplication>true</IsTestingPlatformApplication>"));
        Write(root, "Tests/Program.cs", """
            System.Console.WriteLine("private-output");
            return args.Length == 0 ? 0 : 17;
            """);

        return await CaptureAsync(root, [command, "--cache", Path.Combine(temp, "cache"), "-p:Probe=private-property", .. arguments ?? []],
            exitCode, response, endpoint, stallTraces, timings);
    }

    private static async Task<(string Output, string Logs, string Metrics, string Traces)> CaptureAsync(
        string root, string[] arguments, int exitCode = 0, HttpStatusCode response = HttpStatusCode.OK,
        string? endpoint = null, bool stallTraces = false, string timings = "", bool sample = true)
    {
        using var listener = new HttpListener();
        string url;
        using (var socket = new TcpListener(IPAddress.Loopback, 0))
        {
            socket.Start();
            url = FormattableString.Invariant($"http://127.0.0.1:{((IPEndPoint)socket.LocalEndpoint).Port}/");
        }

        listener.Prefixes.Add(url);
        listener.Start();
        var env = new Dictionary<string, string>
        {
            ["MIDA_TIMINGS"] = timings,
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
            ["OTEL_SERVICE_NAME"] = "mida-fixture",
            ["OTEL_TRACES_SAMPLER"] = sample ? "always_on" : "always_off",
            ["OTEL_METRIC_EXPORT_INTERVAL"] = "600000",
            ["TRACEPARENT"] = "00-0123456789abcdef0123456789abcdef-0123456789abcdef-01",
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = endpoint ?? url,
            ["OTEL_EXPORTER_OTLP_TIMEOUT"] = "30000",
            ["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf",
        };

        var token = TestContext.Current!.Execution.CancellationToken;
        var run = Task.Run(() => Start("dotnet", root, null, env,
            [Path.Combine(AppContext.BaseDirectory, "Mida.dll"), .. arguments]), token);
        var payloads = new Dictionary<string, string>(StringComparer.Ordinal);
        while (!run.IsCompleted)
        {
            var request = listener.GetContextAsync();
            if (await Task.WhenAny(request, run) == run)
            {
                _ = request.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                break;
            }

            var context = await request;
            var path = context.Request.Url!.AbsolutePath;
            if (stallTraces && path == "/v1/traces")
            {
                continue;
            }

            using var reply = context.Response;
            using var body = new MemoryStream();
            await context.Request.InputStream.CopyToAsync(body, token);
            reply.StatusCode = (int)response;
            reply.ContentType = "application/x-protobuf";
            reply.ContentLength64 = 0;
            // OTLP protobuf stores names and formatted messages as UTF-8 strings.
            payloads[path] = payloads.GetValueOrDefault(path) + Encoding.UTF8.GetString(body.ToArray());
        }

        var result = await run;
        await Assert.That(result.ExitCode).IsEqualTo(exitCode).Because(result.Output);
        foreach (var payload in payloads.Values)
        {
            await Assert.That(payload).Contains("mida-fixture");
            await Assert.That(payload).DoesNotContain("private-");
            await Assert.That(payload).DoesNotContain(root);
        }

        return (result.Output, payloads.GetValueOrDefault("/v1/logs", ""), payloads.GetValueOrDefault("/v1/metrics", ""), payloads.GetValueOrDefault("/v1/traces", ""));
    }
}
