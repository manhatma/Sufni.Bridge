using System;
using System.Globalization;
using System.Linq;
using System.Text;
using ScottPlot;
using Sufni.Bridge.Models;
using Sufni.Bridge.Models.Telemetry;
using Sufni.Bridge.Plots;
using Sufni.Bridge.ViewModels.Items;
using Sufni.Bridge.ViewModels.SessionPages;
using Xunit;

namespace Sufni.Bridge.Tests;

public class AuditFixTests
{
    private static Linkage CreateLinearLinkage(
        double maxFrontStroke = 170.0,
        double headAngle = 64.0,
        double maxRearStroke = 65.0,
        double leverage = 2.5,
        double wheelbase = 1260.0)
    {
        var csv = new StringBuilder();
        var maxWheel = maxRearStroke * leverage;
        for (var w = 0.0; w <= maxWheel + 0.01; w += 10.0)
            csv.AppendLine(string.Create(CultureInfo.InvariantCulture, $"{w:F2},{leverage:F2}"));
        return new Linkage(Guid.NewGuid(), "TestBike", headAngle, maxFrontStroke, maxRearStroke, wheelbase, csv.ToString());
    }

    [Fact]
    public void VelocityShapeBeta_90kSamples_IncludesTailRatherThanTruncatingAt50k()
    {
        // Previously stride = n / 50_000 = 1 for n = 90_000, so the buffer filled on the first
        // 50,000 samples and silently discarded the remaining 40,000 samples (44% of the ride).
        const int prefixLen = 50_000;
        const int tailLen = 40_000;
        const int totalLen = prefixLen + tailLen;
        var rng = new Random(12345);

        double NextGaussian()
        {
            var u1 = 1.0 - rng.NextDouble();
            var u2 = 1.0 - rng.NextDouble();
            return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
        }

        double NextHeavyTail()
        {
            // Sub-exponential / spiky distribution (beta < 1)
            var u = Math.Max(1e-6, rng.NextDouble());
            var s = rng.Next(2) == 0 ? 1.0 : -1.0;
            return s * Math.Pow(-Math.Log(u), 2.0) * 120.0;
        }

        var fullVel = new double[totalLen];
        var fullTravel = new double[totalLen];
        for (var i = 0; i < prefixLen; i++)
        {
            fullVel[i] = NextHeavyTail();
            fullTravel[i] = 40.0;
        }
        for (var i = prefixLen; i < totalLen; i++)
        {
            // Uniform-ish / high-beta plateau on the second half
            fullVel[i] = (rng.NextDouble() * 2.0 - 1.0) * 500.0;
            fullTravel[i] = 40.0;
        }

        TelemetryData MakeData(double[] vel, double[] trv)
        {
            var stroke = new Stroke(0, vel.Length - 1, vel.Length / 860.0, trv, vel, 160.0);
            return new TelemetryData
            {
                SampleRate = 860,
                Linkage = CreateLinearLinkage(),
                Front = new Suspension
                {
                    Present = true,
                    Travel = trv,
                    Velocity = vel,
                    TravelPerLsb = 0.00758,
                    Strokes = new Strokes { Compressions = [stroke], Rebounds = [], Idlings = [] }
                },
                Rear = new Suspension { Present = false, Strokes = new Strokes() }
            };
        }

        var prefixBeta = MakeData(fullVel[..prefixLen], fullTravel[..prefixLen])
            .CalculateVelocityShapeBeta(SuspensionType.Front);
        var fullBeta = MakeData(fullVel, fullTravel)
            .CalculateVelocityShapeBeta(SuspensionType.Front);

        Assert.NotNull(prefixBeta);
        Assert.NotNull(fullBeta);
        // With ceiling stride = 2, the high-beta second half must pull fullBeta clearly above prefixBeta.
        Assert.True(fullBeta.Value > prefixBeta.Value + 0.10,
            $"Expected fullBeta ({fullBeta:F3}) to reflect the 40k tail above prefixBeta ({prefixBeta:F3})");

        // Sanity check: 90,000 pure Gaussian samples still recover beta ≈ 2.0.
        var gaussVel = Enumerable.Range(0, totalLen).Select(_ => NextGaussian() * 300.0).ToArray();
        var gaussBeta = MakeData(gaussVel, fullTravel).CalculateVelocityShapeBeta(SuspensionType.Front);
        Assert.NotNull(gaussBeta);
        Assert.InRange(gaussBeta.Value, 1.85, 2.15);
    }

