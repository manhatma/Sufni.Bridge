using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using ScottPlot;
using Sufni.Bridge.Models;
using Sufni.Bridge.Models.Telemetry;
using Sufni.Bridge.Plots;
using Xunit;

namespace Sufni.Bridge.Tests;

public class SpectrumAndEigenfrequencyTests
{
    private static Linkage CreateLinearLinkage(double maxFrontTravel = 160.0, double maxRearStroke = 60.0)
    {
        var csv = new StringBuilder();
        for (var wheel = 0.0; wheel <= maxRearStroke * 2.5; wheel += 10.0)
            csv.AppendLine(string.Create(CultureInfo.InvariantCulture, $"{wheel:F1},2.5"));
        return new Linkage(Guid.NewGuid(), "Test", 90.0, maxFrontTravel, maxRearStroke, 1250.0, csv.ToString())
        {
            MaxFrontTravel = maxFrontTravel
        };
    }

    private static double BandRmsAsd(TravelSpectrum spec, double fLo, double fHi)
    {
        double sumSq = 0;
        int count = 0;
        for (int k = 1; k < spec.Frequencies.Length; k++)
        {
            double f = spec.Frequencies[k];
            if (f < fLo || f > fHi) continue;
            sumSq += spec.Amplitudes[k] * spec.Amplitudes[k];
            count++;
        }
        return count > 0 ? Math.Sqrt(sumSq / count) : 0;
    }

    [Fact]
    public void ComputeWelchSpectrum_AsdScaling_MatchesAcrossSegmentLengthsAt10HzBoundary()
    {
        // Broadband white+colored noise at 860 Hz over 60 s. With true ASD scaling (mm/√Hz),
        // the 1–10 Hz plot (segLen=8192) and 10–100 Hz plot (segLen=4096) agree at 10 Hz
        // instead of showing a spurious +3 dB discontinuity.
        const int sampleRate = 860;
        const int n = sampleRate * 60;
        var rng = new Random(7);
        var signal = new double[n];
        for (int i = 0; i < n; i++) signal[i] = 40.0 + (rng.NextDouble() * 2.0 - 1.0) * 15.0;

        var spec8k = TelemetryData.ComputeWelchSpectrum(signal, sampleRate, 8192);
        var spec4k = TelemetryData.ComputeWelchSpectrum(signal, sampleRate, 4096);

        var asd8k = BandRmsAsd(spec8k, 8.0, 12.0);
        var asd4k = BandRmsAsd(spec4k, 8.0, 12.0);
        var diffDb = Math.Abs(20.0 * Math.Log10(asd4k / asd8k));

        Assert.True(diffDb < 0.6, $"Expected < 0.6 dB difference at 10 Hz boundary, got {diffDb:F2} dB");
    }

    [Fact]
    public void ComputeWelchSpectrum_IdleTrailheadStretch_DoesNotDiluteActiveSpectrum()
    {
        const int sampleRate = 200;
        const int activeN = sampleRate * 40;
        var rng = new Random(19);

        var active = new double[activeN];
        for (int i = 0; i < activeN; i++) active[i] = 40.0 + (rng.NextDouble() * 2.0 - 1.0) * 18.0;

        // Prepend 40 s of standing still at trailhead (50 % idle → previously −3 dB dilution).
        var withIdle = new double[activeN * 2];
        for (int i = 0; i < activeN; i++) withIdle[i] = 40.0 + (rng.NextDouble() * 2.0 - 1.0) * 0.02;
        Array.Copy(active, 0, withIdle, activeN, activeN);

        var activeSpec = TelemetryData.ComputeWelchSpectrum(active, sampleRate, 8192);
        var idleSpec = TelemetryData.ComputeWelchSpectrum(withIdle, sampleRate, 8192);

        var asdActive = BandRmsAsd(activeSpec, 2.0, 12.0);
        var asdWithIdle = BandRmsAsd(idleSpec, 2.0, 12.0);
        var diffDb = Math.Abs(20.0 * Math.Log10(asdWithIdle / asdActive));

        Assert.True(diffDb < 0.8, $"Idle stretch diluted ASD by {diffDb:F2} dB");
    }

    [Fact]
    public void FindDominantPeak_MonotonicSpectra_ReturnNaNInsteadOfBoundaryPinning()
    {
        const double dF = 860.0 / 8192.0;
        var freqs = Enumerable.Range(0, 150).Select(k => k * dF).ToArray();

        // Strictly rising velocity spectrum (overdamped / high-frequency slope): vel ∝ f ⇒ amp = const.
        var risingAmps = freqs.Select(f => f > 0 ? 5.0 : 0.0).ToArray();
        var (riseF, _) = TelemetryData.FindDominantPeak(new TravelSpectrum(freqs, risingAmps), 1.8, 3.5);
        Assert.True(double.IsNaN(riseF), $"Expected NaN for monotonic rising spectrum, got {riseF:F2} Hz");

        // Strictly falling velocity spectrum: vel ∝ 1/f ⇒ amp ∝ 1/f².
        var fallingAmps = freqs.Select(f => f > 0 ? 10.0 / (f * f) : 0.0).ToArray();
        var (fallF, _) = TelemetryData.FindDominantPeak(new TravelSpectrum(freqs, fallingAmps), 1.8, 3.5);
        Assert.True(double.IsNaN(fallF), $"Expected NaN for monotonic falling spectrum, got {fallF:F2} Hz");
    }

