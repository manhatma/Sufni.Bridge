using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using ScottPlot;
using Sufni.Bridge.Models;
using Sufni.Bridge.Models.Telemetry;
using Sufni.Bridge.Plots;
using Sufni.Bridge.ViewModels.SessionPages;
using Xunit;

namespace Sufni.Bridge.Tests;

public class CoherenceAndGoutTests
{
    private static Linkage CreateLinearLinkage(double maxFrontTravel = 160.0, double maxRearStroke = 60.0, double wheelbase = 1250.0)
    {
        var csv = new StringBuilder();
        for (var wheel = 0.0; wheel <= maxRearStroke * 2.5; wheel += 10.0)
            csv.AppendLine(string.Create(CultureInfo.InvariantCulture, $"{wheel:F1},2.5"));
        return new Linkage(Guid.NewGuid(), "Test", 90.0, maxFrontTravel, maxRearStroke, wheelbase, csv.ToString())
        {
            MaxFrontTravel = maxFrontTravel
        };
    }

    private static void AddHalfSinePulse(double[] travel, int start, int length, double baseline, double peak)
    {
        for (var i = 0; i < length; i++)
        {
            var idx = start + i;
            if (idx < 0 || idx >= travel.Length) continue;
            var s = Math.Sin(Math.PI * i / (length - 1));
            var v = baseline + (peak - baseline) * s;
            if (v > travel[idx]) travel[idx] = v;
        }
    }

    private static Stroke MakeCompressionStroke(double[] travel, int start, int end, double maxVelocity, double maxTravel)
    {
        var velocity = new double[travel.Length];
        var mid = (start + end) / 2;
        velocity[mid] = maxVelocity;
        return new Stroke(start, end, (end - start + 1) / 200.0, travel, velocity, maxTravel);
    }

    [Fact]
    public void ResolveCrossSpectrumSegmentLength_AvoidsK2CliffAndScalesWithSampleRate()
    {
        // Previously n=12288 (14.3 s @ 860 Hz) jumped from segLen=4096 (K=4) to segLen=8192 (K=2),
        // spiking the 95% noise floor from 0.65 to 0.96. Adaptive sizing keeps K >= 10 here.
        var seg14s = TelemetryData.ResolveCrossSpectrumSegmentLength(12288, 860);
        Assert.Equal(2048, seg14s);

        // Long session (~120 s @ 860 Hz) keeps full 8192 resolution (K=24).
        var seg120s = TelemetryData.ResolveCrossSpectrumSegmentLength(860 * 120, 860);
        Assert.Equal(8192, seg120s);

        // Medium session (~40 s @ 860 Hz) picks 4096 (K=15) rather than 8192 (K=7).
        var seg40s = TelemetryData.ResolveCrossSpectrumSegmentLength(860 * 40, 860);
        Assert.Equal(4096, seg40s);

        // Lower sample rate (200 Hz, 120 s) caps segment duration to ~10 s (2048), not 41 s (8192).
        var seg200Hz = TelemetryData.ResolveCrossSpectrumSegmentLength(200 * 120, 200);
        Assert.Equal(2048, seg200Hz);
    }

    [Fact]
    public void CoherenceSignificanceLevel_IdleStretchesReduceEffectiveDofAndRaiseNoiseFloor()
    {
        const int sampleRate = 200;
        const int totalSamples = sampleRate * 80; // 80 s
        const int activeSamples = sampleRate * 16; // 16 s active
        var rng = new Random(17);

        double[] MakeNoise(int len, double amp)
        {
            var a = new double[len];
            for (var i = 0; i < len; i++) a[i] = 40.0 + (rng.NextDouble() * 2.0 - 1.0) * amp;
            return a;
        }

        // Stationary active recording across all 80 s.
        var fullData = new TelemetryData
        {
            SampleRate = sampleRate,
            Linkage = CreateLinearLinkage(),
            Front = new Suspension { Present = true, Travel = MakeNoise(totalSamples, 20.0), Strokes = new Strokes() },
            Rear = new Suspension { Present = true, Travel = MakeNoise(totalSamples, 20.0), Strokes = new Strokes() }
        };

        // Same 80 s length, but 64 s idle at trailhead + only 16 s active.
        var idleFront = MakeNoise(totalSamples, 0.01);
        var idleRear = MakeNoise(totalSamples, 0.01);
        for (var i = totalSamples - activeSamples; i < totalSamples; i++)
        {
            idleFront[i] = 40.0 + (rng.NextDouble() * 2.0 - 1.0) * 20.0;
            idleRear[i] = 40.0 + (rng.NextDouble() * 2.0 - 1.0) * 20.0;
        }

        var idleHeavyData = new TelemetryData
        {
            SampleRate = sampleRate,
            Linkage = CreateLinearLinkage(),
            Front = new Suspension { Present = true, Travel = idleFront, Strokes = new Strokes() },
            Rear = new Suspension { Present = true, Travel = idleRear, Strokes = new Strokes() }
        };

        Assert.True(idleHeavyData.CoherenceEffectiveDof() < fullData.CoherenceEffectiveDof() * 0.4,
            $"Expected idle-heavy n_d ({idleHeavyData.CoherenceEffectiveDof():F2}) << full n_d ({fullData.CoherenceEffectiveDof():F2})");
        Assert.True(idleHeavyData.CoherenceSignificanceLevel() > fullData.CoherenceSignificanceLevel() + 0.25,
            $"Expected higher 95% noise floor with idle stretches: idle={idleHeavyData.CoherenceSignificanceLevel():F3}, full={fullData.CoherenceSignificanceLevel():F3}");
    }