    [Fact]
    public void PositionVelocityPlots_WithStrokeGapNaN_SetFiniteRoundedBottomYLimit()
    {
        // Two strokes separated by > 10 samples insert a NaN gap in PositionVelocityData.
        // Previously Math.Max(velocityMaxNegative, Math.Abs(NaN)) poisoned bottomLimit to NaN.
        var travel = new double[40];
        var vel = new double[40];
        for (var i = 0; i < 5; i++) { travel[i] = 10 + i * 10; vel[i] = 1000.0; }
        for (var i = 25; i < 30; i++) { travel[i] = 50 - (i - 25) * 8; vel[i] = -1200.0; }

        var linkage = CreateLinearLinkage(maxFrontStroke: 170.0, headAngle: 90.0, maxRearStroke: 65.0, leverage: 2.5);
        var s1 = new Stroke(0, 4, 0.05, travel, vel, 170.0);
        var s2 = new Stroke(25, 29, 0.05, travel, vel, 170.0);

        var data = new TelemetryData
        {
            SampleRate = 100,
            Linkage = linkage,
            Front = new Suspension
            {
                Present = true,
                Travel = travel,
                Velocity = vel,
                Strokes = new Strokes { Compressions = [s1], Rebounds = [s2], Idlings = [] }
            },
            Rear = new Suspension
            {
                Present = true,
                Travel = travel,
                ShockTravel = travel.Select(w => w / 2.5).ToArray(),
                Velocity = vel,
                Strokes = new Strokes { Compressions = [s1], Rebounds = [s2], Idlings = [] }
            }
        };

        // Comparison plot (wheel domain): maxPositive=1000 → top=1500; maxNegative=1200 → bottom=-1500
        var cmpPlot = new Plot();
        new PositionVelocityComparisonPlot(cmpPlot).LoadTelemetryData(data);
        Assert.True(double.IsFinite(cmpPlot.Axes.Left.Min));
        Assert.Equal(-1500.0, cmpPlot.Axes.Left.Min, 6);
        Assert.Equal(1500.0, cmpPlot.Axes.Left.Max, 6);

        // Front (fork domain, headAngle=90° → same values)
        var frontPlot = new Plot();
        new PositionVelocityPlot(frontPlot, SuspensionType.Front).LoadTelemetryData(data);
        Assert.True(double.IsFinite(frontPlot.Axes.Left.Min));
        Assert.Equal(-1500.0, frontPlot.Axes.Left.Min, 6);
        Assert.Equal(1500.0, frontPlot.Axes.Left.Max, 6);

        // Rear (damper domain, leverage=2.5 → maxPositive=400, maxNegative=480 → ±1000 / ±500)
        var rearPlot = new Plot();
        new PositionVelocityPlot(rearPlot, SuspensionType.Rear).LoadTelemetryData(data);
        Assert.True(double.IsFinite(rearPlot.Axes.Left.Min));
        Assert.Equal(-1000.0, rearPlot.Axes.Left.Min, 6);
        Assert.Equal(500.0, rearPlot.Axes.Left.Max, 6);
    }

    [Fact]
    public void SanitizedRearShockTravel_RepairsSpikesAndClampsBounds_WithoutMutatingRawShockTravel()
    {
        // Progressive cubic linkage whose derivative bends far outside [0, 65] mm.
        var csv = new StringBuilder();
        for (var w = 0.0; w <= 160.0; w += 10.0)
            csv.AppendLine(string.Create(CultureInfo.InvariantCulture, $"{w:F1},{3.0 - 0.005 * w:F3}"));
        var linkage = new Linkage(Guid.NewGuid(), "Prog", 64.0, 170.0, 65.0, 1260.0, csv.ToString());

        const int n = 20;
        var cleanShock = new double[n];
        for (var i = 0; i < n; i++) cleanShock[i] = 20.0 + 0.5 * i; // 20.0 .. 29.5 mm
        var rawShock = (double[])cleanShock.Clone();
        rawShock[5] = 150.0;  // isolated huge ADC spike (out of bounds)
        rawShock[10] = -10.0; // negative top-out glitch
        rawShock[15] = 55.0;  // isolated in-range spike (neighbors 27.0 and 28.0)

        var rearTravel = cleanShock.Select(s => Math.Clamp(linkage.Polynomial.Evaluate(s), 0, linkage.MaxRearTravel)).ToArray();
        var rearVel = Enumerable.Repeat(250.0, n).ToArray();
        var stroke = new Stroke(0, n - 1, n / 860.0, rearTravel, rearVel, linkage.MaxRearTravel);

        var data = new TelemetryData
        {
            SampleRate = 860,
            Linkage = linkage,
            Front = new Suspension { Present = false, Strokes = new Strokes() },
            Rear = new Suspension
            {
                Present = true,
                Travel = rearTravel,
                ShockTravel = rawShock,
                Velocity = rearVel,
                TravelPerLsb = 0.00284,
                Strokes = new Strokes { Compressions = [stroke], Rebounds = [], Idlings = [] }
            }
        };

        var shockStats = SessionSummaryBuilder.BuildShockStats(data)!;
        var pv = data.CalculateDamperPositionVelocityData();
        var metrics = data.CalculateBalanceMetrics();

        // Raw ShockTravel stays untouched for SignalIntegrity diagnostics.
        Assert.Equal(150.0, data.Rear.ShockTravel[5]);
        Assert.Equal(-10.0, data.Rear.ShockTravel[10]);

        // Sanitized consumers never exceed [0, MaxRearStroke] or report the 150 / 55 mm spikes.
        Assert.InRange(shockStats.MaxTravel, 29.0, 30.0);
        Assert.All(pv.Travel, pos => Assert.InRange(pos, 19.5, 30.0));
        Assert.NotNull(metrics.DamperSagPct);
        Assert.InRange(metrics.DamperSagPct!.Value, 24.0 / 65.0 * 100.0 - 1.0, 25.5 / 65.0 * 100.0 + 1.0);
    }