    [Fact]
    public void FindDominantPeak_BroadNoisyResonance_RecoversPeakWithinTolerance()
    {
        const double dF = 860.0 / 8192.0;
        var freqs = Enumerable.Range(0, 160).Select(k => k * dF).ToArray();
        var rng = new Random(123);

        // Damped SDOF velocity resonance peaking around 2.65 Hz with realistic ±1.5 dB bin jitter.
        const double fn = 2.40;
        const double zeta = 0.42;
        var amps = new double[freqs.Length];
        for (int k = 1; k < freqs.Length; k++)
        {
            double f = freqs[k];
            double r = f / fn;
            double hx = (r * r) / Math.Sqrt((1 - r * r) * (1 - r * r) + (2 * zeta * r) * (2 * zeta * r));
            double cleanAmp = 30.0 * hx * Math.Pow(f, -1.5);
            double jitterDb = (rng.NextDouble() * 2.0 - 1.0) * 1.5;
            amps[k] = cleanAmp * Math.Pow(10.0, jitterDb / 20.0);
        }

        var (peakF, peakA) = TelemetryData.FindDominantPeak(new TravelSpectrum(freqs, amps), 1.8, 3.5);

        Assert.False(double.IsNaN(peakF));
        Assert.True(peakA > 0);
        Assert.InRange(peakF, 2.45, 2.85);
    }

    [Fact]
    public void EigenfrequencyBands_MatchFreqDiffTargetAndCoverAcceptableMarginsPerSide()
    {
        foreach (var d in new Discipline?[] { Discipline.XC, Discipline.Trail, Discipline.Enduro, Discipline.Downhill, null })
        {
            var (fLo, fHi, rLo, rHi) = TelemetryData.EigenfrequencyTargetBandFor(d);
            double midDiff = Math.Abs(0.5 * (fLo + fHi) - 0.5 * (rLo + rHi));
            Assert.True(midDiff <= 0.40 + 1e-9,
                $"Discipline {d}: target midpoint diff {midDiff:F2} Hz exceeds 0.40 Hz FreqDiff green target.");

            var (fMin, fMax) = TelemetryData.BodyResonancePeakBandFor(d, SuspensionType.Front);
            var (rMin, rMax) = TelemetryData.BodyResonancePeakBandFor(d, SuspensionType.Rear);
            Assert.True(fMin <= fLo - 0.5 && fMax >= fHi + 0.5);
            Assert.True(rMin <= rLo - 0.5 && rMax >= rHi + 0.5);
            Assert.True(rMax < fMax, "Rear search ceiling should stay below front search ceiling.");
        }

        // Downhill rear search reaches below 1.6 Hz so soft DH rear setups are not clipped.
        var (dhRearMin, _) = TelemetryData.BodyResonancePeakBandFor(Discipline.Downhill, SuspensionType.Rear);
        Assert.True(dhRearMin <= 1.3);
    }