    [Fact]
    public void GetFrontRearLag_RejectsPureHeaveAndPureAntiPhasePitch()
    {
        const int sampleRate = 200;
        const int n = sampleRate * 40;
        var rng = new Random(101);

        var signal = new double[n];
        var state = 0.0;
        for (var i = 0; i < n; i++)
        {
            state = 0.90 * state + (rng.NextDouble() * 2.0 - 1.0) * 15.0;
            signal[i] = state;
        }

        var heaveFront = new double[n];
        var heaveRear = new double[n];
        var pitchRear = new double[n];
        for (var i = 0; i < n; i++)
        {
            heaveFront[i] = 60.0 + signal[i];
            heaveRear[i] = 60.0 + signal[i] + (rng.NextDouble() * 2.0 - 1.0) * 1.0;
            pitchRear[i] = 60.0 - signal[i] + (rng.NextDouble() * 2.0 - 1.0) * 1.0;
        }

        var heaveData = new TelemetryData
        {
            SampleRate = sampleRate,
            Linkage = CreateLinearLinkage(),
            Front = new Suspension { Present = true, Travel = heaveFront, Strokes = new Strokes() },
            Rear = new Suspension { Present = true, Travel = heaveRear, Strokes = new Strokes() }
        };
        var pitchData = new TelemetryData
        {
            SampleRate = sampleRate,
            Linkage = CreateLinearLinkage(),
            Front = new Suspension { Present = true, Travel = heaveFront, Strokes = new Strokes() },
            Rear = new Suspension { Present = true, Travel = pitchRear, Strokes = new Strokes() }
        };

        var (_, _, heaveDetermined) = heaveData.GetFrontRearLag();
        var (_, _, pitchDetermined) = pitchData.GetFrontRearLag();

        Assert.False(heaveDetermined);
        Assert.False(pitchDetermined);
    }

