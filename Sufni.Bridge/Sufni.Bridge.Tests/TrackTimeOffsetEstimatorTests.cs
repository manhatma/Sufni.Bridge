using Sufni.Bridge.Models;

namespace Sufni.Bridge.Tests;

public class TrackTimeOffsetEstimatorTests
{
    private const long BaseMs = 1_700_000_000_000;
    private const long KnownOffsetMs = 30_000;
    private const int DurationSeconds = 500;
    private const int DescentDurationSeconds = 20;
    private const double DropMeters = 50.0;

    // GPX descent starts. SST sessions start KnownOffsetMs earlier (GPX clock ahead).
    private static readonly int[] DescentStartSeconds = [120, 240, 360];

    [Fact]
    public void Estimate_RecoversKnownPositiveOffset()
    {
        var points = BuildPoints(flat: false);
        var intervals = SessionsForDescents(DescentStartSeconds);

        var estimated = TrackTimeOffsetEstimator.Estimate(points, intervals);

        Assert.Equal(KnownOffsetMs, estimated);
    }

    [Fact]
    public void Estimate_TooFewSessions_ReturnsNull()
    {
        var points = BuildPoints(flat: false);
        var intervals = SessionsForDescents(DescentStartSeconds.Take(2).ToArray());

        var estimated = TrackTimeOffsetEstimator.Estimate(points, intervals);

        Assert.Null(estimated);
    }

    [Fact]
    public void Estimate_FlatTrack_ReturnsNull()
    {
        var points = BuildPoints(flat: true);
        var intervals = SessionsForDescents(DescentStartSeconds);

        var estimated = TrackTimeOffsetEstimator.Estimate(points, intervals);

        Assert.Null(estimated);
    }

    [Fact]
    public void Estimate_DuplicateIntervals_DoNotBypassMinimumSessionCount()
    {
        // Two distinct runs each passed twice (as when both leaf sessions and a combined session
        // containing them are attached to the same track) must not count as 4 runs.
        var points = BuildPoints(flat: false);
        var twoRuns = SessionsForDescents(DescentStartSeconds.Take(2).ToArray());
        var duplicated = new[] { twoRuns[0], twoRuns[1], twoRuns[0], twoRuns[1] };

        var estimated = TrackTimeOffsetEstimator.Estimate(points, duplicated);

        Assert.Null(estimated);
    }

    [Fact]
    public void Estimate_WildlyDisagreeingCandidates_ReturnsNull()
    {
        // Three well-separated descents (> 2 * SearchRangeMs apart so each session only sees its
        // own descent) whose best lags are completely incompatible (-90 s, 0 s, +90 s).
        const int totalSec = 1300;
        var timeMs = new long[totalSec + 1];
        var lat = new double[totalSec + 1];
        var lon = new double[totalSec + 1];
        var ele = new double[totalSec + 1];
        for (var i = 0; i <= totalSec; i++)
        {
            timeMs[i] = BaseMs + i * 1000L;
            lat[i] = 47.0;
            lon[i] = 11.0;
            ele[i] = 500.0;
        }

        int[] starts = [200, 600, 1000];
        foreach (var s in starts)
        {
            for (var i = 0; i <= DescentDurationSeconds; i++)
                ele[s + i] = 500.0 - 60.0 * (i / (double)DescentDurationSeconds);
            for (var i = 1; i <= 60; i++)
                ele[s + DescentDurationSeconds + i] = 440.0 + 60.0 * (i / 60.0);
        }

        var points = new TrackPoints { TimeMs = timeMs, Lat = lat, Lon = lon, Ele = ele };
        long[] incompatibleOffsets = [-90_000, 0, 90_000];
        var intervals = new WallClockSlice[3];
        for (var i = 0; i < 3; i++)
        {
            var sstStartMs = BaseMs + starts[i] * 1000L - incompatibleOffsets[i];
            intervals[i] = new WallClockSlice(sstStartMs, DescentDurationSeconds * 1000L, 0);
        }

        var estimated = TrackTimeOffsetEstimator.Estimate(points, intervals);

        Assert.Null(estimated);
    }

    // A realistic day profile: climb to the top, descend, climb again. The three descents drop by
    // different amounts, so the best lag per session is unique — repeated identical descents would
    // score the same at several lags and say nothing about the real offset.
    private static readonly double[] DropsMeters = [60.0, 45.0, 70.0];

    private static TrackPoints BuildPoints(bool flat)
    {
        var n = DurationSeconds + 1;
        var timeMs = new long[n];
        var lat = new double[n];
        var lon = new double[n];
        var ele = new double[n];
        for (var i = 0; i < n; i++)
        {
            timeMs[i] = BaseMs + i * 1000L;
            lat[i] = 47.0;
            lon[i] = 11.0;
            ele[i] = 400.0;
        }

        if (!flat)
        {
            for (var d = 0; d < DescentStartSeconds.Length; d++)
            {
                var startSec = DescentStartSeconds[d];
                var drop = DropsMeters[d];
                for (var i = 0; i <= DescentDurationSeconds; i++)
                {
                    var idx = startSec + i;
                    if (idx < 0 || idx >= n) continue;
                    ele[idx] = 400.0 - drop * (i / (double)DescentDurationSeconds);
                }

                // Climb back to the plateau over the following minute (uplift), so the profile
                // never jumps and the descent windows stay the only high-scoring alignments.
                var bottom = 400.0 - drop;
                const int climbSeconds = 60;
                for (var i = 1; i <= climbSeconds; i++)
                {
                    var idx = startSec + DescentDurationSeconds + i;
                    if (idx < 0 || idx >= n) continue;
                    ele[idx] = bottom + drop * (i / (double)climbSeconds);
                }
            }
        }

        return new TrackPoints
        {
            TimeMs = timeMs,
            Lat = lat,
            Lon = lon,
            Ele = ele
        };
    }

    private static WallClockSlice[] SessionsForDescents(IReadOnlyList<int> gpxDescentStartSeconds)
    {
        var slices = new WallClockSlice[gpxDescentStartSeconds.Count];
        for (var i = 0; i < gpxDescentStartSeconds.Count; i++)
        {
            // gpxTimeMs = sstWallClockMs + TimeOffsetMs, so SST start = GPX descent - offset.
            var sstStartMs = BaseMs + gpxDescentStartSeconds[i] * 1000L - KnownOffsetMs;
            slices[i] = new WallClockSlice(sstStartMs, DescentDurationSeconds * 1000L, 0);
        }

        return slices;
    }
}