    [Fact]
    public void BalanceMsd_SingleExtremeOutlierStroke_DoesNotTiltTrendLine()
    {
        // 30 normal strokes where Front is consistently +400 mm/s faster than Rear (1200 vs 800
        // at 50% travel, linear with travel), plus ONE extreme 14,000 mm/s outlier at 90% travel.
        const int nStrokes = 30;
        var frontStrokes = new Stroke[nStrokes];
        var rearStrokes = new Stroke[nStrokes];
        var fTravel = new double[nStrokes * 2];
        var rTravel = new double[nStrokes * 2];
        var fVel = new double[nStrokes * 2];
        var rVel = new double[nStrokes * 2];

        for (var k = 0; k < nStrokes; k++)
        {
            var tPct = 15.0 + k * 2.5; // 15% .. 87.5%
            var tMm = tPct / 100.0 * 160.0;
            var fv = 600.0 + 12.0 * tPct;
            var rv = 300.0 + 12.0 * tPct; // constant +300 mm/s front excess
            if (k == nStrokes - 1) fv = 14000.0; // extreme single rock-strike outlier

            fTravel[2 * k] = tMm * 0.5;
            fTravel[2 * k + 1] = tMm;
            rTravel[2 * k] = tMm * 0.5;
            rTravel[2 * k + 1] = tMm;
            fVel[2 * k] = fv;
            fVel[2 * k + 1] = fv;
            rVel[2 * k] = rv;
            rVel[2 * k + 1] = rv;

            frontStrokes[k] = new Stroke(2 * k, 2 * k + 1, 0.01, fTravel, fVel, 160.0);
            rearStrokes[k] = new Stroke(2 * k, 2 * k + 1, 0.01, rTravel, rVel, 160.0);
        }

        var linkage = CreateLinearLinkage(maxFrontStroke: 160.0, headAngle: 90.0, maxRearStroke: 64.0, leverage: 2.5);
        var data = new TelemetryData
        {
            SampleRate = 200,
            Linkage = linkage,
            Front = new Suspension
            {
                Present = true, Travel = fTravel, Velocity = fVel,
                Strokes = new Strokes { Compressions = frontStrokes, Rebounds = [], Idlings = [] }
            },
            Rear = new Suspension
            {
                Present = true, Travel = rTravel, Velocity = rVel,
                Strokes = new Strokes { Compressions = rearStrokes, Rebounds = [], Idlings = [] }
            }
        };

        var bal = data.CalculateBalance(BalanceType.Compression);
        var msdPct = TelemetryData.CalculateBalanceMsdPercent(bal);

        // The Huber fit keeps the raw MSD near the true +300 mm/s despite the outlier (OLS tilted
        // strongly). The percentage uses the peak-velocity scale the target bands are calibrated on.
        Assert.InRange(bal.MeanSignedDeviation, 250.0, 380.0);
        Assert.Equal(bal.MeanSignedDeviation / 14000.0 * 100.0, msdPct, 9);
    }

    [Fact]
    public void ReboundMsdTarget_FlagsRearFasterKickingAsCritical()
    {
        var def = BalanceTargetDefaults.All["RebMsd"];
        // Front faster than rear (-5 %) → Good
        Assert.Equal(BalanceStatus.Good, BalanceTargetDefaults.Classify(def, -10, 0, -5.0));
        // Slight positive noise (+1.5 %) → Acceptable
        Assert.Equal(BalanceStatus.Acceptable, BalanceTargetDefaults.Classify(def, -10, 0, 1.5));
        // Rear clearly faster than front (+5 %, kicking!) → Critical (previously Acceptable up to +15 %!)
        Assert.Equal(BalanceStatus.Critical, BalanceTargetDefaults.Classify(def, -10, 0, 5.0));
    }

    [Fact]
    public void CalculateAirTimes_StaggeredTakeoff_StartsWhenSecondWheelLeavesGround()
    {
        // Front leaves takeoff lip at t = 0.50 s and lands at 1.30 s; rear leaves at 0.70 s
        // and lands at 1.20 s. Both wheels are airborne on [0.70, 1.20] s (~0.50 s), not [0.50, 1.20] s.
        const int sr = 200;
        const int n = sr * 2; // 2.0 s
        var front = new double[n];
        var rear = new double[n];

        double Profile(double t, double airStart, double airEnd)
        {
            if (t < airStart - 0.08) return 35.0 + 15.0 * Math.Sin(2.0 * Math.PI * 5.0 * t);
            // Unload over takeoff lip down to top-out, with a brief 2 mm top-out bumper bounce
            // at airStart that separates the extension stroke from the airborne hover stroke.
            if (t < airStart - 0.02) return 35.0 * (airStart - 0.02 - t) / 0.06;
            if (t < airStart) return 2.0 * Math.Sin(Math.PI * (t - (airStart - 0.02)) / 0.02);
            if (t <= airEnd) return 0.0;
            if (t < airEnd + 0.12) return 110.0 * (t - airEnd) / 0.12; // ~917 mm/s landing impact
            return Math.Max(30.0, 110.0 - 150.0 * (t - airEnd - 0.12));
        }

        for (var i = 0; i < n; i++)
        {
            var t = i / (double)sr;
            front[i] = Profile(t, 0.50, 1.30);
            rear[i] = Profile(t, 0.70, 1.20);
        }

        var linkage = CreateLinearLinkage(maxFrontStroke: 160.0, headAngle: 90.0, maxRearStroke: 64.0, leverage: 2.5);
        var raw = new TelemetryData
        {
            SampleRate = sr,
            Linkage = linkage,
            Front = new Suspension
            {
                Present = true, Travel = front, ShockTravel = (double[])front.Clone(),
                TravelPerLsb = 0.00758, Strokes = new Strokes()
            },
            Rear = new Suspension
            {
                Present = true, Travel = rear, ShockTravel = rear.Select(w => w / 2.5).ToArray(),
                TravelPerLsb = 0.00284, Strokes = new Strokes()
            }
        };

        var processed = raw.CreateCroppedCopy(0, n);

        Assert.Single(processed.Airtimes);
        var air = processed.Airtimes[0];
        Assert.InRange(air.Start, 0.65, 0.78);
        Assert.InRange(air.End, 1.15, 1.25);
        Assert.InRange(air.End - air.Start, 0.42, 0.58);
    }

