using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Svg.Skia;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Sufni.Bridge.Models;
using Sufni.Bridge.Models.Telemetry;
using Sufni.Bridge.Services;
using Sufni.Bridge.ViewModels.SessionPages;
using static Sufni.Bridge.Extensions.SvgHelpers;

namespace Sufni.Bridge.ViewModels.Items;

internal static class SessionCacheLoader
{
    private static readonly PlotSlot[] SpringSlots =
    [
        SessionPlotCatalog.ByLabel("travelCompHist"),
        SessionPlotCatalog.ByLabel("frontRearScatter"),
        SessionPlotCatalog.ByLabel("frontTravelHist"),
        SessionPlotCatalog.ByLabel("rearTravelHist"),
        SessionPlotCatalog.ByLabel("frontTravelTimeCropped"),
        SessionPlotCatalog.ByLabel("rearTravelTimeCropped"),
    ];

    private static readonly PlotSlot[] DamperSlots =
    [
        SessionPlotCatalog.ByLabel("frontVelHist"),
        SessionPlotCatalog.ByLabel("frontLsVelHist"),
        SessionPlotCatalog.ByLabel("rearVelHist"),
        SessionPlotCatalog.ByLabel("rearDamperVelHist"),
        SessionPlotCatalog.ByLabel("rearLsVelHist"),
        SessionPlotCatalog.ByLabel("velDistComp"),
        SessionPlotCatalog.ByLabel("frontVelTimeCropped"),
        SessionPlotCatalog.ByLabel("rearVelTimeCropped"),
    ];

    private static readonly PlotSlot[] BalanceSlots =
    [
        SessionPlotCatalog.ByLabel("combinedBalance"),
        SessionPlotCatalog.ByLabel("compressionBalance"),
        SessionPlotCatalog.ByLabel("reboundBalance"),
        SessionPlotCatalog.ByLabel("travelFft"),
        SessionPlotCatalog.ByLabel("travelFftHigh"),
        SessionPlotCatalog.ByLabel("velFft"),
        SessionPlotCatalog.ByLabel("pitchBalance"),
        SessionPlotCatalog.ByLabel("pitchCoherence"),
        SessionPlotCatalog.ByLabel("goutScatter"),
        SessionPlotCatalog.ByLabel("cumulativeTravel"),
    ];

    private static readonly PlotSlot[] MiscSlots =
    [
        SessionPlotCatalog.ByLabel("frontAccel"),
        SessionPlotCatalog.ByLabel("rearAccel"),
        SessionPlotCatalog.ByLabel("posVelComp"),
        SessionPlotCatalog.ByLabel("frontPosVel"),
        SessionPlotCatalog.ByLabel("rearPosVel"),
    ];

    private static readonly PlotSlot[] CropSlots =
    [
        SessionPlotCatalog.ByLabel("tth"),
    ];