    [Fact]
    public void CalculateBalanceMetrics_EqualVelocityPeaksAtDifferentFrequencies_GiveBalancedPeakAmpRatio()
    {
        // Front resonates at 2.8 Hz, rear resonates at 2.2 Hz, both as damped constant-Q (ζ = 0.35)
        // oscillators with equal peak VELOCITY ASD. PeakAmplitudeRatio should be near 0 (not
        // penalized by 1/f as when comparing travel amplitude directly).
        const int sampleRate = 200;
        const int n = sampleRate * 40;
        const double fFront = 2.8;
        const double fRear = 2.2;
        const double zeta = 0.35;

        static double[] SynthesizeDampedResponse(int len, int fs, double fn, double z)
        {
            // Drive a 2nd-order SDOF resonator (biquad / Euler-RK2) with broadband noise scaled
            // to produce equal velocity PSD peak height regardless of fn (velocity PSD peak scales
            // with input^2 / (z^2 * fn^2), so drive displacement noise scaled by 1/sqrt(fn) for
            // constant-Q velocity-PSD invariance; normalize directly via exact theoretical gain).
            var rng = new Random(99);
            double dt = 1.0 / fs;
            double wn = 2.0 * Math.PI * fn;
            double x = 0, v = 0;
            var travel = new double[len];
            // White acceleration input scaled by wn gives equal peak velocity ASD across fn
            // (at resonance |H_v(wn)| = 1 / (2·z·wn), so |V(wn)| = |U| / (2·z·wn) = const).
            double driveScale = 120.0 * wn;
            for (int i = 0; i < len; i++)
            {
                double u = (rng.NextDouble() * 2.0 - 1.0) * driveScale;
                double a = u - 2.0 * z * wn * v - wn * wn * x;
                v += a * dt;
                x += v * dt;
                travel[i] = 50.0 + x;
            }
            return travel;
        }

        var front = SynthesizeDampedResponse(n, sampleRate, fFront, zeta);
        var rear = SynthesizeDampedResponse(n, sampleRate, fRear, zeta);

        var data = new TelemetryData
        {
            SampleRate = sampleRate,
            Linkage = CreateLinearLinkage(160.0, 60.0),
            Front = new Suspension
            {
                Present = true,
                Travel = front,
                Velocity = new double[n],
                Strokes = new Strokes { Compressions = [], Rebounds = [], Idlings = [] }
            },
            Rear = new Suspension
            {
                Present = true,
                Travel = rear,
                Velocity = new double[n],
                Strokes = new Strokes { Compressions = [], Rebounds = [], Idlings = [] }
            }
        };

        var m = data.CalculateBalanceMetrics(Discipline.Enduro);
        Assert.NotNull(m.FrontPeakFrequencyHz);
        Assert.NotNull(m.RearPeakFrequencyHz);
        Assert.InRange(m.FrontPeakFrequencyHz!.Value, fFront - 0.25, fFront + 0.25);
        Assert.InRange(m.RearPeakFrequencyHz!.Value, fRear - 0.25, fRear + 0.25);
        Assert.NotNull(m.PeakAmplitudeRatio);
        Assert.InRange(m.PeakAmplitudeRatio!.Value, -0.06, 0.06);
    }

    [Fact]
    public void SpectrumPlots_SingleAndThreeSessionCompare_RenderCleanlyWithAsdUnits()
    {
        const int sampleRate = 200;
        const int n = sampleRate * 30;
        TelemetryData MakeSession(double fFront, double fRear)
        {
            var front = new double[n];
            var rear = new double[n];
            for (int i = 0; i < n; i++)
            {
                double t = (double)i / sampleRate;
                front[i] = 45.0 + 10.0 * Math.Sin(2.0 * Math.PI * fFront * t);
                rear[i] = 45.0 + 12.0 * Math.Sin(2.0 * Math.PI * fRear * t);
            }
            return new TelemetryData
            {
                SampleRate = sampleRate,
                Linkage = CreateLinearLinkage(),
                Front = new Suspension { Present = true, Travel = front, Strokes = new Strokes() },
                Rear = new Suspension { Present = true, Travel = rear, Strokes = new Strokes() }
            };
        }

        var s1 = MakeSession(2.60, 2.20);
        var s2 = MakeSession(2.63, 2.23);
        var s3 = MakeSession(2.66, 2.26);

        var velPlot = new Plot();
        new CombinedTravelFftPlot(velPlot, minHz: 1.0, maxHz: 10.0, fitYAxisToData: true,
            topHeadroomDb: 6.0, mode: WheelSpectrumMode.Velocity,
            discipline: Discipline.Enduro, useDisciplinePeakBands: true).LoadTelemetryData(s1);
        var velSvg = velPlot.GetSvgXml(400, 350);
        Assert.Contains("<svg", velSvg);
        Assert.Contains("mm/s/√Hz", velSvg);

        var travelPlot = new Plot();
        new CombinedTravelFftPlot(travelPlot, minHz: 1.0, maxHz: 10.0, fitYAxisToData: true,
            topHeadroomDb: 5.0).LoadTelemetryData(s1);
        var travelSvg = travelPlot.GetSvgXml(400, 350);
        Assert.Contains("<svg", travelSvg);
        Assert.Contains("mm/√Hz", travelSvg);

        var comparePlot = new Plot();
        var cmp = new CompareSpectrumPlot(comparePlot, SuspensionType.Front,
            minHz: 1.0, maxHz: 10.0, topHeadroomDb: 6.0, mode: WheelSpectrumMode.Velocity,
            disciplines: new Dictionary<TelemetryData, Discipline?>
            {
                [s1] = Discipline.Enduro,
                [s2] = Discipline.Enduro,
                [s3] = Discipline.Enduro,
            });
        cmp.LoadMultipleSessions([
            (s1, Color.FromHex("#3288bd"), LinePattern.Solid, "Run 1"),
            (s2, Color.FromHex("#e0b83a"), LinePattern.Solid, "Run 2"),
            (s3, Color.FromHex("#e06a55"), LinePattern.Solid, "Run 3"),
        ]);
        var cmpSvg = comparePlot.GetSvgXml(400, 350);
        Assert.Contains("<svg", cmpSvg);
        Assert.Contains("mm/s/√Hz", cmpSvg);
        Assert.Contains("Run 1", cmpSvg);
        Assert.Contains("Run 3", cmpSvg);
    }
}