    [Fact]
    public void Digitize_VelocityZeroAndNegativeNearZero_AreSymmetricWithoutPositiveBias()
    {
        var bins = new double[] { -200.0, -100.0, 0.0, 100.0, 200.0 };
        // Tiny negative velocities must stay in [-100, 0] (bin 1), not leak into [0, +100] (bin 2).
        var nearZero = TelemetryData.Digitize([-0.00005, -0.00001, 0.00001, 0.00005], bins);
        Assert.Equal([1, 1, 2, 2], nearZero);

        // Exact edge symmetry: -100 mirrors +100 into the outer bins (0 and 3).
        var edges = TelemetryData.Digitize([-100.0, 100.0], bins);
        Assert.Equal([0, 3], edges);

        // Exact zeros split evenly between [-100, 0] (bin 1) and [0, +100] (bin 2).
        var zeros = TelemetryData.Digitize([0.0, 0.0, 0.0, 0.0], bins);
        Assert.Equal(2, zeros.Count(b => b == 1));
        Assert.Equal(2, zeros.Count(b => b == 2));

        // Travel bins [0, 75, 150]: 0 stays in bin 0, 150 stays in last bin 1.
        var travelBins = new double[] { 0.0, 75.0, 150.0 };
        Assert.Equal([0, 0, 1], TelemetryData.Digitize([0.0, 74.99995, 150.0], travelBins));
    }

    [Fact]
    public void VelocitySymmetry_OffsetsBinsByDeadBandForUniformFirstBinWidth()
    {
        // With deadBand = 6.5 and binStep = 10:
        //   +8 mm/s and -14 mm/s both sit inside the first 10 mm/s bin [6.5, 16.5) → Sym = 1.0.
        // Previously +8 landed in k=0 ([6.5, 10)) while -14 landed in k=1 ([10, 20)) → Sym = 0.0!
        var vel = new double[] { 8.0, -14.0 };
        var trv = new double[] { 20.0, 22.0 };
        var stroke = new Stroke(0, 1, 0.01, trv, vel, 160.0);
        var data = new TelemetryData
        {
            SampleRate = 860,
            Linkage = CreateLinearLinkage(),
            Front = new Suspension
            {
                Present = true, Travel = trv, Velocity = vel,
                Strokes = new Strokes { Compressions = [stroke], Rebounds = [], Idlings = [] }
            },
            Rear = new Suspension { Present = false, Strokes = new Strokes() }
        };

        var sym = data.CalculateVelocitySymmetry(SuspensionType.Front, binStep: 10.0, deadBand: 6.5, absLimit: 200.0);
        Assert.Equal(1.0, sym, 6);
    }

    [Fact]
    public void VelocityStatsAndPercentiles_ExcludeDeadBandReversalSamples()
    {
        // At 860 Hz with 0.00758 mm/LSB, deadBand ≈ 6.52 mm/s.
        // Near-zero ±1 mm/s reversal plateau samples absorbed into strokes must not dilute AVG or P95.
        var vel = new double[] { 200.0, 400.0, 1.0, 0.5, 1.5, -1.0, -0.5, -200.0, -300.0 };
        var trv = Enumerable.Repeat(30.0, vel.Length).ToArray();
        var stroke = new Stroke(0, vel.Length - 1, vel.Length / 860.0, trv, vel, 160.0);

        var data = new TelemetryData
        {
            SampleRate = 860,
            Linkage = CreateLinearLinkage(),
            Front = new Suspension
            {
                Present = true, Travel = trv, Velocity = vel, TravelPerLsb = 0.00758,
                Strokes = new Strokes { Compressions = [stroke], Rebounds = [], Idlings = [] }
            },
            Rear = new Suspension { Present = false, Strokes = new Strokes() }
        };

        var stats = data.CalculateVelocityStatistics(SuspensionType.Front);
        Assert.Equal(300.0, stats.AverageCompression, 6);
        Assert.Equal(-250.0, stats.AverageRebound, 6);

        var p95 = data.CalculateVelocityPercentileStatistics(SuspensionType.Front);
        Assert.True(p95.CompressionP95 >= 380.0, $"Expected undiluted CompressionP95, got {p95.CompressionP95}");
        Assert.True(p95.ReboundP95 <= -280.0, $"Expected undiluted ReboundP95, got {p95.ReboundP95}");
    }

