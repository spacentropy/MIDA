using Microsoft.Build.Execution;
using Microsoft.Build.Framework;
using Microsoft.Build.ProjectCache;

namespace Mida;

/// <summary>
/// What MSBuild asks of the cache while it builds. Hits the walk served are answered from memory, and the projects it
/// left, which wait on something being built, are decided here once MSBuild reaches them.
/// </summary>
internal sealed class MidaCachePlugin(ProjectCache cache, PathTokens tokens, MSBuildTimings? timings) : ProjectCachePluginBase
{
    private readonly TargetResults targetResults = new(tokens.RepoRoot);

    public override Task BeginBuildAsync(CacheContext context, PluginLoggerBase logger, CancellationToken cancellationToken) => Task.CompletedTask;

    public override Task EndBuildAsync(PluginLoggerBase logger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(logger);
        return cache.FlushAsync(logger.LogWarning);
    }

    public override async Task<CacheResult> GetCacheResultAsync(BuildRequestData buildRequest, PluginLoggerBase logger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(buildRequest);
        ArgumentNullException.ThrowIfNull(logger);
        void Warn(string message) => cache.Warn(message, logger.LogWarning);

        var path = buildRequest.ProjectFullPath;
        if (!cache.TryGetProject(path, TargetFramework(buildRequest.GlobalProperties.Select(p => KeyValuePair.Create(p.Name, p.EvaluatedValue))), out var project))
        {
            return CacheResult.IndicateNonCacheHit(CacheResultType.CacheNotApplicable);
        }

        await cache.WaitForSaveAsync(project, cancellationToken);

        CacheResult Replay(Store.Manifest manifest)
        {
            var start = timings is null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
            var result = CacheResult.IndicateCacheHit(targetResults.Replay(manifest.Targets, project));
            timings?.Replayed(start);
            return result;
        }

        var replay = cache.TryGetServed(project, out var served);
        if (replay)
        {
            try
            {
                return Replay(served);
            }
            catch (Exception e) when (ProjectCache.IsCacheFailure(e, cancellationToken))
            {
                Warn($"Cache entry for {path} not used: {e.Message}");
                cache.Revoke(project, Warn);
            }
        }

        // The walk keyed with the solution's target list. A narrowed graph can ask for fewer targets, which is another
        // key, so the walk's miss says nothing of it: without this, mida test --include rebuilt such a node every run.
        var missed = replay || (cache.IsAbsent(project) && project.Targets.ToHashSet(StringComparer.Ordinal).SetEquals(buildRequest.TargetNames));
        if (!missed || !cache.HasKey(project))
        {
            var properties = buildRequest.GlobalProperties.Where(p => KeyComputer.IsKeyed(p.Name))
                .Select(p => KeyValuePair.Create(p.Name, KeyComputer.PropertyValue(p.Name, p.EvaluatedValue, tokens)));
            if (cache.ComputeKey(project, buildRequest.TargetNames, properties, Warn) is not { } key)
            {
                return CacheResult.IndicateNonCacheHit(CacheResultType.CacheNotApplicable);
            }

            try
            {
                if (!missed && await cache.TryRestoreAsync(project, key, cancellationToken) is { } manifest)
                {
                    var result = Replay(manifest);
                    cache.Hit(project, manifest);
                    return result;
                }
            }
            catch (Exception e) when (ProjectCache.IsCacheFailure(e, cancellationToken))
            {
                Warn($"Cache entry for {path} not used: {e.Message}");
            }
        }

        await cache.MissAsync(project, Warn, cancellationToken);
        return CacheResult.IndicateNonCacheHit(CacheResultType.CacheMiss);
    }

    public override Task HandleProjectFinishedAsync(FileAccessContext fileAccessContext, BuildResult buildResult, PluginLoggerBase logger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(buildResult);
        ArgumentNullException.ThrowIfNull(logger);
        return cache.StoreAsync(
            fileAccessContext.ProjectFullPath,
            TargetFramework(fileAccessContext.GlobalProperties),
            buildResult.OverallResult == BuildResultCode.Success,
            project => targetResults.Capture(buildResult, fileAccessContext.Targets, project),
            message => cache.Warn(message, logger.LogWarning),
            cancellationToken);
    }

    private static string TargetFramework(IEnumerable<KeyValuePair<string, string>> globalProperties) =>
        globalProperties.FirstOrDefault(p => p.Key.Equals("TargetFramework", StringComparison.OrdinalIgnoreCase)).Value ?? string.Empty;
}