    internal static async Task<(bool found, bool complete)> LoadAsync(
        SessionViewModel viewModel,
        SessionCacheMeta? meta,
        Func<SessionCacheMeta?, Task<bool>> isCacheMetaCurrentAsync,
        Func<Task<Discipline?>> getSessionDisciplineAsync,
        Func<Discipline?, Task<Dictionary<string, (double? min, double? max)>?>> getBalanceOverridesAsync,
        Action<Task> setBackgroundSvgParse,
        CancellationToken backgroundToken)
    {
        var id = viewModel.Id;
        var damperPage = viewModel.DamperPage;
        var balancePage = viewModel.BalancePage;
        var summaryPage = viewModel.SummaryPage;
        var pages = viewModel.Pages;

        var databaseService = App.Current?.Services?.GetService<IDatabaseService>();
        Debug.Assert(databaseService != null, nameof(databaseService) + " != null");

        Debug.WriteLine($"Session {id}: LoadCache - cache found={meta is not null}");
        if (!await isCacheMetaCurrentAsync(meta))
        {
            return (false, false);
        }

        SessionCache? cache;
        using (PerfLog.Measure("load/cacheRow"))
        {
            cache = await databaseService.GetSessionCacheAsync(id);
        }
        // Row vanished between the meta probe and the wide fetch (e.g. invalidated by a
        // concurrent setup reassignment) — treat as stale.
        if (cache is null)
        {
            return (false, false);
        }

        // Check completeness on the compressed BLOB columns without decompressing any SVG.
        var isCombined = (await databaseService.GetCombinedSourcesAsync(id)).Count > 0;
        var hasFrontOrRearTravel = cache.FrontTravelHistogramStored is not null || cache.RearTravelHistogramStored is not null;
        var hasTravelComp = cache.TravelComparisonHistogramStored is not null;
        var hasFrontRearScatter = cache.FrontRearTravelScatterStored is not null;
        var hasVdc = cache.VelocityDistributionComparisonStored is not null;
        var hasPvc = isCombined || cache.PositionVelocityComparisonStored is not null;
        var isComplete = (!hasFrontOrRearTravel || hasVdc)
            && (!hasTravelComp || hasFrontRearScatter)
            && hasPvc;

        if (!isComplete)
        {
            return (true, false);
        }

        // 1. Summary, damper zone percentages, and balance metrics: pure JSON / scalars,
        //    no SVG parsing — populate immediately so Summary is interactive right away.
        if (cache.SummaryJson is not null)
        {
            try
            {
                var summary = JsonSerializer.Deserialize<SessionSummaryBuilder.CachedSummaryData>(cache.SummaryJson);
                if (summary is not null)
                {
                    summaryPage.RunDataRows = new ObservableCollection<SummaryValueRow>(
                        summary.RunDataRows.Select(r => new SummaryValueRow(r[0], r[1])));
                    summaryPage.ForkShockRows = new ObservableCollection<SummaryComparisonRow>(
                        summary.ForkShockRows.Select(r => new SummaryComparisonRow(r[0], r[1], r[2])));
                    summaryPage.WheelRows = new ObservableCollection<SummaryComparisonRow>(
                        summary.WheelRows.Select(r => new SummaryComparisonRow(r[0], r[1], r[2])));
                    summaryPage.Airtime = summary.Airtime;
                    summaryPage.DataQuality = summary.DataQuality;
                }
            }
            catch
            {
                // Ignore corrupt summary cache - will be rebuilt from DB
            }
        }

        damperPage.FrontHscPercentage = cache.FrontHscPercentage;
        damperPage.RearHscPercentage  = cache.RearHscPercentage;
        damperPage.FrontLscPercentage = cache.FrontLscPercentage;
        damperPage.RearLscPercentage  = cache.RearLscPercentage;
        damperPage.FrontLsrPercentage = cache.FrontLsrPercentage;
        damperPage.RearLsrPercentage  = cache.RearLsrPercentage;
        damperPage.FrontHsrPercentage = cache.FrontHsrPercentage;
        damperPage.RearHsrPercentage  = cache.RearHsrPercentage;

        var hasBalance = cache.CompressionBalanceStored is not null;
        if (hasBalance)
        {
            if (cache.BalanceMetricsJson is not null)
            {
                var sessionDiscipline = await getSessionDisciplineAsync();
                var balanceOverrides = await getBalanceOverridesAsync(sessionDiscipline);
                try
                {
                    var m = JsonSerializer.Deserialize<BalanceMetrics>(cache.BalanceMetricsJson);
                    if (m is not null)
                        balancePage.Metrics.Apply(m, sessionDiscipline, balanceOverrides);
                }
                catch
                {
                    // Corrupt metrics cache; plots still display
                }
            }
        }
        else
        {
            pages.Remove(balancePage);
        }

        // 2. Prioritized background SVG loading: parse and post tab-by-tab in natural swipe order
        //    (Spring → Damper → Balance → Misc → Crop), capped to 3 concurrent parses so we keep
        //    the UI responsive and peak RAM low. If the user jumps straight to a later tab (or
        //    opens Crop), that wave is automatically promoted to run next.
        var pendingWaves = new List<(string Name, Func<bool> IsActive, PlotSlot[] Slots)>
        {
            ("spring", () => viewModel.SpringPage.Selected, SpringSlots),
            ("damper", () => viewModel.DamperPage.Selected, DamperSlots),
        };
        if (hasBalance)
            pendingWaves.Add(("balance", () => viewModel.BalancePage.Selected, BalanceSlots));
        pendingWaves.Add(("misc", () => viewModel.MiscPage.Selected, MiscSlots));
        pendingWaves.Add(("crop", () => viewModel.IsCropVisible, CropSlots));

        setBackgroundSvgParse(Task.Run(async () =>
        {
            var swBg = Stopwatch.StartNew();
            try
            {
                var parallelOptions = new ParallelOptions
                {
                    MaxDegreeOfParallelism = 3,
                    CancellationToken = backgroundToken
                };

                while (pendingWaves.Count > 0 && !backgroundToken.IsCancellationRequested)
                {
                    var nextIndex = pendingWaves.FindIndex(w => w.IsActive());
                    if (nextIndex < 0) nextIndex = 0;
                    var wave = pendingWaves[nextIndex];
                    pendingWaves.RemoveAt(nextIndex);

                    var swWave = Stopwatch.StartNew();
                    var parsed = new (PlotSlot Slot, SvgSource? Source)[wave.Slots.Length];
                    await Parallel.ForEachAsync(
                        Enumerable.Range(0, wave.Slots.Length),
                        parallelOptions,
                        (idx, _) =>
                        {
                            var slot = wave.Slots[idx];
                            parsed[idx] = (slot, SvgToSource(slot.ReadSvg(cache)));
                            return ValueTask.CompletedTask;
                        });

                    if (backgroundToken.IsCancellationRequested)
                        return;

                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (backgroundToken.IsCancellationRequested)
                            return;
                        foreach (var (slot, source) in parsed)
                            slot.Assign(viewModel, SourceToImage(source));
                    });

                    PerfLog.Log($"load/svg/{wave.Name}", swWave.Elapsed.TotalMilliseconds);
                }

                PerfLog.Log("load/bgSvgTotal", swBg.Elapsed.TotalMilliseconds);
            }
            catch (OperationCanceledException)
            {
                // Superseded by a cache rebuild (crop / setup / balance target edit)
            }
        }, backgroundToken));

        return (true, true);
    }
}