    [Fact]
    public void DamperVelocityHistogramPlots_AxisLimitCoversOuterEdgeOfRetainedBin()
    {
        // Shock velocities ±110 mm/s land in bins [-125, -100] and [100, 125] (step = 25 mm/s,
        // midpoint = 112.5 mm/s). Limit must reach 125 mm/s (outer edge), not slice the bar at 112.5!
        var linkage = CreateLinearLinkage(maxRearStroke: 65.0, leverage: 2.5);
        var wheelVel = new double[] { 275.0, -275.0, 275.0, -275.0 }; // 275 / 2.5 = 110 mm/s shock
        var rearShock = new double[] { 20.0, 25.0, 20.0, 25.0 };
        var rearTravel = rearShock.Select(s => s * 2.5).ToArray();
        var stroke = new Stroke(0, 3, 0.04, rearTravel, wheelVel, linkage.MaxRearTravel);

        var data = new TelemetryData
        {
            SampleRate = 100,
            Linkage = linkage,
            Front = new Suspension { Present = false, Strokes = new Strokes() },
            Rear = new Suspension
            {
                Present = true, Travel = rearTravel, ShockTravel = rearShock, Velocity = wheelVel,
                Strokes = new Strokes { Compressions = [stroke], Rebounds = [], Idlings = [] }
            }
        };

        var singlePlot = new Plot();
        new DamperVelocityHistogramPlot(singlePlot).LoadTelemetryData(data);
        Assert.Equal(-125.0, singlePlot.Axes.Bottom.Min, 6);
        Assert.Equal(125.0, singlePlot.Axes.Bottom.Max, 6);

        var comparePlot = new Plot();
        new CompareDamperVelocityHistogramPlot(comparePlot).LoadMultipleSessions(
            [(data, Color.FromHex("#3288bd"), LinePattern.Solid, "Run 1")]);
        Assert.Equal(-125.0, comparePlot.Axes.Bottom.Min, 6);
        Assert.Equal(125.0, comparePlot.Axes.Bottom.Max, 6);
    }

    [Fact]
    public void VelocityHistogramPlots_WithEmptyBins_DoNotThrow()
    {
        var data = new TelemetryData
        {
            SampleRate = 100,
            Linkage = CreateLinearLinkage(),
            Front = new Suspension
            {
                Present = true,
                Travel = [],
                Velocity = [],
                TravelBins = [],
                VelocityBins = [],
                FineVelocityBins = [],
                Strokes = new Strokes { Compressions = [], Rebounds = [], Idlings = [] }
            },
            Rear = new Suspension { Present = false, Strokes = new Strokes() }
        };

        var ls = data.CalculateLowSpeedVelocityHistogram(SuspensionType.Front, 200);
        Assert.Empty(ls.Bins);
        Assert.Empty(ls.Values);

        new VelocityHistogramPlot(new Plot(), SuspensionType.Front).LoadTelemetryData(data);
        new LowSpeedVelocityHistogramPlot(new Plot(), SuspensionType.Front).LoadTelemetryData(data);
        new VelocityDistributionComparisonPlot(new Plot()).LoadTelemetryData(data);
    }

    [Fact]
    public void CompareTravelHistogram_NonMultipleMaxTravel_HasContiguousStepEdgesWithoutFoldBack()
    {
        // 170 * sin(64°) ≈ 152.79 mm is not a multiple of 2.5 mm.
        var linkage = CreateLinearLinkage(maxFrontStroke: 170.0, headAngle: 64.0);
        var maxF = linkage.MaxFrontTravel;
        var travel = new double[] { 0.0, 20.0, 50.0, 100.0, maxF };
        var vel = new double[] { 100.0, 200.0, 300.0, 200.0, 50.0 };
        var stroke = new Stroke(0, 4, 0.05, travel, vel, maxF);

        var data = new TelemetryData
        {
            SampleRate = 100,
            Linkage = linkage,
            Front = new Suspension
            {
                Present = true, Travel = travel, Velocity = vel,
                Strokes = new Strokes { Compressions = [stroke], Rebounds = [], Idlings = [] }
            },
            Rear = new Suspension { Present = false, Strokes = new Strokes() }
        };

        var hist = data.CalculateDetailedTravelHistogram(SuspensionType.Front, 2.5);
        Assert.NotNull(hist.BinEdgesMm);
        Assert.Equal(0.0, hist.BinEdgesMm![0], 6);
        Assert.Equal(maxF, hist.BinEdgesMm[^1], 6);
        Assert.Equal(100.0, hist.TimePercentage.Sum(), 6);

        var plot = new Plot();
        new CompareTravelHistogramPlot(plot, SuspensionType.Front).LoadMultipleSessions(
            [(data, Color.FromHex("#d53e4f"), LinePattern.Solid, "Run A")]);

        var poly = plot.GetPlottables<ScottPlot.Plottables.Polygon>().Single();
        Assert.Equal(0.0, poly.Coordinates[0].X, 6);
        Assert.Equal(maxF, poly.Coordinates[^1].X, 6);
        // Step polygon X coordinates must be monotonically non-decreasing (no backward fold or bevel).
        for (var i = 1; i < poly.Coordinates.Length; i++)
            Assert.True(poly.Coordinates[i].X >= poly.Coordinates[i - 1].X,
                $"Polygon X moved backwards at vertex {i}: {poly.Coordinates[i - 1].X} -> {poly.Coordinates[i].X}");
    }