    [Fact]
    public void CalculateGoutEvents_SimultaneousGoutWithPositiveLag_RemainsSymmetric()
    {
        // Strong broadband delayed terrain gives a determinable ~180 ms lag (lagDetermined = true),
        // while 3 simultaneous G-outs compress both ends to 85 % at dt = 0.
        const int sampleRate = 200;
        const int trueLag = 36; // 180 ms
        const int n = sampleRate * 40;
        var rng = new Random(42);

        var terrain = new double[n + trueLag];
        var state = 0.0;
        for (var i = 0; i < terrain.Length; i++)
        {
            state = 0.85 * state + (rng.NextDouble() * 2.0 - 1.0) * 14.0;
            terrain[i] = Math.Clamp(35.0 + state, 5.0, 65.0);
        }

        var front = new double[n];
        var rear = new double[n];
        for (var i = 0; i < n; i++)
        {
            front[i] = terrain[i + trueLag];
            rear[i] = terrain[i];
        }

        const double maxF = 160.0;
        const double maxR = 150.0;
        var fStrokes = new List<Stroke>();
        var rStrokes = new List<Stroke>();

        // 3 simultaneous G-outs spaced 10 s apart: both compress to 85 % over 90 ms (18 samples).
        for (var k = 0; k < 3; k++)
        {
            var start = (6 + k * 10) * sampleRate;
            AddHalfSinePulse(front, start, 36, 35.0, 0.85 * maxF);
            AddHalfSinePulse(rear, start, 36, 35.0, 0.85 * maxR);
            fStrokes.Add(MakeCompressionStroke(front, start, start + 18, 1500.0, maxF));
            rStrokes.Add(MakeCompressionStroke(rear, start, start + 18, 1500.0, maxR));
        }

        var data = new TelemetryData
        {
            SampleRate = sampleRate,
            Linkage = CreateLinearLinkage(maxF, 60.0),
            Front = new Suspension
            {
                Present = true,
                Travel = front,
                Strokes = new Strokes { Compressions = [.. fStrokes], Rebounds = [], Idlings = [] }
            },
            Rear = new Suspension
            {
                Present = true,
                Travel = rear,
                Strokes = new Strokes { Compressions = [.. rStrokes], Rebounds = [], Idlings = [] }
            }
        };

        var (lagSamples, _, determined) = data.GetFrontRearLag();
        Assert.True(determined, "Background delayed terrain should determine a positive lag.");
        Assert.True(lagSamples > 20);

        var events = data.CalculateGoutEvents();
        Assert.NotNull(events);
        Assert.Equal(3, events!.Count);
        Assert.All(events, e => Assert.True(Math.Abs(e.FrontPct - e.RearPct) < 5.0,
            $"Simultaneous G-out mis-paired under positive lag: F={e.FrontPct:F1}%, R={e.RearPct:F1}%"));
    }

    [Fact]
    public void CalculateGoutEvents_RearFirstLanding_PairsCleanlyWithoutFalseAsymmetry()
    {
        // Rear touches down from airtime (0 %) 90 ms before front touches down; both reach ~78 %.
        const int sampleRate = 200;
        const int n = sampleRate * 10;
        const double maxF = 160.0;
        const double maxR = 150.0;
        var front = new double[n];
        var rear = new double[n];

        var rearStart = 4 * sampleRate;
        var frontStart = rearStart + 18; // 90 ms later
        AddHalfSinePulse(rear, rearStart, 36, 0.0, 0.80 * maxR);
        AddHalfSinePulse(front, frontStart, 36, 0.0, 0.76 * maxF);

        var data = new TelemetryData
        {
            SampleRate = sampleRate,
            Linkage = CreateLinearLinkage(maxF, 60.0),
            Front = new Suspension
            {
                Present = true,
                Travel = front,
                Strokes = new Strokes
                {
                    Compressions = [MakeCompressionStroke(front, frontStart, frontStart + 18, 1800.0, maxF)],
                    Rebounds = [],
                    Idlings = []
                }
            },
            Rear = new Suspension
            {
                Present = true,
                Travel = rear,
                Strokes = new Strokes
                {
                    Compressions = [MakeCompressionStroke(rear, rearStart, rearStart + 18, 1800.0, maxR)],
                    Rebounds = [],
                    Idlings = []
                }
            }
        };

        var events = data.CalculateGoutEvents();
        Assert.NotNull(events);
        Assert.Single(events!);
        Assert.InRange(events[0].FrontPct, 74.0, 78.0);
        Assert.InRange(events[0].RearPct, 78.0, 82.0);
        Assert.True(Math.Abs(events[0].FrontPct - events[0].RearPct) < 6.0);
    }

    [Fact]
    public void CalculateGoutEvents_SingleExtremeVelocityOutlier_DoesNotDropNormalGouts()
    {
        const int sampleRate = 200;
        const int n = sampleRate * 40;
        const double maxF = 160.0;
        const double maxR = 150.0;
        var front = Enumerable.Repeat(25.0, n).ToArray();
        var rear = Enumerable.Repeat(25.0, n).ToArray();
        var fStrokes = new List<Stroke>();
        var rStrokes = new List<Stroke>();

        // 15 normal G-outs (1400 mm/s) + 1 extreme 14 000 mm/s square-edge rock strike on front only.
        for (var k = 0; k < 16; k++)
        {
            var start = (2 + k * 2) * sampleRate;
            AddHalfSinePulse(front, start, 36, 25.0, 0.75 * maxF);
            AddHalfSinePulse(rear, start, 36, 25.0, 0.75 * maxR);
            var fVel = k == 0 ? 14000.0 : 1400.0;
            fStrokes.Add(MakeCompressionStroke(front, start, start + 18, fVel, maxF));
            rStrokes.Add(MakeCompressionStroke(rear, start, start + 18, 1400.0, maxR));
        }

        var data = new TelemetryData
        {
            SampleRate = sampleRate,
            Linkage = CreateLinearLinkage(maxF, 60.0),
            Front = new Suspension
            {
                Present = true,
                Travel = front,
                Strokes = new Strokes { Compressions = [.. fStrokes], Rebounds = [], Idlings = [] }
            },
            Rear = new Suspension
            {
                Present = true,
                Travel = rear,
                Strokes = new Strokes { Compressions = [.. rStrokes], Rebounds = [], Idlings = [] }
            }
        };

        var events = data.CalculateGoutEvents();
        Assert.NotNull(events);
        Assert.Equal(16, events!.Count);
    }