    [Fact]
    public void TrackOverlaySampler_OutOfRangeEdges_ReturnNaNInsteadOfClampingBoundarySample()
    {
        // Track spans 4 s with 4 distinct zig-zagged edges: [0..1], [1..2], [2..3], [3..4] s.
        // Telemetry covers only 2.0 s (20 samples @ 10 Hz), so edges [2..3] and [3..4] sit
        // completely past telemetry end and must yield NaN rather than repeating sample[19].
        const int startUnix = 1_700_000_000;
        var startMs = (long)startUnix * 1000;
        var points = new TrackPoints
        {
            TimeMs = [startMs, startMs + 1000, startMs + 2000, startMs + 3000, startMs + 4000],
            Lat = [47.0000, 47.0005, 47.0010, 47.0015, 47.0020],
            Lon = [11.0000, 11.0003, 11.0000, 11.0003, 11.0000],
            Ele = [500, 495, 490, 485, 480]
        };
        var track = SessionTrack.FromSession(points, startUnix, durationSeconds: 4);

        var frontTravel = Enumerable.Repeat(40.0, 20).ToArray();
        var rearTravel = Enumerable.Repeat(20.0, 20).ToArray();
        var frontVel = Enumerable.Repeat(500.0, 20).ToArray();
        var data = new TelemetryData
        {
            SampleRate = 10,
            Linkage = CreateLinearLinkage(maxFrontStroke: 160.0, headAngle: 90.0),
            Front = new Suspension { Present = true, Travel = frontTravel, Velocity = frontVel, Strokes = new Strokes() },
            Rear = new Suspension { Present = true, Travel = rearTravel, Velocity = frontVel, Strokes = new Strokes() }
        };

        var travelOverlay = TrackOverlaySampler.Build(track, data, TrackOverlayMetric.FrontTravel)!;
        var compOverlay = TrackOverlaySampler.Build(track, data, TrackOverlayMetric.FrontCompression)!;
        var pitchOverlay = TrackOverlaySampler.Build(track, data, TrackOverlayMetric.Pitch)!;

        Assert.Equal(4, travelOverlay.SegmentPairValues[0].Length);
        Assert.True(double.IsFinite(travelOverlay.SegmentPairValues[0][0]));
        Assert.True(double.IsFinite(travelOverlay.SegmentPairValues[0][1]));
        Assert.True(double.IsNaN(travelOverlay.SegmentPairValues[0][2]));
        Assert.True(double.IsNaN(travelOverlay.SegmentPairValues[0][3]));

        Assert.True(double.IsFinite(compOverlay.SegmentPairValues[0][0]));
        Assert.True(double.IsNaN(compOverlay.SegmentPairValues[0][2]));

        Assert.True(double.IsFinite(pitchOverlay.SegmentPairValues[0][0]));
        Assert.True(double.IsNaN(pitchOverlay.SegmentPairValues[0][2]));
    }

    [Fact]
    public void TrackOverlaySampler_CompressionAndImpact_ClampScaleAtP99WhenOutlierPresent()
    {
        const int startUnix = 1_700_000_000;
        const int edgeCount = 100;
        var startMs = (long)startUnix * 1000;
        var timeMs = new long[edgeCount + 1];
        var lat = new double[edgeCount + 1];
        var lon = new double[edgeCount + 1];
        var ele = new double[edgeCount + 1];
        for (var i = 0; i <= edgeCount; i++)
        {
            timeMs[i] = startMs + i * 1000L;
            lat[i] = 47.0 + i * 0.0001;
            lon[i] = (i & 1) == 0 ? 11.0 : 11.0002; // zigzag to prevent colinear decimation
            ele[i] = 500 - i;
        }

        var track = SessionTrack.FromSession(
            new TrackPoints { TimeMs = timeMs, Lat = lat, Lon = lon, Ele = ele },
            startUnix, durationSeconds: edgeCount);

        const int sr = 10;
        var vel = Enumerable.Repeat(800.0, edgeCount * sr).ToArray();
        vel[50 * sr] = 14_000.0; // one extreme rock strike / glitch edge
        var trv = Enumerable.Repeat(30.0, edgeCount * sr).ToArray();

        var data = new TelemetryData
        {
            SampleRate = sr,
            Linkage = CreateLinearLinkage(),
            Front = new Suspension { Present = true, Travel = trv, Velocity = vel, Strokes = new Strokes() },
            Rear = new Suspension { Present = true, Travel = trv, Velocity = Enumerable.Repeat(700.0, edgeCount * sr).ToArray(), Strokes = new Strokes() }
        };

        var comp = TrackOverlaySampler.Build(track, data, TrackOverlayMetric.FrontCompression)!;
        var impact = TrackOverlaySampler.Build(track, data, TrackOverlayMetric.Impact)!;

        Assert.True(comp.MaxIsClamped);
        Assert.True(comp.Max < 2500.0, $"Expected P99-clamped scale well below outlier, got {comp.Max}");
        Assert.Contains(14_000.0, comp.SegmentPairValues[0]);

        Assert.True(impact.MaxIsClamped);
        Assert.True(impact.Max < 2500.0);
        Assert.Contains(14_000.0, impact.SegmentPairValues[0]);
    }

    [Fact]
    public void DynamicSag_ExcludesTrailheadIdlings_MatchingPitchMeanDegSampleSet()
    {
        // First 500 samples: trailhead idling off-bike at 0 mm travel.
        // Next 500 samples: active riding around 40 mm front (25% of 160) and 48 mm rear (30% of 160).
        var linkage = CreateLinearLinkage(maxFrontStroke: 160.0, headAngle: 90.0, maxRearStroke: 64.0, leverage: 2.5);
        const int n = 1000;
        var fTravel = new double[n];
        var rTravel = new double[n];
        var fVel = new double[n];
        var rVel = new double[n];
        for (var i = 500; i < n; i++)
        {
            fTravel[i] = 40.0;
            rTravel[i] = 48.0;
            fVel[i] = 200.0;
            rVel[i] = 200.0;
        }

        var fIdle = new Stroke(0, 499, 0.5, fTravel, fVel, 160.0);
        var fActive = new Stroke(500, 999, 0.5, fTravel, fVel, 160.0);
        var rIdle = new Stroke(0, 499, 0.5, rTravel, rVel, 160.0);
        var rActive = new Stroke(500, 999, 0.5, rTravel, rVel, 160.0);

        var data = new TelemetryData
        {
            SampleRate = 1000,
            Linkage = linkage,
            Front = new Suspension
            {
                Present = true, Travel = fTravel, Velocity = fVel,
                Strokes = new Strokes { Compressions = [fActive], Rebounds = [], Idlings = [fIdle] }
            },
            Rear = new Suspension
            {
                Present = true, Travel = rTravel, ShockTravel = rTravel.Select(w => w / 2.5).ToArray(),
                Velocity = rVel,
                Strokes = new Strokes { Compressions = [rActive], Rebounds = [], Idlings = [rIdle] }
            }
        };

        var metrics = data.CalculateBalanceMetrics();
        // Dynamic SAG must reflect active riding (25% front / 30% rear / 30% damper),
        // not be dragged in half to 12.5% / 15% by the 500 trailhead idling samples.
        Assert.Equal(25.0, metrics.FrontSagPct!.Value, 3);
        Assert.Equal(30.0, metrics.RearSagPct!.Value, 3);
        Assert.Equal(30.0, metrics.DamperSagPct!.Value, 3);
    }

    [Fact]
    public void CumulativeTravel_GuardsSampleRate_SkipsDeadBandAndTransitionRamps()
    {
        var linkage = CreateLinearLinkage();

        // SampleRate == 0 must return empty rather than Infinity.
        var badRate = new TelemetryData
        {
            SampleRate = 0,
            Linkage = linkage,
            Front = new Suspension { Present = true, Velocity = [100.0, 200.0], Strokes = new Strokes() },
            Rear = new Suspension { Present = false, Strokes = new Strokes() }
        };
        Assert.Empty(badRate.CalculateCumulativeTravel(SuspensionType.Front));

        // 100 samples @ 100 Hz:
        //  [0..9]   active stroke at +500 mm/s (50 mm)
        //  [10..59] unmasked synthetic 0.5 s transition ramp at +400 mm/s (would add 200 mm!)
        //  [60..99] active stroke with ±0.2 mm/s dead-band noise (< 0.758 mm/s deadBand)
        var vel = new double[100];
        var trv = new double[100];
        for (var i = 0; i < 10; i++) { vel[i] = 500.0; trv[i] = i * 5.0; }
        for (var i = 10; i < 60; i++) { vel[i] = 400.0; trv[i] = 50.0 + (i - 10) * 2.0; }
        for (var i = 60; i < 100; i++) { vel[i] = (i & 1) == 0 ? 0.2 : -0.2; trv[i] = 150.0; }

        var s1 = new Stroke(0, 9, 0.1, trv, vel, 160.0);
        var s2 = new Stroke(60, 99, 0.4, trv, vel, 160.0);
        var data = new TelemetryData
        {
            SampleRate = 100,
            Linkage = linkage,
            Front = new Suspension
            {
                Present = true, Travel = trv, Velocity = vel, TravelPerLsb = 0.00758,
                Strokes = new Strokes { Compressions = [s1, s2], Rebounds = [], Idlings = [] }
            },
            Rear = new Suspension { Present = false, Strokes = new Strokes() }
        };

        var cum = data.CalculateCumulativeTravel(SuspensionType.Front);
        Assert.Equal(100, cum.Length);
        // Only the 10 active samples at 500 mm/s * 0.01 s = 50 mm should accumulate.
        Assert.Equal(50.0, cum[^1], 6);
        // Ramp interval stays flat at 50 mm.
        Assert.Equal(cum[9], cum[59], 6);
    }