    [Fact]
    public void CalculateGoutEvents_RejectsSteadyDeepChatterAndDoesNotChainMergeHitTrain()
    {
        const int sampleRate = 200;
        const int n = sampleRate * 12;
        const double maxF = 160.0;
        const double maxR = 150.0;
        var front = Enumerable.Repeat(20.0, n).ToArray();
        var rear = Enumerable.Repeat(20.0, n).ToArray();
        var fStrokes = new List<Stroke>();
        var rStrokes = new List<Stroke>();

        // 1) Chatter blip while steadily sitting at 52 % travel for > 1 s (excursion = 3 mm ≈ 2 %).
        for (var i = 1 * sampleRate; i < 3 * sampleRate; i++)
        {
            front[i] = 0.52 * maxF;
            rear[i] = 0.52 * maxR;
        }
        var chatterStart = 2 * sampleRate;
        AddHalfSinePulse(front, chatterStart, 10, 0.52 * maxF, 0.52 * maxF + 3.0);
        fStrokes.Add(MakeCompressionStroke(front, chatterStart, chatterStart + 5, 1600.0, maxF));

        // 2) Accelerating train of 3 distinct hits spaced 350 ms apart (55 %, 70 %, 85 %).
        double[] depths = [0.55, 0.70, 0.85];
        for (var k = 0; k < 3; k++)
        {
            var start = 6 * sampleRate + k * 70; // 350 ms apart
            AddHalfSinePulse(front, start, 36, 20.0, depths[k] * maxF);
            AddHalfSinePulse(rear, start, 36, 20.0, depths[k] * maxR);
            fStrokes.Add(MakeCompressionStroke(front, start, start + 18, 1500.0, maxF));
            rStrokes.Add(MakeCompressionStroke(rear, start, start + 18, 1500.0, maxR));
        }

        var data = new TelemetryData
        {
            SampleRate = sampleRate,
            Linkage = CreateLinearLinkage(maxF, 60.0),
            Front = new Suspension
            {
                Present = true,
                Travel = front,
                Strokes = new Strokes { Compressions = [.. fStrokes], Rebounds = [], Idlings = [] }
            },
            Rear = new Suspension
            {
                Present = true,
                Travel = rear,
                Strokes = new Strokes { Compressions = [.. rStrokes], Rebounds = [], Idlings = [] }
            }
        };

        var events = data.CalculateGoutEvents();
        Assert.NotNull(events);
        Assert.Equal(3, events!.Count); // chatter rejected, all 3 hits preserved
    }

    [Fact]
    public void BalanceMetricsViewModel_GatesCoherenceAndAntiPhaseTrafficLightsAtLowConfidence()
    {
        var vm = new BalanceMetricsViewModel();
        var lowConfMetrics = new BalanceMetrics(
            FrontSagPct: 25, RearSagPct: 30, SagDifferencePp: 5,
            FrontP95Pct: 80, RearP95Pct: 80,
            FrontBottomouts: 0, RearBottomouts: 0,
            CompressionVelocityRatio: 0, ReboundVelocityRatio: 0.02,
            CompressionMsd: 0, ReboundMsd: -5,
            FrontPeakFrequencyHz: 2.9, RearPeakFrequencyHz: 2.3,
            FrequencyDifferenceHz: 0.6, PeakAmplitudeRatio: 0,
            LowEnergyRatioDb: 0, MidEnergyRatioDb: 0, WheelEnergyRatioDb: 0, HighEnergyRatioDb: 0,
            LowCoherence: 0.85, MidCoherence: 0.55, WheelCoherence: 0.50, HighCoherence: 0.35,
            FrequencySplitHz: 2.0,
            HeadAngleStaticDeg: 64.0, HeadAngleShiftDeg: 0.0,
            PitchMeanDeg: 0.0, PitchStabilityDeg: 0.8, PitchModeEnergyFraction: 0.22,
            GoutAsymmetryPct: 15.0, GoutEventCount: 8,
            MaxFrontTravelMm: 160, MaxRearTravelMm: 150, WheelbaseMm: 1250,
            DamperSagPct: 28, FrontVelocityShapeBeta: 1.0, RearVelocityShapeBeta: 1.0,
            CoherenceNoiseLevel: 0.55, ModalDeLagged: false);

        vm.Apply(lowConfMetrics, Discipline.Enduro);

        Assert.Equal(BalanceStatus.Unknown, vm.PitchModeEnergy.Status);
        Assert.Contains("≤ ", vm.PitchModeEnergy.Value);
        Assert.Contains("(short)", vm.PitchModeEnergy.Value);
        Assert.Equal(BalanceStatus.Unknown, vm.LowCoherence.Status);
        Assert.Equal(BalanceStatus.Unknown, vm.MidCoherence.Status);
        Assert.Equal(BalanceStatus.Unknown, vm.WheelCoherence.Status);
        Assert.Equal(BalanceStatus.Unknown, vm.HighCoherence.Status);
        Assert.Contains("(short)", vm.HighCoherence.Value);
    }

    [Fact]
    public void PitchCoherenceAndGoutScatterPlots_RenderSvgWithUpdatedAnnotations()
    {
        const int sampleRate = 200;
        const int n = sampleRate * 40;
        const double maxF = 160.0;
        const double maxR = 150.0;
        var front = Enumerable.Repeat(25.0, n).ToArray();
        var rear = Enumerable.Repeat(25.0, n).ToArray();
        var fStrokes = new List<Stroke>();
        var rStrokes = new List<Stroke>();

        // Create 15 events with consistent front-heavy bias (+30 pp on 3, +10 pp on 12) so
        // interpolated P95 differs from Max (12 <= N <= 20) and signed bias is clearly positive.
        for (var k = 0; k < 15; k++)
        {
            var start = (2 + k * 2) * sampleRate;
            var fPct = k == 14 ? 0.95 : (k >= 12 ? 0.80 : 0.70);
            var rPct = k == 14 ? 0.50 : (k >= 12 ? 0.50 : 0.60);
            AddHalfSinePulse(front, start, 36, 25.0, fPct * maxF);
            AddHalfSinePulse(rear, start, 36, 25.0, rPct * maxR);
            fStrokes.Add(MakeCompressionStroke(front, start, start + 18, 1500.0, maxF));
            rStrokes.Add(MakeCompressionStroke(rear, start, start + 18, 1500.0, maxR));
        }

        var data = new TelemetryData
        {
            SampleRate = sampleRate,
            Linkage = CreateLinearLinkage(maxF, 60.0),
            Front = new Suspension
            {
                Present = true,
                Travel = front,
                Strokes = new Strokes { Compressions = [.. fStrokes], Rebounds = [], Idlings = [] }
            },
            Rear = new Suspension
            {
                Present = true,
                Travel = rear,
                Strokes = new Strokes { Compressions = [.. rStrokes], Rebounds = [], Idlings = [] }
            }
        };

        var cohPlot = new Plot();
        new PitchCoherencePlot(cohPlot, Discipline.Enduro).LoadTelemetryData(data);
        var cohSvg = cohPlot.GetSvgXml(400, 350);
        Assert.Contains("<svg", cohSvg);
        Assert.Contains("rear lags +", cohSvg);
        Assert.Contains("1–2.0 Hz", cohSvg);
        Assert.Contains("Coherence", cohSvg);
        Assert.Contains("Phase", cohSvg);

        var goutPlot = new Plot();
        new GoutScatterPlot(goutPlot).LoadTelemetryData(data);
        var goutSvg = goutPlot.GetSvgXml(400, 350);
        Assert.Contains("<svg", goutSvg);
        Assert.Contains("bias (F−R): +10.0 pp", goutSvg);
        Assert.Contains("front-heavy", goutSvg);
        Assert.Contains("±25 pp", goutSvg);
        // With 12x 10pp, 2x 30pp, 1x 45pp (N=15), linear-interpolated P95 is 34.5 pp (not max 45.0 pp).
        Assert.Contains("P95 |F−R|: 34.5 pp", goutSvg);
    }
}