    [Fact]
    public void CreateCroppedCopy_RecomputesClampedSamplesAndClearsStaleDropoutsOnSubSlice()
    {
        const int n = 400;
        var linkage = CreateLinearLinkage(maxFrontStroke: 160.0, headAngle: 90.0, maxRearStroke: 64.0, leverage: 2.5);
        var fShock = new double[n];
        var rShock = new double[n];
        for (var i = 0; i < 100; i++)
        {
            // First 100 samples sit below 0 (top-out clamps).
            fShock[i] = -2.0;
            rShock[i] = -1.0;
        }
        for (var i = 100; i < n; i++)
        {
            var wave = 50.0 + 30.0 * Math.Sin(2.0 * Math.PI * (i - 100) / 40.0);
            fShock[i] = wave;
            rShock[i] = wave / 2.5;
        }

        var full = new TelemetryData
        {
            SampleRate = 200,
            FrontDropouts = 12,
            RearDropouts = 7,
            Linkage = linkage,
            Front = new Suspension
            {
                Present = true,
                Travel = fShock.Select(v => Math.Clamp(v, 0, 160)).ToArray(),
                ShockTravel = fShock,
                ClampedSamples = 100,
                TravelPerLsb = 0.00758,
                Strokes = new Strokes()
            },
            Rear = new Suspension
            {
                Present = true,
                Travel = rShock.Select(v => Math.Clamp(v * 2.5, 0, 160)).ToArray(),
                ShockTravel = rShock,
                ClampedSamples = 100,
                TravelPerLsb = 0.00284,
                Strokes = new Strokes()
            }
        };

        // Cropping out the clamped prefix must yield 0 clamped samples and 0 stale dropouts.
        var cleanSlice = full.CreateCroppedCopy(100, n);
        Assert.Equal(0, cleanSlice.Front.ClampedSamples);
        Assert.Equal(0, cleanSlice.Rear.ClampedSamples);
        Assert.Equal(0, cleanSlice.FrontDropouts);
        Assert.Equal(0, cleanSlice.RearDropouts);

        // Full-range copy keeps the dropouts and accurately recounts the 100 clamped samples.
        var fullCopy = full.CreateCroppedCopy(0, n);
        Assert.Equal(100, fullCopy.Front.ClampedSamples);
        Assert.Equal(100, fullCopy.Rear.ClampedSamples);
        Assert.Equal(12, fullCopy.FrontDropouts);
        Assert.Equal(7, fullCopy.RearDropouts);
    }

    [Fact]
    public void TravelTimePlots_ProvideTopOutHeadroomAboveZeroAndWhUndershoot()
    {
        // Sharp step from 100 mm down to 0 mm causes order-3 WH smoother to undershoot below 0.
        const int n = 400;
        var travel = new double[n];
        for (var i = 0; i < 150; i++) travel[i] = 100.0;
        for (var i = 150; i < n; i++) travel[i] = 0.0;

        var data = new TelemetryData
        {
            SampleRate = 860,
            Linkage = CreateLinearLinkage(),
            Front = new Suspension { Present = true, Travel = travel, Strokes = new Strokes() },
            Rear = new Suspension { Present = false, Strokes = new Strokes() }
        };

        var smoothedMin = data.GetSmoothedTravel(SuspensionType.Front).Min();

        var croppedPlot = new Plot();
        new TravelTimeCroppedPlot(croppedPlot, SuspensionType.Front).LoadTelemetryData(data);
        // Inverted Y-axis: top edge is Axes.Left.Max (smaller / negative value).
        Assert.True(croppedPlot.Axes.Left.Max < Math.Min(0.0, smoothedMin),
            $"Expected top limit ({croppedPlot.Axes.Left.Max}) strictly above min ({smoothedMin})");

        var combinedPlot = new Plot();
        new TravelTimeCombinedPlot(combinedPlot).LoadTelemetryData(data);
        Assert.True(combinedPlot.Axes.Left.Max < Math.Min(0.0, smoothedMin),
            $"Expected combined top limit ({combinedPlot.Axes.Left.Max}) strictly above min ({smoothedMin})");
    }

    [Fact]
    public void ComparePositionVelocityPlot_MissingMaxStroke_FallsBackToDataMax()
    {
        var linkage = new Linkage(Guid.NewGuid(), "NoMaxStroke", 90.0, null, null, 1250.0, "0,2.5\n100,2.5\n");
        var travel = new double[] { 10.0, 60.0, 120.0, 50.0 };
        var vel = new double[] { 400.0, 800.0, -500.0, -300.0 };
        var stroke = new Stroke(0, 3, 0.04, travel, vel, 120.0);

        var data = new TelemetryData
        {
            SampleRate = 100,
            Linkage = linkage,
            Front = new Suspension
            {
                Present = true, Travel = travel, Velocity = vel,
                Strokes = new Strokes { Compressions = [stroke], Rebounds = [], Idlings = [] }
            },
            Rear = new Suspension { Present = false, Strokes = new Strokes() }
        };

        var plot = new Plot();
        new ComparePositionVelocityPlot(plot, SuspensionType.Front).LoadMultipleSessions(
            [(data, Color.FromHex("#3288bd"), LinePattern.Solid, "Run 1")]);

        Assert.Equal(0.0, plot.Axes.Bottom.Min, 6);
        Assert.Equal(120.0, plot.Axes.Bottom.Max, 6);
    }

    [Fact]
    public void AddAirtimeOverlays_ZoomedWindow_SkipsOffWindowAirtimes()
    {
        const int sr = 100;
        const int n = 1000; // 10 s
        var travel = Enumerable.Repeat(40.0, n).ToArray();
        var data = new TelemetryData
        {
            SampleRate = sr,
            Linkage = CreateLinearLinkage(),
            Front = new Suspension { Present = true, Travel = travel, Velocity = new double[n], Strokes = new Strokes() },
            Rear = new Suspension { Present = false, Strokes = new Strokes() },
            Airtimes =
            [
                new Airtime { Start = 1.0, End = 1.4 }, // before window [4, 7]
                new Airtime { Start = 5.0, End = 5.6 }, // inside window [4, 7]
                new Airtime { Start = 8.0, End = 8.5 }  // after window [4, 7]
            ]
        };

        var plot = new Plot();
        new TravelTimeCombinedPlot(plot, windowStartSeconds: 4.0, windowEndSeconds: 7.0).LoadTelemetryData(data);

        // Only the single in-window airtime should emit a rectangle overlay.
        Assert.Single(plot.GetPlottables<ScottPlot.Plottables.Rectangle>());
    }
}
