using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using MathNet.Numerics;
using MathNet.Numerics.Distributions;
using MathNet.Numerics.IntegralTransforms;
using MathNet.Numerics.Statistics;
using MessagePack;
using Generate = ScottPlot.Generate;
using Sufni.Bridge.Models;

#pragma warning disable CS8618

namespace Sufni.Bridge.Models.Telemetry;

[MessagePackObject(keyAsPropertyName: true)]
public class Airtime
{
    public double Start { get; set; }
    public double End { get; set; }
};

[MessagePackObject(keyAsPropertyName: true)]
public class Suspension
{
    public bool Present { get; set; }
    public int ClampedSamples { get; set; }
    public double TravelPerLsb { get; set; }
    public Calibration? Calibration { get; set; }
    public double[] Travel { get; set; }
    public double[] Velocity { get; set; }
    public Strokes Strokes { get; set; }
    public double[] TravelBins { get; set; }
    public double[] VelocityBins { get; set; }
    public double[] FineVelocityBins { get; set; }

    // Raw suspension travel before linkage geometry is applied, populated for both channels.
    // For the rear this is damper travel before the leverage polynomial; for the front it is
    // fork stroke before the head-angle factor. Rear velocity processing uses the
    // finer-quantised damper signal (~2.84 µm/LSB) instead of polynomial-mapped wheel
    // travel (~7 µm/LSB). Older sessions deserialise this as null and reconstruct it
    // from stored wheel travel.
    public double[]? ShockTravel { get; set; }
};

public record HistogramData(List<double> Bins, List<double> Values);
public record StackedHistogramData(List<double> Bins, List<double[]> Values);

public record TravelStatistics(double Max, double Average, int Bottomouts);
public record DetailedTravelStatistics(double Max, double Average, double Median, double P95, int Bottomouts);
public record VelocityPercentileStatistics(double CompressionP95, double ReboundP95);
public record VelocityMedianStatistics(double CompressionMedian, double ReboundMedian);
public record SignalMetrics(double Rms, double Crest);
public record SuspensionSignalMetrics(
    SignalMetrics Velocity,
    SignalMetrics Acceleration,
    SignalMetrics Travel);
public record DetailedTravelHistogramData(
    List<double> TravelMidsMm,
    List<double> TravelMidsPercentage,
    List<double> TimePercentage,
    List<double> BarWidthsMm,
    List<double> BarWidthsPercentage,
    double MaxTravelMm,
    List<double>? BinEdgesMm = null);

public record VelocityStatistics(
    double AverageRebound,
    double MaxRebound,
    double AverageCompression,
    double MaxCompression);

public record ReferenceDistributionData(
    List<double> Y,
    List<double> Pdf,
    double? Beta);

public record VelocityBands(
    double LowSpeedCompression,
    double HighSpeedCompression,
    double LowSpeedRebound,
    double HighSpeedRebound);

public enum SuspensionType
{
    Front,
    Rear
}

public enum BalanceType
{
    Compression,
    Rebound
}

public record PositionVelocityData(double[] Travel, double[] Velocity);

public record BalanceData(
    List<double> FrontTravel,
    List<double> FrontVelocity,
    List<double> FrontTrend,
    List<double> RearTravel,
    List<double> RearVelocity,
    List<double> RearTrend,
    double MeanSignedDeviation);

public record TravelSpectrum(double[] Frequencies, double[] Amplitudes);

public record BalanceMetrics(
    double? FrontSagPct,
    double? RearSagPct,
    double? SagDifferencePp,
    double? FrontP95Pct,
    double? RearP95Pct,
    int? FrontBottomouts,
    int? RearBottomouts,
    double? CompressionVelocityRatio,
    double? ReboundVelocityRatio,
    double? CompressionMsd,
    double? ReboundMsd,
    double? FrontPeakFrequencyHz,
    double? RearPeakFrequencyHz,
    double? FrequencyDifferenceHz,
    double? PeakAmplitudeRatio,
    double? LowEnergyRatioDb,
    double? MidEnergyRatioDb,
    double? WheelEnergyRatioDb,
    double? HighEnergyRatioDb,
    double? LowCoherence,
    double? MidCoherence,
    double? WheelCoherence,
    double? HighCoherence,
    double? FrequencySplitHz,
    double? HeadAngleStaticDeg,
    double? HeadAngleShiftDeg,
    // --- Time-domain pitch attitude (laufzeit-corrected front/rear vertical travel) ---
    double? PitchMeanDeg,            // μ — mean chassis pitch (nose-down positive)
    double? PitchStabilityDeg,       // σ — std-dev of the pitch attitude over time
    double? PitchModeEnergyFraction, // B-index — ∫Spp / ∫(Spp+Shh) over the body band
    double? GoutAsymmetryPct,        // % of paired G-out events with |front%−rear%| > 25 pp
    int? GoutEventCount,             // N paired G-out events — gates the asymmetry headline at small N
    double? MaxFrontTravelMm,        // geometry passthrough for the μ expected band
    double? MaxRearTravelMm,
    double? WheelbaseMm,
    // Rear damper dynamic sag in % of SHOCK STROKE — distinct from rear WHEEL sag because wheel
    // travel is a non-linear function of shock stroke (the leverage curve).
    double? DamperSagPct,
    double? FrontVelocityShapeBeta,   // generalized-normal shape of the wheel velocity distribution
    double? RearVelocityShapeBeta,
    double? MaxRearStrokeMm = null,   // shock stroke; with ShockWheelCoeffs maps damper sag % to wheel sag %
    double[]? ShockWheelCoeffs = null, // intercept-free cubic shock-to-wheel fit
    double? FrontReboundCompressionP95Ratio = null,
    double? RearReboundCompressionP95Ratio = null,
    double? FrontTravelP95MedianRatio = null,
    double? RearTravelP95MedianRatio = null,
    double? CoherenceNoiseLevel = null, // 95 % uncorrelated γ² floor (Kish-Welch n_d)
    bool? ModalDeLagged = null);        // true when τ was determinable for the modal split

[MessagePackObject(keyAsPropertyName: true)]
public class TelemetryData
{
    public const int TravelBinsForVelocityHistogram = 10;

    // Increment when velocity processing parameters change (e.g. smoother lambda).
    // Blobs with a lower version are automatically re-processed from Travel arrays on load.
    public const int CurrentProcessingVersion = 31;

    #region Public properties

    public string Name { get; set; }
    public int Version { get; set; }
    public int ProcessingVersion { get; set; }
    public int SampleRate { get; set; }
    public int Timestamp { get; set; }
    public int FrontDropouts { get; set; }
    public int RearDropouts { get; set; }
    public Suspension Front { get; set; }
    public Suspension Rear { get; set; }
    public Linkage Linkage { get; set; }
    public Airtime[] Airtimes { get; set; }

    #endregion

    #region Constructors

    public TelemetryData() { }

    public TelemetryData(string name, int version, int sampleRate, int timestamp,
        Calibration? frontCal, Calibration? rearCal, Linkage linkage)
    {
        Name = name;
        Version = version;
        SampleRate = sampleRate;
        Timestamp = timestamp;
        Linkage = linkage;

        Front = new Suspension
        {
            Calibration = frontCal,
            Strokes = new Strokes()
        };

        Rear = new Suspension
        {
            Calibration = rearCal,
            Strokes = new Strokes()
        };
    }

    #endregion

    #region Private helpers for ProcessRecording

    private static double DeriveTravelPerLsb(ushort[] samples, Calibration calibration, double fallback)
    {
        var sorted = (ushort[])samples.Clone();
        Array.Sort(sorted);
        var reference = (double)sorted[(sorted.Length - 1) / 2];
        var atReference = calibration.Evaluate(reference);
        var atNextCode = calibration.Evaluate(reference + 1.0);
        var derived = Math.Abs(atNextCode - atReference);
        return double.IsFinite(derived) && derived > 0 && derived <= 0.5 ? derived : fallback;
    }

    private static double[] Linspace(double min, double max, int num)
    {
        if (num <= 0) return [];
        if (num == 1) return [min];

        var step = (max - min) / (num - 1);
        var bins = new double[num];

        for (var i = 0; i < num; i++)
        {
            bins[i] = min + step * i;
        }
        // Pin exact upper endpoint so floating-point accumulation (step * (num - 1) < max by 1 ULP)
        // never pushes samples clamped to max past bins[^1].
        bins[^1] = max;

        return bins;
    }

    internal static int[] Digitize(double[] data, double[] bins)
    {
        var inds = new int[data.Length];
        if (bins.Length < 2) return inds;

        var maxBin = bins.Length - 2;
        var zeroToggle = false;
        for (var k = 0; k < data.Length; k++)
        {
            var x = data[k];
            var idx = Array.BinarySearch(bins, x);
            int bin;
            if (idx < 0)
            {
                // Strictly inside (bins[~idx - 1], bins[~idx]) or outside the bin range.
                bin = (~idx) - 1;
            }
            else if (x == 0.0 && idx > 0 && idx < bins.Length - 1)
            {
                // Exact 0 sitting on an interior velocity edge: split evenly between
                // [-step, 0] and [0, +step] so zeros do not systematically inflate positive bins.
                bin = zeroToggle ? idx : idx - 1;
                zeroToggle = !zeroToggle;
            }
            else if (x < 0.0 && idx > 0)
            {
                // Mirror-symmetric edge placement for negative velocities (-100 → [-200, -100]).
                bin = idx - 1;
            }
            else
            {
                bin = idx;
            }

            inds[k] = Math.Clamp(bin, 0, maxBin);
        }
        return inds;
    }

    private static bool CoveredByAirtime(List<Airtime> airtimes, Stroke stroke, int sampleRate)
    {
        var start = stroke.Start / (double)sampleRate;
        var end = stroke.End / (double)sampleRate;
        return airtimes.Any(a => start < a.End && end > a.Start);
    }

    /// <summary>
    /// Whether a suspension element hung motionless near its top-out for a long enough unbroken
    /// stretch of a stroke to have been unloaded — i.e. off the ground. Evaluated on either
    /// element over the same sample range, so a front candidate can be tested against what the
    /// rear was doing at the same moment.
    /// </summary>
    private static bool RestsAtTopOut(
        double[] travel, double[] velocity, Stroke stroke, double topOut, double maxTravel)
    {
        var requiredConsecutiveSamples = Math.Max(
            1, (int)((stroke.End - stroke.Start + 1) * Parameters.AirtimeSettleFraction));

        var consecutiveSettledSamples = 0;
        for (var i = stroke.Start; i <= stroke.End; i++)
        {
            if (Strokes.IsSettledSample(travel[i], velocity[i], topOut, maxTravel))
            {
                if (++consecutiveSettledSamples >= requiredConsecutiveSamples) return true;
            }
            else
            {
                consecutiveSettledSamples = 0;
            }
        }

        return false;
    }

    private void CalculateAirTimes()
    {
        var airtimes = new List<Airtime>();

        // AirCandidates/TopOut are not serialized — they only exist after stroke
        // categorization ran in this pass. A side whose reprocessing was skipped
        // (e.g. unusable linkage polynomial) keeps its stored data but cannot take
        // part in airtime detection.
        var frontAir = Front.Present ? Front.Strokes?.AirCandidates : null;
        var rearAir = Rear.Present ? Rear.Strokes?.AirCandidates : null;

        // Travel is measured above each element's own top-out position, so a shock that reads
        // 6 mm when fully extended doesn't spend most of its plausibility budget before the bike
        // has even left the ground.
        var frontTopOut = frontAir is not null ? Front.Strokes!.TopOut : 0;
        var rearTopOut = rearAir is not null ? Rear.Strokes!.TopOut : 0;

        if (frontAir is not null && rearAir is not null)
        {
            foreach (var f in frontAir)
            {
                if (!f.AirCandidate) continue;
                foreach (var r in rearAir)
                {
                    if (!r.AirCandidate || !f.Overlaps(r)) continue;
                    f.AirCandidate = false;
                    r.AirCandidate = false;

                    // True dual-wheel flight begins once the second wheel leaves the takeoff lip
                    // (Max of starts) and ends when the first wheel touches down (Min of ends).
                    // f.Overlaps(r) already guarantees Max(Start) < Min(End).
                    var at = new Airtime
                    {
                        Start = Math.Max(f.Start, r.Start) / (double)SampleRate,
                        End = Math.Min(f.End, r.End) / (double)SampleRate
                    };
                    airtimes.Add(at);
                    break;
                }
            }

            // Both ends must have come to rest at their own top-out — checked per side, not on the
            // average of the two. Averaging lets a topped-out fork mask a loaded shock, so a
            // manual or a front wheel lifted over a lip (fork pinned at 0.5 mm while the shock
            // bounces around 20 mm) reads as an airtime.
            bool BothEndsAtRest(Stroke stroke) =>
                RestsAtTopOut(Front.Travel, Front.Velocity, stroke, frontTopOut, Linkage.MaxFrontTravel) &&
                RestsAtTopOut(Rear.Travel, Rear.Velocity, stroke, rearTopOut, Linkage.MaxRearTravel);

            // Candidates the overlap pass above could not pair up still describe a real jump if
            // the other end of the bike had come to rest at its top-out too — that is what these
            // two loops recover. A leftover front and a leftover rear candidate can be the two
            // halves of one such jump, though, so anything already covered is skipped rather than
            // reported a second time.
            foreach (var f in frontAir)
            {
                if (!f.AirCandidate || CoveredByAirtime(airtimes, f, SampleRate)) continue;
                if (!BothEndsAtRest(f)) continue;

                var at = new Airtime
                {
                    Start = f.Start / (double)SampleRate,
                    End = f.End / (double)SampleRate
                };
                airtimes.Add(at);
            }

            foreach (var r in rearAir)
            {
                if (!r.AirCandidate || CoveredByAirtime(airtimes, r, SampleRate)) continue;
                if (!BothEndsAtRest(r)) continue;

                var at = new Airtime
                {
                    Start = r.Start / (double)SampleRate,
                    End = r.End / (double)SampleRate
                };
                airtimes.Add(at);
            }
        }
        else if (frontAir is not null)
        {
            // Single-sensor setup: no other side to overlap-match against, so guard against
            // false positives (e.g. the bike being picked up/carried) with the same settled-travel
            // plausibility check the dual-sensor path applies, evaluated one-sided.
            foreach (var f in frontAir)
            {
                if (!f.AirCandidate) continue;
                if (!RestsAtTopOut(Front.Travel, Front.Velocity, f, frontTopOut,
                        Linkage.MaxFrontTravel)) continue;

                var at = new Airtime
                {
                    Start = f.Start / (double)SampleRate,
                    End = f.End / (double)SampleRate
                };
                airtimes.Add(at);
            }
        }
        else if (rearAir is not null)
        {
            foreach (var r in rearAir)
            {
                if (!r.AirCandidate) continue;
                if (!RestsAtTopOut(Rear.Travel, Rear.Velocity, r, rearTopOut,
                        Linkage.MaxRearTravel)) continue;

                var at = new Airtime
                {
                    Start = r.Start / (double)SampleRate,
                    End = r.End / (double)SampleRate
                };
                airtimes.Add(at);
            }
        }

        Airtimes = [.. airtimes];
    }

    /// <summary>
    /// Smooths the rear shock-travel signal with WH (where ADS1115 quantisation is ~2.84 µm/LSB
    /// for an ELPM75 versus ~7 µm/LSB after the leverage polynomial), then maps the smoothed shock
    /// signal through the polynomial to obtain wheel travel for differentiation. Compared to
    /// smoothing already-mapped wheel travel, this gives the WH filter ~2.5× finer input
    /// resolution, which shortens the LSB plateaus that cause the v≈0 horizontal artefacts.
    /// Isolated one-sample spikes are repaired first, because the smoother would otherwise
    /// spread them into a multi-sample velocity artefact. The result is deliberately NOT clamped
    /// to [0, MaxRearTravel]: clamping before differentiation flattens the signal at top-out and
    /// bottom-out and so cuts the velocity exactly where the stroke ends.
    /// </summary>
    private double[] SmoothedRearWheelTravel(
        double[] shockTravel, double travelPerLsb, WhittakerHendersonSmoother smoother) =>
        SmoothedRearWheelTravelFromRepaired(RepairedShockTravel(shockTravel, travelPerLsb), smoother);

    private double[] SmoothedRearWheelTravelFromRepaired(
        double[] repairedShock, WhittakerHendersonSmoother smoother)
    {
        var smoothedShock = smoother.Smooth(repairedShock);
        var n = smoothedShock.Length;
        var smoothedWheel = new double[n];
        for (var i = 0; i < n; i++)
            smoothedWheel[i] = Linkage.Polynomial.Evaluate(smoothedShock[i]);
        return smoothedWheel;
    }

    private static double[] RepairedShockTravel(double[] shockTravel, double travelPerLsb) =>
        SignalConditioning.RepairIsolatedSpikes(shockTravel,
            Parameters.SpikeRepairThresholdLsb * Parameters.ShockTravelPerLsbOrFallback(travelPerLsb));

    private static double[] RepairedForkStroke(double[] forkStroke, double travelPerLsb) =>
        SignalConditioning.RepairIsolatedSpikes(forkStroke,
            Parameters.SpikeRepairThresholdLsb * Parameters.ForkTravelPerLsbOrFallback(travelPerLsb));

    /// <summary>
    /// Spike-repaired, stroke-clamped rear shock travel for damper-domain analysis (summary stats,
    /// damper SAG, damper phase-portrait, and damper velocity histogram). The persisted
    /// <see cref="Suspension.ShockTravel"/> remains raw so <see cref="CalculateSignalIntegrity"/>
    /// continues to detect genuine ADC contact-loss faults.
    /// </summary>
    internal double[]? GetSanitizedRearShockTravel() =>
        Memo("sanitizedRearShockTravel", () =>
        {
            if (Rear.ShockTravel is not { Length: > 0 } stored)
                return null;

            var maxStroke = Linkage?.MaxRearStroke ?? 0;
            var poly = Linkage?.Polynomial;
            var wheelTravel = Rear.Travel;
            var hasWheelRef = poly is not null && wheelTravel is not null
                && wheelTravel.Length == stored.Length && Linkage is { MaxRearTravel: > 0 };

            var repaired = RepairedShockTravel(stored, Rear.TravelPerLsb);
            var sanitized = new double[stored.Length];
            for (var i = 0; i < stored.Length; i++)
            {
                var raw = stored[i];
                var rep = repaired[i];
                double val;

                if (!double.IsFinite(raw))
                {
                    val = double.IsFinite(rep) ? rep
                        : (hasWheelRef ? Linkage!.WheelToDamperTravel(wheelTravel![i]) : 0.0);
                }
                else if (rep != raw)
                {
                    var outOfBounds = raw < 0.0 || (maxStroke > 0 && raw > maxStroke);
                    var matchesWheelBetter = !hasWheelRef ||
                        Math.Abs(Math.Clamp(poly!.Evaluate(rep), 0.0, Linkage!.MaxRearTravel) - wheelTravel![i])
                        + 1e-3 < Math.Abs(Math.Clamp(poly.Evaluate(raw), 0.0, Linkage.MaxRearTravel) - wheelTravel[i]);
                    val = (outOfBounds || matchesWheelBetter) ? rep : raw;
                }
                else
                {
                    val = raw;
                }

                if (!double.IsFinite(val)) val = 0.0;
                sanitized[i] = maxStroke > 0 ? Math.Clamp(val, 0.0, maxStroke) : Math.Max(0.0, val);
            }

            return sanitized;
        });

    /// <summary>
    /// Front wheel travel for differentiation: spike-repaired fork stroke times the head-angle
    /// factor, NOT clamped to [0, MaxFrontTravel] (see <see cref="SmoothedRearWheelTravel"/>).
    /// Falls back to the stored (clamped) wheel travel when no matching fork stroke exists.
    /// </summary>
    private double[] FrontWheelTravelForVelocity(double[] wheelTravel, double[]? forkStroke, double travelPerLsb)
    {
        var frontCoeff = Math.Sin(Linkage.HeadAngle * Math.PI / 180.0);
        if (forkStroke is null || forkStroke.Length != wheelTravel.Length || !(frontCoeff > 0))
            return wheelTravel;

        var repaired = RepairedForkStroke(forkStroke, travelPerLsb);
        var wheel = new double[repaired.Length];
        for (var i = 0; i < repaired.Length; i++)
            wheel[i] = repaired[i] * frontCoeff;
        return wheel;
    }

    /// <summary>
    /// Reconstructs rear shock travel from previously stored wheel travel via numerical
    /// inversion of the leverage polynomial. Used during Reprocess of older sessions
    /// that were imported before ShockTravel was persisted.
    /// </summary>
    private double[] ReconstructShockTravel(double[] wheelTravel)
    {
        var n = wheelTravel.Length;
        var shock = new double[n];
        for (var i = 0; i < n; i++)
        {
            shock[i] = Linkage.WheelToDamperTravel(wheelTravel[i]);
        }
        return shock;
    }

    private double[]? ReconstructFrontShockTravel(double[] wheelTravel)
    {
        var frontCoeff = Math.Sin(Linkage.HeadAngle * Math.PI / 180.0);
        if (!(frontCoeff > 0)) return null;

        var stroke = new double[wheelTravel.Length];
        for (var i = 0; i < wheelTravel.Length; i++)
            stroke[i] = wheelTravel[i] / frontCoeff;
        return stroke;
    }

    /// <summary>
    /// Reconstructs front fork stroke for sessions imported before it was persisted. This must
    /// be called while <see cref="Linkage"/> is still the linkage that produced the stored
    /// front wheel travel, before replacing it during setup reassignment.
    /// </summary>
    public void EnsureFrontShockTravel()
    {
        if (Front.Present &&
            (Front.ShockTravel is null || Front.ShockTravel.Length != Front.Travel.Length))
        {
            var reconstructed = ReconstructFrontShockTravel(Front.Travel);
            if (reconstructed is not null)
                Front.ShockTravel = reconstructed;
        }
    }

    private static double[] ComputeVelocity(double[] travel, int sampleRate)
    {
        var n = travel.Length;
        var v = new double[n];

        if (n == 0)
            return v;
        if (n == 1)
            return v;

        // Forward at start, 3-tap one sample in, 5-tap interior, 3-tap one before end, backward at end.
        // 5-tap central difference (4th-order accurate): v[i] = (-x[i-2] - 8 x[i-1] + 8 x[i+1] + x[i+2]) / (12 dt).
        // Wider aperture bridges the LSB plateaus that occur during slow motion (< ~6 mm/s),
        // where consecutive samples sit on the same ADC code and the 3-tap derivative would emit zeros.
        v[0] = (travel[1] - travel[0]) * sampleRate;
        if (n >= 3)
            v[1] = (travel[2] - travel[0]) * sampleRate / 2.0;

        for (var i = 2; i < n - 2; i++)
        {
            v[i] = (-travel[i - 2] - 8.0 * travel[i - 1] + 8.0 * travel[i + 1] + travel[i + 2]) * sampleRate / 12.0;
        }

        if (n >= 3)
            v[n - 2] = (travel[n - 1] - travel[n - 3]) * sampleRate / 2.0;
        v[n - 1] = (travel[n - 1] - travel[n - 2]) * sampleRate;

        RejectSingleSampleSpikes(v, sampleRate);
        return v;
    }

    // Backstop only: isolated raw-travel outliers are already repaired before smoothing
    // (SignalConditioning.RepairIsolatedSpikes), because after WH smoothing they are no longer
    // isolated. Reject isolated 1-sample velocity outliers. Taylor expansion of a smooth signal v(t):
    //   v[i] − ½(v[i-1]+v[i+1])  =  −½·dt²·v''(t) + O(dt⁴)
    // For the velocity signal v(t), v''(t) is d²v/dt² = jerk (NOT acceleration — that
    // would be the case for the position signal). So the deviation equals ½·dt²·|jerk|,
    // and exceeding ½·dt²·SpikeJerkLimit means the implied per-sample jerk is non-physical.
    // The local velocity gradient drops out of the Taylor expansion, so legitimate fast
    // transitions pass naturally without any heuristic span-tolerance term.
    private static void RejectSingleSampleSpikes(double[] v, int sampleRate)
    {
        if (v.Length < 3) return;
        var dt = 1.0 / sampleRate;
        var floor = 0.5 * Parameters.SpikeJerkLimit * dt * dt;
        var orig = (double[])v.Clone();
        for (var i = 1; i < v.Length - 1; i++)
        {
            var expected = 0.5 * (orig[i - 1] + orig[i + 1]);
            if (Math.Abs(orig[i] - expected) > floor)
                v[i] = expected;
        }
    }

    private static (double[], int[]) DigitizeVelocity(double[] v, double step)
    {
        if (v.Length == 0 || !(step > 0))
            return ([0.0, step > 0 ? step : 1.0], []);

        // 0 lies on a bin edge — negative and positive velocities get separate bins
        var mn = Math.Floor(v.Min() / step) * step;
        var mx = (Math.Floor(v.Max() / step) + 1) * step;
        var count = Math.Max(1, (int)Math.Round((mx - mn) / step));
        var bins = Linspace(mn, mn + count * step, count + 1);
        var data = Digitize(v, bins);
        return (bins, data);
    }

    #endregion

    #region PSST conversion

    public byte[] ProcessRecording(ushort[] front, ushort[] rear)
    {
        // A setup without a calibration for a channel has no sensor there, whatever the DAQ
        // recorded on it. Drop the channel instead of dereferencing the missing calibration.
        if ((Front.Calibration is null || front.Length == 0) &&
            (Rear.Calibration is null || rear.Length == 0) &&
            (front.Length != 0 || rear.Length != 0))
        {
            throw new Exception("The setup has no calibration for the recorded channels!");
        }
        if (Front.Calibration is null) front = [];
        if (Rear.Calibration is null) rear = [];

        // Evaluate front and rear input arrays
        var fc = front.Length;
        var rc = rear.Length;
        Front.Present = fc != 0;
        Rear.Present = rc != 0;
        if (!Front.Present && !Rear.Present)
        {
            throw new Exception("Front and rear record arrays are empty!");
        }
        if (Front.Present && Rear.Present && fc != rc)
        {
            throw new Exception("Front and rear record counts are not equal!");
        }

        // Create Whittaker-Henderson smoother for velocity smoothing
        var smoother = new WhittakerHendersonSmoother(Parameters.WhOrder, Parameters.WhLambdaFor(SampleRate));

        void ProcessFront()
        {
            using var perfFront = PerfLog.Measure("process/front");
            Front.TravelPerLsb = DeriveTravelPerLsb(front, Front.Calibration!, Parameters.ForkTravelPerLsbFallback);
            Front.Travel = new double[fc];
            Front.ShockTravel = new double[fc];
            Front.ClampedSamples = 0;
            var frontCoeff = Math.Sin(Linkage.HeadAngle * Math.PI / 180.0);

            // A NaN (null delegate / failed evaluation) would propagate through the Cholesky
            // smoother and destroy the entire velocity array. Interpolate across it instead.
            var stroke = Front.ShockTravel;
            for (var i = 0; i < front.Length; i++)
                stroke[i] = Front.Calibration!.Evaluate(front[i]);
            if (!SignalConditioning.FillGapsLinear(stroke))
                throw new Exception("Front calibration produced no valid samples!");

            // Front travel might under/overshoot because of erroneous data acquisition. Errors
            // might occur mid-ride (e.g. broken electrical connection due to vibration), so we
            // don't error out, just cap the stored travel. Errors like these will be obvious on
            // the graphs, and the affected regions can be filtered by hand. The fork stroke is
            // kept unclamped, like the rear shock travel, and velocity is derived from the
            // unclamped wheel travel so top-out does not flatten it.
            var repairedStroke = RepairedForkStroke(stroke, Front.TravelPerLsb);
            var wheel = new double[fc];
            for (var i = 0; i < fc; i++)
            {
                var x = repairedStroke[i] * frontCoeff;
                wheel[i] = x;
                if (x < 0) Front.ClampedSamples++;
                Front.Travel[i] = Math.Min(Math.Max(0, x), Linkage.MaxFrontTravel);
            }

            var tbins = Linspace(0, Linkage.MaxFrontTravel, Parameters.TravelHistBins + 1);
            var dt = Digitize(Front.Travel, tbins);
            Front.TravelBins = tbins;

            var v = ComputeVelocity(smoother.Smooth(wheel), SampleRate);
            Front.Velocity = v;
            var (vbins, dv) = DigitizeVelocity(v, Parameters.VelocityHistStep);
            Front.VelocityBins = vbins;
            var (vbinsFine, dvFine) = DigitizeVelocity(v, Parameters.VelocityHistStepFine);
            Front.FineVelocityBins = vbinsFine;

            var strokes = Strokes.FilterStrokes(v, Front.Travel, Linkage.MaxFrontTravel, SampleRate,
                Parameters.ForkVelocityZeroThreshold(Front.TravelPerLsb, SampleRate));
            Front.Strokes.Categorize(strokes, Front.Travel, v, Linkage.MaxFrontTravel);
            if (Front.Strokes.Compressions.Length == 0 && Front.Strokes.Rebounds.Length == 0)
            {
                Front.Present = false;
            }
            else
            {
                Front.Strokes.Digitize(dt, dv, dvFine);
            }
        }

        void ProcessRear()
        {
            using var perfRear = PerfLog.Measure("process/rear");
            Rear.TravelPerLsb = DeriveTravelPerLsb(rear, Rear.Calibration!, Parameters.ShockTravelPerLsbFallback);
            Rear.Travel = new double[rc];
            Rear.ShockTravel = new double[rc];
            Rear.ClampedSamples = 0;

            // Guard NaN before storing: ShockTravel feeds the Cholesky smoother, where a single
            // NaN would destroy the whole velocity array. Interpolate across it instead.
            var shock = Rear.ShockTravel;
            for (var i = 0; i < rear.Length; i++)
                shock[i] = Rear.Calibration!.Evaluate(rear[i]);
            if (!SignalConditioning.FillGapsLinear(shock))
                throw new Exception("Rear calibration produced no valid samples!");

            // Rear travel might also overshoot the max because of
            //  a) inaccurately measured leverage ratio
            //  b) inaccuracies introduced by polynomial fitting
            // So we just cap the stored travel at calculated maximum.
            var repairedShock = RepairedShockTravel(shock, Rear.TravelPerLsb);
            for (var i = 0; i < rc; i++)
            {
                var x = Linkage.Polynomial.Evaluate(repairedShock[i]);
                if (x < 0) Rear.ClampedSamples++;
                Rear.Travel[i] = Math.Min(Math.Max(0, x), Linkage.MaxRearTravel);
            }

            var tbins = Linspace(0, Linkage.MaxRearTravel, Parameters.TravelHistBins + 1);
            var dt = Digitize(Rear.Travel, tbins);
            Rear.TravelBins = tbins;

            var v = ComputeVelocity(SmoothedRearWheelTravelFromRepaired(repairedShock, smoother), SampleRate);
            Rear.Velocity = v;
            var (vbins, dv) = DigitizeVelocity(v, Parameters.VelocityHistStep);
            Rear.VelocityBins = vbins;
            var (vbinsFine, dvFine) = DigitizeVelocity(v, Parameters.VelocityHistStepFine);
            Rear.FineVelocityBins = vbinsFine;

            var strokes = Strokes.FilterStrokes(v, Rear.Travel, Linkage.MaxRearTravel, SampleRate,
                RearWheelVelocityZeroThreshold(
                    Rear.TravelPerLsb, SampleRate, Linkage, Rear.ShockTravel, Rear.Travel));
            Rear.Strokes.Categorize(strokes, Rear.Travel, v, Linkage.MaxRearTravel);
            if (Rear.Strokes.Compressions.Length == 0 && Rear.Strokes.Rebounds.Length == 0)
            {
                Rear.Present = false;
            }
            else
            {
                Rear.Strokes.Digitize(dt, dv, dvFine);
            }
        }

        if (Front.Present && Rear.Present)
        {
            // The two pipelines are independent: each writes only its own Suspension and
            // locals, the calibrations are separate instances and Linkage is read-only.
            // Factor the shared smoothing matrix once (fc == rc is enforced above), then
            // run both sides concurrently; airtime detection joins afterwards.
            smoother.EnsurePrepared(fc);
            try
            {
                Parallel.Invoke(ProcessFront, ProcessRear);
            }
            catch (AggregateException ae) when (ae.InnerExceptions.Count > 0)
            {
                // Surface the pipeline's own exception (its message is shown in the import UI).
                throw ae.InnerExceptions[0];
            }
        }
        else if (Front.Present)
        {
            ProcessFront();
        }
        else if (Rear.Present)
        {
            ProcessRear();
        }

        using (PerfLog.Measure("process/airtimes")) { CalculateAirTimes(); }
        ProcessingVersion = CurrentProcessingVersion;

        var sw = Stopwatch.StartNew();
        var psst = MessagePackSerializer.Serialize(this);
        PerfLog.Log("process/serialize", sw.Elapsed.TotalMilliseconds);
        return psst;
    }

    /// <summary>
    /// Re-derives Velocity, Strokes, VelocityBins from the stored Travel arrays
    /// using current smoother parameters. Called when ProcessingVersion is outdated.
    /// Returns the updated serialized blob.
    /// </summary>
    public byte[] ReprocessVelocity()
    {
        var smoother = new WhittakerHendersonSmoother(Parameters.WhOrder, Parameters.WhLambdaFor(SampleRate));
        var canProcessRear = Rear.Present && Linkage.MaxRearTravel > 0;

        void ReprocessFront()
        {
            EnsureFrontShockTravel();

            // A missing or invalid front geometry must not flatten previously stored travel.
            // Leave it untouched while still refreshing the derived front data below.
            var frontCoeff = Math.Sin(Linkage.HeadAngle * Math.PI / 180.0);
            double[] wheelForVelocity;
            if (Linkage.MaxFrontTravel > 0 && frontCoeff > 0 &&
                Front.ShockTravel is not null && Front.ShockTravel.Length == Front.Travel.Length)
            {
                var repairedStroke = RepairedForkStroke(Front.ShockTravel, Front.TravelPerLsb);
                wheelForVelocity = new double[repairedStroke.Length];
                for (var i = 0; i < repairedStroke.Length; i++)
                {
                    var x = repairedStroke[i] * frontCoeff;
                    wheelForVelocity[i] = x;
                    Front.Travel[i] = Math.Clamp(x, 0, Linkage.MaxFrontTravel);
                }
            }
            else
            {
                wheelForVelocity = FrontWheelTravelForVelocity(Front.Travel, Front.ShockTravel, Front.TravelPerLsb);
            }

            var tbins = Linspace(0, Linkage.MaxFrontTravel, Parameters.TravelHistBins + 1);
            var dt = Digitize(Front.Travel, tbins);
            Front.TravelBins = tbins;

            var v = ComputeVelocity(smoother.Smooth(wheelForVelocity), SampleRate);
            Front.Velocity = v;
            var (vbins, dv) = DigitizeVelocity(v, Parameters.VelocityHistStep);
            Front.VelocityBins = vbins;
            var (vbinsFine, dvFine) = DigitizeVelocity(v, Parameters.VelocityHistStepFine);
            Front.FineVelocityBins = vbinsFine;

            Front.Strokes = new Strokes();
            var strokes = Strokes.FilterStrokes(v, Front.Travel, Linkage.MaxFrontTravel, SampleRate,
                Parameters.ForkVelocityZeroThreshold(Front.TravelPerLsb, SampleRate));
            Front.Strokes.Categorize(strokes, Front.Travel, v, Linkage.MaxFrontTravel);
            if (Front.Strokes.Compressions.Length == 0 && Front.Strokes.Rebounds.Length == 0)
                Front.Present = false;
            else
                Front.Strokes.Digitize(dt, dv, dvFine);
        }

        // A linkage whose leverage curve didn't survive serialization degrades to the
        // no-op zero polynomial (MaxRearTravel == 0). Re-baking against it would peg
        // ShockTravel at MaxRearStroke and flatten Travel to 0 — permanently destroying
        // the rear channel once the blob is written back. Leave the stored rear data
        // untouched instead; the caller is expected to rehydrate the linkage from the
        // database before invoking this migration.
        void ReprocessRear()
        {
            // Sessions imported before ShockTravel was persisted reconstruct it from the
            // stored wheel travel via numerical inversion of the polynomial. After Reprocess
            // the array is cached so subsequent loads skip the reconstruction cost.
            if (Rear.ShockTravel is null || Rear.ShockTravel.Length != Rear.Travel.Length)
                Rear.ShockTravel = ReconstructShockTravel(Rear.Travel);

            // Re-bake wheel travel from shock travel through the current shock→wheel
            // polynomial, so the corrected intercept-free fit propagates to existing
            // sessions (mirrors the bake in ProcessRecording).
            var maxRear = Linkage.MaxRearTravel;
            var repairedShock = RepairedShockTravel(Rear.ShockTravel, Rear.TravelPerLsb);
            for (var i = 0; i < repairedShock.Length; i++)
                Rear.Travel[i] = Math.Clamp(Linkage.Polynomial.Evaluate(repairedShock[i]), 0, maxRear);

            var tbins = Linspace(0, Linkage.MaxRearTravel, Parameters.TravelHistBins + 1);
            var dt = Digitize(Rear.Travel, tbins);
            Rear.TravelBins = tbins;

            var v = ComputeVelocity(SmoothedRearWheelTravelFromRepaired(repairedShock, smoother), SampleRate);
            Rear.Velocity = v;
            var (vbins, dv) = DigitizeVelocity(v, Parameters.VelocityHistStep);
            Rear.VelocityBins = vbins;
            var (vbinsFine, dvFine) = DigitizeVelocity(v, Parameters.VelocityHistStepFine);
            Rear.FineVelocityBins = vbinsFine;

            Rear.Strokes = new Strokes();
            var strokes = Strokes.FilterStrokes(v, Rear.Travel, Linkage.MaxRearTravel, SampleRate,
                RearWheelVelocityZeroThreshold(
                    Rear.TravelPerLsb, SampleRate, Linkage, Rear.ShockTravel, Rear.Travel));
            Rear.Strokes.Categorize(strokes, Rear.Travel, v, Linkage.MaxRearTravel);
            if (Rear.Strokes.Compressions.Length == 0 && Rear.Strokes.Rebounds.Length == 0)
                Rear.Present = false;
            else
                Rear.Strokes.Digitize(dt, dv, dvFine);
        }

        if (Front.Present && canProcessRear && Front.Travel.Length == Rear.Travel.Length)
        {
            smoother.EnsurePrepared(Front.Travel.Length);
            Parallel.Invoke(ReprocessFront, ReprocessRear);
        }
        else
        {
            if (Front.Present) ReprocessFront();
            if (canProcessRear) ReprocessRear();
        }

        CalculateAirTimes();
        ProcessingVersion = CurrentProcessingVersion;

        return MessagePackSerializer.Serialize(this);
    }

    #endregion

    /// <summary>
    /// Concatenates travel arrays from multiple sessions with a linear ramp between each pair.
    /// Without the ramp, a step discontinuity in travel (e.g. 50mm → 5mm) produces a massive
    /// velocity spike when differentiated, corrupting stroke statistics.
    /// </summary>
    private static double[] ConcatenateTravelWithTransitions(
        List<double[]> travelArrays, int sampleRate, out List<(int Start, int End)> segments)
    {
        // Transition duration: 0.5s — long enough that even a full-travel ramp
        // stays within normal velocity range (e.g. 200mm / 0.5s = 400 mm/s)
        var transitionSamples = sampleRate / 2;
        var result = new List<double>(travelArrays.Sum(a => a.Length) + transitionSamples * (travelArrays.Count - 1));
        segments = new List<(int Start, int End)>(travelArrays.Count);

        for (var s = 0; s < travelArrays.Count; s++)
        {
            if (s > 0)
            {
                var from = result[^1];
                var to = travelArrays[s][0];
                for (var i = 1; i <= transitionSamples; i++)
                    result.Add(from + (to - from) * i / transitionSamples);
            }

            // Record the [start, end) span of this real session's samples in the
            // combined array so stroke detection can skip the synthetic ramps.
            var start = result.Count;
            result.AddRange(travelArrays[s]);
            segments.Add((start, result.Count));
        }

        return result.ToArray();
    }

    /// <summary>
    /// Runs stroke detection per real-session segment (skipping the synthetic transition
    /// ramps inserted between sessions) and remaps the resulting stroke indices back to the
    /// combined array. Keeping strokes from ever spanning a ramp removes the ramp samples
    /// from every (stroke-based) statistic without touching the global time-series arrays.
    /// </summary>
    private static Stroke[] FilterStrokesSegmented(
        double[] velocity, double[] travel, double maxTravel, int sampleRate, double velocityZeroThreshold,
        List<(int Start, int End)> segments)
    {
        var strokes = new List<Stroke>();
        foreach (var (start, end) in segments)
        {
            if (end <= start) continue;

            var segStrokes = Strokes.FilterStrokes(
                velocity[start..end], travel[start..end], maxTravel, sampleRate, velocityZeroThreshold);

            foreach (var st in segStrokes)
            {
                // Slice-local indices → global combined-array indices. Stat/Length/
                // Duration were already computed value-based from the slice, so only
                // Start/End need shifting; the later Digitize() then slices the global
                // digitized arrays with these global indices.
                st.Start += start;
                st.End += start;
                strokes.Add(st);
            }
        }

        return [.. strokes];
    }

    /// <summary>
    /// Creates an in-memory copy of this TelemetryData with travel arrays sliced to [startSample..endSample].
    /// Velocity, Strokes, Bins are fully recomputed on the cropped travel.
    /// The original is not modified and nothing is persisted.
    /// </summary>
    public TelemetryData CreateCroppedCopy(int startSample, int endSample)
    {
        var cropped = new TelemetryData
        {
            Name = Name,
            Version = Version,
            SampleRate = SampleRate,
            Timestamp = Timestamp,
            FrontDropouts = 0,
            RearDropouts = 0,
            Linkage = Linkage,
            Front = new Suspension { Present = Front.Present, ClampedSamples = 0, TravelPerLsb = Front.TravelPerLsb, Calibration = Front.Calibration, Strokes = new Strokes() },
            Rear  = new Suspension { Present = Rear.Present, ClampedSamples = 0, TravelPerLsb = Rear.TravelPerLsb, Calibration = Rear.Calibration, Strokes = new Strokes() }
        };

        var smoother = new WhittakerHendersonSmoother(Parameters.WhOrder, Parameters.WhLambdaFor(SampleRate));

        if (Front.Present && Front.Travel.Length > 0)
        {
            var s = Math.Max(0, Math.Min(startSample, Front.Travel.Length - 1));
            var e = Math.Max(s + 1, Math.Min(endSample, Front.Travel.Length));
            var isFullSlice = s == 0 && e == Front.Travel.Length;
            cropped.Front.Travel = Front.Travel[s..e];
            // Per-sample raw dropout positions are not stored in PSST; preserve the count only
            // when the slice spans the entire recording so cropped-out faults are not misreported.
            cropped.FrontDropouts = isFullSlice ? FrontDropouts : 0;

            var hasStoredShock = Front.ShockTravel is { Length: > 0 } && Front.ShockTravel.Length == Front.Travel.Length;
            cropped.Front.ShockTravel = hasStoredShock
                ? Front.ShockTravel![s..e]
                : ReconstructFrontShockTravel(cropped.Front.Travel);

            var tbins = Linspace(0, Linkage.MaxFrontTravel, Parameters.TravelHistBins + 1);
            var dt = Digitize(cropped.Front.Travel, tbins);
            cropped.Front.TravelBins = tbins;

            var frontWheel = FrontWheelTravelForVelocity(
                cropped.Front.Travel, cropped.Front.ShockTravel, cropped.Front.TravelPerLsb);
            if (hasStoredShock)
            {
                var clampedCount = 0;
                for (var i = 0; i < frontWheel.Length; i++)
                    if (frontWheel[i] < 0) clampedCount++;
                cropped.Front.ClampedSamples = clampedCount;
            }
            else
            {
                cropped.Front.ClampedSamples = isFullSlice ? Front.ClampedSamples : 0;
            }

            var v = ComputeVelocity(smoother.Smooth(frontWheel), SampleRate);
            cropped.Front.Velocity = v;
            var (vbins, dv) = DigitizeVelocity(v, Parameters.VelocityHistStep);
            cropped.Front.VelocityBins = vbins;
            var (vbinsFine, dvFine) = DigitizeVelocity(v, Parameters.VelocityHistStepFine);
            cropped.Front.FineVelocityBins = vbinsFine;

            var strokes = Strokes.FilterStrokes(v, cropped.Front.Travel, Linkage.MaxFrontTravel, SampleRate,
                Parameters.ForkVelocityZeroThreshold(cropped.Front.TravelPerLsb, SampleRate));
            cropped.Front.Strokes.Categorize(strokes, cropped.Front.Travel, v, Linkage.MaxFrontTravel);
            if (cropped.Front.Strokes.Compressions.Length == 0 && cropped.Front.Strokes.Rebounds.Length == 0)
                cropped.Front.Present = false;
            else
                cropped.Front.Strokes.Digitize(dt, dv, dvFine);
        }

        if (Rear.Present && Rear.Travel.Length > 0)
        {
            var s = Math.Max(0, Math.Min(startSample, Rear.Travel.Length - 1));
            var e = Math.Max(s + 1, Math.Min(endSample, Rear.Travel.Length));
            var isFullSlice = s == 0 && e == Rear.Travel.Length;
            cropped.Rear.Travel = Rear.Travel[s..e];
            cropped.RearDropouts = isFullSlice ? RearDropouts : 0;

            // Slice (or reconstruct) ShockTravel to the same window so the smoother sees
            // the finer-quantised shock signal instead of polynomial-mapped wheel travel.
            var hasStoredShock = Rear.ShockTravel is { Length: > 0 } && Rear.ShockTravel.Length == Rear.Travel.Length;
            cropped.Rear.ShockTravel = hasStoredShock
                ? Rear.ShockTravel![s..e]
                : ReconstructShockTravel(cropped.Rear.Travel);

            var tbins = Linspace(0, Linkage.MaxRearTravel, Parameters.TravelHistBins + 1);
            var dt = Digitize(cropped.Rear.Travel, tbins);
            cropped.Rear.TravelBins = tbins;

            var repairedShock = RepairedShockTravel(cropped.Rear.ShockTravel, cropped.Rear.TravelPerLsb);
            if (hasStoredShock)
            {
                var clampedCount = 0;
                for (var i = 0; i < repairedShock.Length; i++)
                    if (Linkage.Polynomial.Evaluate(repairedShock[i]) < 0) clampedCount++;
                cropped.Rear.ClampedSamples = clampedCount;
            }
            else
            {
                cropped.Rear.ClampedSamples = isFullSlice ? Rear.ClampedSamples : 0;
            }

            var v = ComputeVelocity(SmoothedRearWheelTravelFromRepaired(repairedShock, smoother), SampleRate);
            cropped.Rear.Velocity = v;
            var (vbins, dv) = DigitizeVelocity(v, Parameters.VelocityHistStep);
            cropped.Rear.VelocityBins = vbins;
            var (vbinsFine, dvFine) = DigitizeVelocity(v, Parameters.VelocityHistStepFine);
            cropped.Rear.FineVelocityBins = vbinsFine;

            var strokes = Strokes.FilterStrokes(v, cropped.Rear.Travel, Linkage.MaxRearTravel, SampleRate,
                RearWheelVelocityZeroThreshold(
                    cropped.Rear.TravelPerLsb, SampleRate, Linkage,
                    cropped.Rear.ShockTravel, cropped.Rear.Travel));
            cropped.Rear.Strokes.Categorize(strokes, cropped.Rear.Travel, v, Linkage.MaxRearTravel);
            if (cropped.Rear.Strokes.Compressions.Length == 0 && cropped.Rear.Strokes.Rebounds.Length == 0)
                cropped.Rear.Present = false;
            else
                cropped.Rear.Strokes.Digitize(dt, dv, dvFine);
        }

        cropped.CalculateAirTimes();
        cropped.ProcessingVersion = CurrentProcessingVersion;
        return cropped;
    }

    public static TelemetryData CombineSessions(List<TelemetryData> sessions, string name)
    {
        if (sessions.Count < 2)
            throw new ArgumentException("At least 2 sessions required to combine.");

        // Defensive: concatenation order must follow time, not caller order, to keep
        // the combined timeline and Timestamp = sessions.Min(...) consistent.
        sessions = sessions.OrderBy(s => s.Timestamp).ToList();

        var first = sessions[0];
        foreach (var s in sessions.Skip(1))
        {
            if (s.SampleRate != first.SampleRate)
                throw new InvalidOperationException("All sessions must have the same sample rate.");
            if (Math.Abs(s.Linkage.MaxFrontTravel - first.Linkage.MaxFrontTravel) > 0.01 ||
                Math.Abs(s.Linkage.MaxRearTravel - first.Linkage.MaxRearTravel) > 0.01)
                throw new InvalidOperationException("All sessions must have compatible linkage (same max travel).");
        }

        var hasFront = sessions.All(s => s.Front.Present);
        var hasRear = sessions.All(s => s.Rear.Present);

        var combined = new TelemetryData
        {
            Name = name,
            Version = first.Version,
            SampleRate = first.SampleRate,
            Timestamp = sessions.Min(s => s.Timestamp),
            FrontDropouts = sessions.Sum(s => s.FrontDropouts),
            RearDropouts = sessions.Sum(s => s.RearDropouts),
            Linkage = first.Linkage,
            Front = new Suspension { Present = hasFront, ClampedSamples = sessions.Sum(s => s.Front.ClampedSamples), TravelPerLsb = first.Front.TravelPerLsb, Strokes = new Strokes() },
            Rear = new Suspension { Present = hasRear, ClampedSamples = sessions.Sum(s => s.Rear.ClampedSamples), TravelPerLsb = first.Rear.TravelPerLsb, Strokes = new Strokes() }
        };

        var smoother = new WhittakerHendersonSmoother(Parameters.WhOrder, Parameters.WhLambdaFor(first.SampleRate));

        if (hasFront)
        {
            combined.Front.Travel = ConcatenateTravelWithTransitions(
                sessions.Select(s => s.Front.Travel).ToList(), first.SampleRate, out var frontSegments);
            combined.Front.Calibration = first.Front.Calibration;

            var shockArrays = sessions.Select(s =>
                s.Front.ShockTravel is { Length: > 0 } && s.Front.ShockTravel.Length == s.Front.Travel.Length
                    ? s.Front.ShockTravel
                    : s.ReconstructFrontShockTravel(s.Front.Travel)).ToList();
            if (shockArrays.All(a => a is not null))
            {
                combined.Front.ShockTravel = ConcatenateTravelWithTransitions(
                    shockArrays.Select(a => a!).ToList(), first.SampleRate, out _);
            }

            var tbins = Linspace(0, first.Linkage.MaxFrontTravel, Parameters.TravelHistBins + 1);
            var dt = Digitize(combined.Front.Travel, tbins);
            combined.Front.TravelBins = tbins;

            // Re-derive velocity from combined travel to avoid discontinuities at session boundaries
            var v = ComputeVelocity(smoother.Smooth(combined.FrontWheelTravelForVelocity(
                combined.Front.Travel, combined.Front.ShockTravel, combined.Front.TravelPerLsb)), first.SampleRate);
            combined.Front.Velocity = v;
            var (vbins, dv) = DigitizeVelocity(v, Parameters.VelocityHistStep);
            combined.Front.VelocityBins = vbins;
            var (vbinsFine, dvFine) = DigitizeVelocity(v, Parameters.VelocityHistStepFine);
            combined.Front.FineVelocityBins = vbinsFine;

            var strokes = FilterStrokesSegmented(v, combined.Front.Travel,
                first.Linkage.MaxFrontTravel, first.SampleRate,
                Parameters.ForkVelocityZeroThreshold(combined.Front.TravelPerLsb, first.SampleRate), frontSegments);
            combined.Front.Strokes.Categorize(
                strokes, combined.Front.Travel, v, first.Linkage.MaxFrontTravel);
            if (combined.Front.Strokes.Compressions.Length == 0 && combined.Front.Strokes.Rebounds.Length == 0)
                combined.Front.Present = false;
            else
                combined.Front.Strokes.Digitize(dt, dv, dvFine);
        }

        if (hasRear)
        {
            combined.Rear.Travel = ConcatenateTravelWithTransitions(
                sessions.Select(s => s.Rear.Travel).ToList(), first.SampleRate, out var rearSegments);
            combined.Rear.Calibration = first.Rear.Calibration;

            // Concatenate per-session ShockTravel using the same transition logic, falling back
            // to numerical inversion of the polynomial for any session that pre-dates ShockTravel
            // persistence.
            var shockArrays = sessions.Select(s =>
                s.Rear.ShockTravel is { Length: > 0 } && s.Rear.ShockTravel.Length == s.Rear.Travel.Length
                    ? s.Rear.ShockTravel
                    : first.ReconstructShockTravel(s.Rear.Travel)).ToList();
            combined.Rear.ShockTravel = ConcatenateTravelWithTransitions(shockArrays, first.SampleRate, out _);

            var tbins = Linspace(0, first.Linkage.MaxRearTravel, Parameters.TravelHistBins + 1);
            var dt = Digitize(combined.Rear.Travel, tbins);
            combined.Rear.TravelBins = tbins;

            // Re-derive velocity from combined travel to avoid discontinuities at session boundaries
            var v = ComputeVelocity(first.SmoothedRearWheelTravel(combined.Rear.ShockTravel, combined.Rear.TravelPerLsb, smoother), first.SampleRate);
            combined.Rear.Velocity = v;
            var (vbins, dv) = DigitizeVelocity(v, Parameters.VelocityHistStep);
            combined.Rear.VelocityBins = vbins;
            var (vbinsFine, dvFine) = DigitizeVelocity(v, Parameters.VelocityHistStepFine);
            combined.Rear.FineVelocityBins = vbinsFine;

            var strokes = FilterStrokesSegmented(v, combined.Rear.Travel,
                first.Linkage.MaxRearTravel, first.SampleRate,
                RearWheelVelocityZeroThreshold(
                    combined.Rear.TravelPerLsb, first.SampleRate, first.Linkage,
                    combined.Rear.ShockTravel, combined.Rear.Travel), rearSegments);
            combined.Rear.Strokes.Categorize(
                strokes, combined.Rear.Travel, v, first.Linkage.MaxRearTravel);
            if (combined.Rear.Strokes.Compressions.Length == 0 && combined.Rear.Strokes.Rebounds.Length == 0)
                combined.Rear.Present = false;
            else
                combined.Rear.Strokes.Digitize(dt, dv, dvFine);
        }

        combined.CalculateAirTimes();
        combined.ProcessingVersion = CurrentProcessingVersion;
        return combined;
    }

    #region Data calculations

    public HistogramData CalculateTravelHistogram(SuspensionType type)
    {
        var suspension = type == SuspensionType.Front ? Front : Rear;

        var histLen = Math.Max(0, suspension.TravelBins.Length - 1);
        var hist = new double[histLen];
        var totalCount = 0;

        foreach (var s in suspension.Strokes.Compressions.Concat(suspension.Strokes.Rebounds).Concat(suspension.Strokes.Idlings))
        {
            totalCount += s.Stat.Count;
            foreach (var d in s.DigitizedTravel)
            {
                if (d >= 0 && d < histLen)
                    hist[d] += 1;
            }
        }

        if (totalCount > 0)
        {
            for (var i = 0; i < hist.Length; i++)
                hist[i] = hist[i] / totalCount * 100.0;
        }

        return new HistogramData(
            suspension.TravelBins.ToList().GetRange(0, suspension.TravelBins.Length), [.. hist]);
    }

    public DetailedTravelHistogramData CalculateDetailedTravelHistogram(SuspensionType type, double? binSizeMm = null)
    {
        var suspension = type == SuspensionType.Front ? Front : Rear;
        var maxTravel = type == SuspensionType.Front ? Linkage.MaxFrontTravel : Linkage.MaxRearTravel;

        double[] travelBins;
        int histLen;
        double[] hist;
        var totalCount = 0.0;

        if (binSizeMm.HasValue && maxTravel > 0)
        {
            histLen = (int)Math.Ceiling(maxTravel / binSizeMm.Value);
            travelBins = new double[histLen + 1];
            for (var i = 0; i <= histLen; i++)
                travelBins[i] = Math.Min(i * binSizeMm.Value, maxTravel);

            hist = new double[histLen];
            foreach (var stroke in suspension.Strokes.Compressions.Concat(suspension.Strokes.Rebounds).Concat(suspension.Strokes.Idlings))
            {
                if (stroke.End < stroke.Start || stroke.Start < 0 || stroke.End >= suspension.Travel.Length)
                    continue;
                for (var i = stroke.Start; i <= stroke.End; i++)
                {
                    var idx = Math.Min((int)(suspension.Travel[i] / binSizeMm.Value), histLen - 1);
                    if (idx >= 0)
                    {
                        hist[idx] += 1;
                        totalCount++;
                    }
                }
            }
        }
        else
        {
            histLen = Math.Max(0, suspension.TravelBins.Length - 1);
            travelBins = suspension.TravelBins;
            hist = new double[histLen];

            foreach (var stroke in suspension.Strokes.Compressions.Concat(suspension.Strokes.Rebounds).Concat(suspension.Strokes.Idlings))
            {
                totalCount += stroke.Stat.Count;
                foreach (var digitizedTravel in stroke.DigitizedTravel)
                {
                    if (digitizedTravel >= 0 && digitizedTravel < histLen)
                    {
                        hist[digitizedTravel] += 1;
                    }
                }
            }
        }

        if (totalCount > 0)
        {
            for (var i = 0; i < hist.Length; i++)
            {
                hist[i] = hist[i] / totalCount * 100.0;
            }
        }

        var midsMm = new List<double>(histLen);
        var midsPercentage = new List<double>(histLen);
        var widthsMm = new List<double>(histLen);
        var widthsPercentage = new List<double>(histLen);

        if (histLen > 0 && maxTravel > 0)
        {
            const double percentageGap = 0.75;
            var mmGap = percentageGap * maxTravel / 100.0;

            for (var i = 0; i < histLen; i++)
            {
                var left = travelBins[i];
                var right = travelBins[i + 1];
                var widthMm = right - left;
                var midMm = (left + right) / 2.0;

                var widthPercentage = widthMm / maxTravel * 100.0;
                var adjustedWidthPercentage = Math.Max(widthPercentage - percentageGap, widthPercentage * 0.1);
                var adjustedWidthMm = Math.Max(widthMm - mmGap, widthMm * 0.1);

                midsMm.Add(midMm);
                midsPercentage.Add(midMm / maxTravel * 100.0);
                widthsMm.Add(adjustedWidthMm);
                widthsPercentage.Add(adjustedWidthPercentage);
            }
        }

        return new DetailedTravelHistogramData(
            midsMm,
            midsPercentage,
            [.. hist],
            widthsMm,
            widthsPercentage,
            maxTravel,
            [.. travelBins]);
    }

    public StackedHistogramData CalculateVelocityHistogram(SuspensionType type) =>
        Memo($"velocityHistogram/{type}", () => CalculateVelocityHistogramCore(type));

    public double FrontVelocityDeadBand() =>
        Memo("frontVelocityDeadBand", () =>
            Parameters.ForkVelocityZeroThreshold(Front.TravelPerLsb, SampleRate));

    public double RearShockVelocityDeadBand() =>
        Memo("rearShockVelocityDeadBand", () =>
            Parameters.ShockVelocityZeroThreshold(Rear.TravelPerLsb, SampleRate));

    private static double RearWheelVelocityZeroThreshold(
        double travelPerLsb, int sampleRate, Linkage linkage, double[]? shockTravel, double[] wheelTravel)
    {
        var shockDeadBand = Parameters.ShockVelocityZeroThreshold(travelPerLsb, sampleRate);
        var shockPositions = shockTravel is { Length: > 0 }
            ? shockTravel
            : wheelTravel.Select(linkage.WheelToDamperTravel).ToArray();
        var medianShock = shockPositions.Length > 0 ? shockPositions.Median() : double.NaN;

        // Stored rear velocity is wheel-domain; local dWheel/dShock converts the shock-domain threshold.
        var leverage = linkage.Polynomial.Differentiate().Evaluate(medianShock);
        if (!double.IsFinite(leverage) || leverage <= 0 || leverage > 10)
            leverage = 1.0;

        return shockDeadBand * leverage;
    }

    public double RearWheelVelocityDeadBand() =>
        Memo("rearWheelVelocityDeadBand", () =>
            RearWheelVelocityZeroThreshold(
                Rear.TravelPerLsb, SampleRate, Linkage, Rear.ShockTravel, Rear.Travel));

    private StackedHistogramData CalculateVelocityHistogramCore(SuspensionType type)
    {
        var suspension = type == SuspensionType.Front ? Front : Rear;

        var srcBins = suspension.TravelBins.Length - 1;
        var histLen = Math.Max(0, suspension.VelocityBins.Length - 1);
        var hist = new double[histLen][];
        for (var i = 0; i < hist.Length; i++)
        {
            hist[i] = Generate.Zeros(TravelBinsForVelocityHistogram);
        }

        var totalCount = 0;
        if (srcBins > 0 && histLen > 0)
        {
            foreach (var s in suspension.Strokes.Compressions.Concat(suspension.Strokes.Rebounds))
            {
                totalCount += s.Stat.Count;
                for (int i = 0; i < s.Stat.Count; ++i)
                {
                    var vbin = Math.Clamp(s.DigitizedVelocity[i], 0, histLen - 1);
                    var tbin = Math.Clamp(s.DigitizedTravel[i] * TravelBinsForVelocityHistogram / srcBins, 0, TravelBinsForVelocityHistogram - 1);
                    hist[vbin][tbin] += 1;
                }
            }
        }

        if (totalCount > 0)
        {
            foreach (var travelHist in hist)
            {
                for (var j = 0; j < TravelBinsForVelocityHistogram; j++)
                {
                    travelHist[j] = travelHist[j] / totalCount * 100.0;
                }
            }
        }

        return new StackedHistogramData(
            suspension.VelocityBins.ToList().GetRange(0, suspension.VelocityBins.Length), [.. hist]);
    }

    public StackedHistogramData CalculateLowSpeedVelocityHistogram(
        SuspensionType type, double highSpeedThreshold)
    {
        var suspension = type == SuspensionType.Front ? Front : Rear;

        var srcBins = suspension.TravelBins is { Length: >= 2 } ? suspension.TravelBins.Length - 1 : 0;
        if (suspension.FineVelocityBins is not { Length: >= 2 } || srcBins <= 0)
            return new StackedHistogramData([], []);

        var stepFine = suspension.FineVelocityBins[1] - suspension.FineVelocityBins[0];
        var hist = new double[suspension.FineVelocityBins.Length - 1][];
        for (var i = 0; i < hist.Length; i++)
        {
            hist[i] = Generate.Zeros(TravelBinsForVelocityHistogram);
        }

        var totalCount = 0;
        foreach (var s in suspension.Strokes.Compressions.Concat(suspension.Strokes.Rebounds))
        {
            totalCount += s.Stat.Count;
            for (int i = 0; i < s.Stat.Count; ++i)
            {
                var vbinFine = Math.Clamp(s.FineDigitizedVelocity[i], 0, hist.Length - 1);
                var midpoint = suspension.FineVelocityBins[vbinFine] + stepFine / 2.0;
                if (midpoint <= -(highSpeedThreshold + stepFine / 2.0) ||
                    midpoint >= (highSpeedThreshold + stepFine / 2.0))
                    continue;

                var tbin = Math.Clamp(s.DigitizedTravel[i] * TravelBinsForVelocityHistogram / srcBins, 0, TravelBinsForVelocityHistogram - 1);
                hist[vbinFine][tbin] += 1;
            }
        }

        if (totalCount > 0)
        {
            foreach (var travelHist in hist)
            {
                for (var j = 0; j < TravelBinsForVelocityHistogram; j++)
                {
                    travelHist[j] = travelHist[j] / totalCount * 100.0;
                }
            }
        }

        return new StackedHistogramData(
            suspension.FineVelocityBins.ToList().GetRange(0, suspension.FineVelocityBins.Length), [.. hist]);
    }

    public static double CalculateVelocityHistogramSymmetry(StackedHistogramData histogram)
    {
        if (histogram.Bins.Count < 2 || histogram.Values.Count == 0)
            return 0.0;

        var step = histogram.Bins[1] - histogram.Bins[0];
        if (Math.Abs(step) < 1e-9)
            return 0.0;

        var totalsByHalfStepKey = new Dictionary<long, double>(histogram.Values.Count);
        for (var i = 0; i < histogram.Values.Count; i++)
        {
            var total = histogram.Values[i].Sum();
            var midpoint = histogram.Bins[i] + step / 2.0;
            var key = (long)Math.Round(midpoint / step * 2.0);
            totalsByHalfStepKey[key] = total;
        }

        double numerator = 0.0;
        double denominator = 0.0;
        var processed = new HashSet<long>();
        foreach (var key in totalsByHalfStepKey.Keys)
        {
            var absKey = Math.Abs(key);
            if (absKey == 0 || processed.Contains(absKey))
                continue;

            processed.Add(absKey);
            var positive = totalsByHalfStepKey.GetValueOrDefault(absKey, 0.0);
            var negative = totalsByHalfStepKey.GetValueOrDefault(-absKey, 0.0);
            numerator += Math.Abs(positive - negative);
            denominator += positive + negative;
        }

        if (denominator <= 1e-9)
            return 0.0;

        var symmetry = 1.0 - numerator / denominator;
        return Math.Clamp(symmetry, 0.0, 1.0);
    }

    public double CalculateVelocitySymmetry(
        SuspensionType type,
        double binStep,
        double deadBand,
        double absLimit = double.PositiveInfinity) =>
        Memo($"velocitySymmetry/{type}/{binStep}/{deadBand}/{absLimit}", () =>
        {
            var suspension = type == SuspensionType.Front ? Front : Rear;
            return CalculateSampleVelocitySymmetry(
                StrokeVelocitySamples(suspension), binStep, deadBand, absLimit);
        });

    private static IEnumerable<double> StrokeVelocitySamples(Suspension suspension)
    {
        var velocity = suspension.Velocity;

        foreach (var stroke in suspension.Strokes.Compressions.Concat(suspension.Strokes.Rebounds))
        {
            if (stroke.End < stroke.Start || stroke.Start < 0 || stroke.End >= velocity.Length)
                continue;

            for (var i = stroke.Start; i <= stroke.End; i++)
                yield return velocity[i];
        }
    }

    private static double CalculateSampleVelocitySymmetry(
        IEnumerable<double> velocities,
        double binStep,
        double deadBand,
        double absLimit)
    {
        if (!(binStep > 0) || !double.IsFinite(binStep))
            return 0.0;

        var pos = new Dictionary<int, double>();
        var neg = new Dictionary<int, double>();

        foreach (var velocity in velocities)
        {
            var absVelocity = Math.Abs(velocity);
            if (absVelocity <= deadBand || absVelocity >= absLimit)
                continue;

            // Offset by deadBand so the first bin [deadBand, deadBand + binStep) has the same
            // width as all subsequent bins instead of shrinking to (binStep - deadBand).
            var k = (int)((absVelocity - deadBand) / binStep);
            var buckets = velocity > 0 ? pos : neg;
            buckets[k] = buckets.GetValueOrDefault(k) + 1.0;
        }

        var keys = pos.Keys.Concat(neg.Keys).Distinct();
        var numerator = 0.0;
        var denominator = 0.0;
        foreach (var k in keys)
        {
            var positive = pos.GetValueOrDefault(k);
            var negative = neg.GetValueOrDefault(k);
            numerator += Math.Abs(positive - negative);
            denominator += positive + negative;
        }

        return denominator <= 1e-9
            ? 0.0
            : Math.Clamp(1.0 - numerator / denominator, 0.0, 1.0);
    }

    /// <summary>
    /// Fits the generalized-normal shape by maximizing its profile log-likelihood.
    /// </summary>
    private static double? FitSymmetricGeneralizedNormal(ReadOnlySpan<double> deviations)
    {
        if (deviations.Length == 0)
            return null;

        static double ProfileLogLikelihood(double beta, ReadOnlySpan<double> samples)
        {
            var poweredDeviationSum = 0.0;
            foreach (var deviation in samples)
                poweredDeviationSum += Math.Pow(deviation, beta);

            var meanPoweredDeviation = poweredDeviationSum / samples.Length;
            if (!(meanPoweredDeviation > 0) || !double.IsFinite(meanPoweredDeviation))
                return double.NegativeInfinity;

            var logAlpha = (Math.Log(beta) + Math.Log(meanPoweredDeviation)) / beta;
            return Math.Log(beta) - (Math.Log(2.0) + logAlpha)
                - SpecialFunctions.GammaLn(1.0 / beta) - 1.0 / beta;
        }

        const double minBeta = 0.20;
        const double maxBeta = 3.00;
        const double tolerance = 1e-3;
        const double goldenRatioConjugate = 0.6180339887498949;

        var lo = minBeta;
        var hi = maxBeta;
        var left = hi - goldenRatioConjugate * (hi - lo);
        var right = lo + goldenRatioConjugate * (hi - lo);
        var leftLikelihood = ProfileLogLikelihood(left, deviations);
        var rightLikelihood = ProfileLogLikelihood(right, deviations);

        while (hi - lo > tolerance)
        {
            if (leftLikelihood < rightLikelihood)
            {
                lo = left;
                left = right;
                leftLikelihood = rightLikelihood;
                right = lo + goldenRatioConjugate * (hi - lo);
                rightLikelihood = ProfileLogLikelihood(right, deviations);
            }
            else
            {
                hi = right;
                right = left;
                rightLikelihood = leftLikelihood;
                left = hi - goldenRatioConjugate * (hi - lo);
                leftLikelihood = ProfileLogLikelihood(left, deviations);
            }
        }

        var beta = leftLikelihood > rightLikelihood ? left : right;
        var likelihood = Math.Max(leftLikelihood, rightLikelihood);
        return double.IsFinite(likelihood) ? beta : null;
    }

    /// <summary>
    /// Fits a generalized normal after discarding deviations below a left-truncation threshold.
    /// The retained-mass normalization prevents the dead-band cut from biasing the fitted shape.
    /// </summary>
    private static (double Alpha, double Beta)? FitTruncatedSymmetricGeneralizedNormal(
        ReadOnlySpan<double> deviations, double truncationThreshold)
    {
        if (deviations.Length == 0 || !(truncationThreshold >= 0)
            || !double.IsFinite(truncationThreshold))
            return null;

        static double LogLikelihood(
            double logAlpha,
            double beta,
            double poweredDeviationSum,
            int sampleCount,
            double threshold)
        {
            if (!double.IsFinite(logAlpha) || !(beta > 0) || !double.IsFinite(beta)
                || !(poweredDeviationSum > 0) || !double.IsFinite(poweredDeviationSum))
                return double.NegativeInfinity;

            var alpha = Math.Exp(logAlpha);
            if (!(alpha > 0) || !double.IsFinite(alpha))
                return double.NegativeInfinity;

            var scaledThresholdPower = Math.Pow(threshold / alpha, beta);
            if (!double.IsFinite(scaledThresholdPower))
                return double.NegativeInfinity;

            var retainedMass = 1.0 - SpecialFunctions.GammaLowerRegularized(
                1.0 / beta, scaledThresholdPower);
            if (!(retainedMass > 0) || !double.IsFinite(retainedMass))
                return double.NegativeInfinity;

            var poweredScale = Math.Exp(-beta * logAlpha) * poweredDeviationSum;
            if (!double.IsFinite(poweredScale))
                return double.NegativeInfinity;

            var likelihood = sampleCount * (Math.Log(beta) - Math.Log(2.0) - logAlpha
                - SpecialFunctions.GammaLn(1.0 / beta) - Math.Log(retainedMass))
                - poweredScale;
            return double.IsFinite(likelihood) ? likelihood : double.NegativeInfinity;
        }

        // The retained mass depends on alpha, so alpha needs its own nested search instead
        // of the closed-form profile estimate used by the untruncated likelihood.
        static (double LogAlpha, double Likelihood) OptimizeAlpha(
            double beta, ReadOnlySpan<double> samples, double threshold)
        {
            var poweredDeviationSum = 0.0;
            foreach (var deviation in samples)
                poweredDeviationSum += Math.Pow(deviation, beta);

            var meanPoweredDeviation = poweredDeviationSum / samples.Length;
            if (!(meanPoweredDeviation > 0) || !double.IsFinite(meanPoweredDeviation))
                return (double.NaN, double.NegativeInfinity);

            var logAlphaEstimate = (Math.Log(beta) + Math.Log(meanPoweredDeviation)) / beta;
            if (!double.IsFinite(logAlphaEstimate))
                return (double.NaN, double.NegativeInfinity);

            const double tolerance = 1e-4;
            const double edgeTolerance = 1e-3;
            const double goldenRatioConjugate = 0.6180339887498949;
            var logFour = Math.Log(4.0);
            var bracketLo = logAlphaEstimate - logFour;
            var bracketHi = logAlphaEstimate + logFour;
            var optimum = (LogAlpha: double.NaN, Likelihood: double.NegativeInfinity);

            // One widened retry keeps a strongly truncated optimum from being clipped.
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var lo = bracketLo;
                var hi = bracketHi;
                var left = hi - goldenRatioConjugate * (hi - lo);
                var right = lo + goldenRatioConjugate * (hi - lo);
                var leftLikelihood = LogLikelihood(
                    left, beta, poweredDeviationSum, samples.Length, threshold);
                var rightLikelihood = LogLikelihood(
                    right, beta, poweredDeviationSum, samples.Length, threshold);

                while (hi - lo > tolerance)
                {
                    if (leftLikelihood < rightLikelihood)
                    {
                        lo = left;
                        left = right;
                        leftLikelihood = rightLikelihood;
                        right = lo + goldenRatioConjugate * (hi - lo);
                        rightLikelihood = LogLikelihood(
                            right, beta, poweredDeviationSum, samples.Length, threshold);
                    }
                    else
                    {
                        hi = right;
                        right = left;
                        rightLikelihood = leftLikelihood;
                        left = hi - goldenRatioConjugate * (hi - lo);
                        leftLikelihood = LogLikelihood(
                            left, beta, poweredDeviationSum, samples.Length, threshold);
                    }
                }

                optimum = leftLikelihood > rightLikelihood
                    ? (left, leftLikelihood)
                    : (right, rightLikelihood);
                if (attempt > 0)
                    break;

                if (optimum.LogAlpha - bracketLo <= edgeTolerance)
                    bracketLo -= logFour;
                else if (bracketHi - optimum.LogAlpha <= edgeTolerance)
                    bracketHi += logFour;
                else
                    break;
            }

            return optimum;
        }

        const double minBeta = 0.20;
        const double maxBeta = 3.00;
        const double tolerance = 1e-3;
        const double goldenRatioConjugate = 0.6180339887498949;

        var lo = minBeta;
        var hi = maxBeta;
        var left = hi - goldenRatioConjugate * (hi - lo);
        var right = lo + goldenRatioConjugate * (hi - lo);
        var leftFit = OptimizeAlpha(left, deviations, truncationThreshold);
        var rightFit = OptimizeAlpha(right, deviations, truncationThreshold);

        while (hi - lo > tolerance)
        {
            if (leftFit.Likelihood < rightFit.Likelihood)
            {
                lo = left;
                left = right;
                leftFit = rightFit;
                right = lo + goldenRatioConjugate * (hi - lo);
                rightFit = OptimizeAlpha(right, deviations, truncationThreshold);
            }
            else
            {
                hi = right;
                right = left;
                rightFit = leftFit;
                left = hi - goldenRatioConjugate * (hi - lo);
                leftFit = OptimizeAlpha(left, deviations, truncationThreshold);
            }
        }

        var beta = leftFit.Likelihood > rightFit.Likelihood ? left : right;
        var fit = leftFit.Likelihood > rightFit.Likelihood ? leftFit : rightFit;
        var alpha = Math.Exp(fit.LogAlpha);
        return double.IsFinite(fit.Likelihood) && alpha > 0 && double.IsFinite(alpha)
            ? (alpha, beta)
            : null;
    }

    public double? CalculateVelocityShapeBeta(SuspensionType type) =>
        Memo($"velocityShapeBeta/{type}", () => CalculateVelocityShapeBetaCore(type));

    private double? CalculateVelocityShapeBetaCore(SuspensionType type)
    {
        var suspension = type == SuspensionType.Front ? Front : Rear;
        if (!suspension.Present || suspension.Velocity is not { Length: > 0 })
            return null;

        var strokes = suspension.Strokes.Compressions.Concat(suspension.Strokes.Rebounds);
        long n = 0;
        var min = double.MaxValue;
        var max = double.MinValue;

        // Pass 1: count valid stroke samples and find their range without retaining them.
        foreach (var stroke in strokes)
        {
            if (stroke.End < stroke.Start || stroke.Start < 0 || stroke.End >= suspension.Velocity.Length) continue;
            for (var i = stroke.Start; i <= stroke.End; i++)
            {
                var value = suspension.Velocity[i];
                n++;
                if (value < min) min = value;
                if (value > max) max = value;
            }
        }

        if (n < 2 || !(max > min))
            return null;

        // Pass 2: retain a deterministic stride sample outside the velocity dead band.
        // Ceiling division keeps stride samples spanning the entire session instead of
        // filling the 50k buffer on the first half of 60–115 s runs and dropping the tail.
        const int maxFitSampleCount = 50_000;
        var stride = Math.Max(1L, (n + maxFitSampleCount - 1) / maxFitSampleCount);
        var sampledDeviations = new double[maxFitSampleCount];
        var sampledDeviationCount = 0;
        var truncationThreshold = type == SuspensionType.Front
            ? FrontVelocityDeadBand()
            : RearWheelVelocityDeadBand();
        long sampleIndex = 0;
        strokes = suspension.Strokes.Compressions.Concat(suspension.Strokes.Rebounds);
        foreach (var stroke in strokes)
        {
            if (stroke.End < stroke.Start || stroke.Start < 0 || stroke.End >= suspension.Velocity.Length) continue;
            for (var i = stroke.Start; i <= stroke.End; i++)
            {
                var deviation = Math.Abs(suspension.Velocity[i]);
                if (sampleIndex % stride == 0 && deviation >= truncationThreshold
                    && sampledDeviationCount < sampledDeviations.Length)
                    sampledDeviations[sampledDeviationCount++] = deviation;
                sampleIndex++;
            }
        }

        if (sampledDeviationCount >= 100)
        {
            var symmetricFit = FitTruncatedSymmetricGeneralizedNormal(
                sampledDeviations.AsSpan(0, sampledDeviationCount), truncationThreshold);
            return symmetricFit?.Beta;
        }

        // Very short or quiet sessions may not retain enough samples outside the dead band;
        // fall back to the untruncated symmetric fit.
        sampledDeviationCount = 0;
        var firstNonZeroDeviation = 0.0;
        sampleIndex = 0;
        strokes = suspension.Strokes.Compressions.Concat(suspension.Strokes.Rebounds);
        foreach (var stroke in strokes)
        {
            if (stroke.End < stroke.Start || stroke.Start < 0 || stroke.End >= suspension.Velocity.Length) continue;
            for (var i = stroke.Start; i <= stroke.End; i++)
            {
                var deviation = Math.Abs(suspension.Velocity[i]);
                if (firstNonZeroDeviation == 0 && deviation > 0)
                    firstNonZeroDeviation = deviation;
                if (sampleIndex % stride == 0 && deviation > 0
                    && sampledDeviationCount < sampledDeviations.Length)
                    sampledDeviations[sampledDeviationCount++] = deviation;
                sampleIndex++;
            }
        }

        if (sampledDeviationCount == 0 && firstNonZeroDeviation > 0)
            sampledDeviations[sampledDeviationCount++] = firstNonZeroDeviation;

        return FitSymmetricGeneralizedNormal(
            sampledDeviations.AsSpan(0, sampledDeviationCount));
    }

    /// <summary>
    /// Normal distribution for the low-speed velocity histogram.
    /// Uses fine velocity bin step and population std (matching Python norm.fit / MLE).
    /// Y values are in mm/s (not converted to m/s).
    /// </summary>
    public ReferenceDistributionData CalculateLowSpeedNormalDistribution(SuspensionType type, double highSpeedThreshold)
    {
        var suspension = type == SuspensionType.Front ? Front : Rear;
        var fineStep = suspension.FineVelocityBins[1] - suspension.FineVelocityBins[0];

        // Welford's online algorithm — avoids allocating a list of all velocity samples
        long n = 0;
        double mean = 0.0, m2 = 0.0;

        foreach (var s in suspension.Strokes.Compressions.Concat(suspension.Strokes.Rebounds))
        {
            if (s.End < s.Start || s.Start < 0 || s.End >= suspension.Velocity.Length) continue;
            for (var i = s.Start; i <= s.End; i++)
            {
                var v = suspension.Velocity[i];
                n++;
                var delta = v - mean;
                mean += delta / n;
                m2 += delta * (v - mean);
            }
        }

        if (n < 1)
            return new ReferenceDistributionData([], [], 2.0);

        var mu = mean;
        var std = Math.Sqrt(m2 / n); // population std

        var limit = highSpeedThreshold + 50; // match the plot display range (velocityLimit)
        const int numPoints = 100;
        var ny = new double[numPoints];
        for (int i = 0; i < numPoints; i++)
        {
            ny[i] = -limit + i * (2.0 * limit) / (numPoints - 1);
        }

        var pdf = new List<double>(numPoints);
        for (int i = 0; i < numPoints; i++)
        {
            pdf.Add(Normal.PDF(mu, std, ny[i]) * fineStep * 100);
        }

        return new ReferenceDistributionData([.. ny], pdf, 2.0);
    }

    public TravelStatistics CalculateTravelStatistics(SuspensionType type)
    {
        var suspension = type == SuspensionType.Front ? Front : Rear;

        var sum = 0.0;
        var count = 0.0;
        var mx = 0.0;

        foreach (var stroke in suspension.Strokes.Compressions.Concat(suspension.Strokes.Rebounds).Concat(suspension.Strokes.Idlings))
        {
            sum += stroke.Stat.SumTravel;
            count += stroke.Stat.Count;
            if (stroke.Stat.MaxTravel > mx)
            {
                mx = stroke.Stat.MaxTravel;
            }
        }

        // Bottom-outs occur at the peak of a compression; counting them on the
        // following rebound as well would double the single event at the reversal point.
        var bo = suspension.Strokes.Compressions.Sum(s => s.Stat.Bottomouts);

        return new TravelStatistics(mx, count > 0 ? sum / count : 0.0, bo);
    }

    /// <summary>
    /// Cumulative distance travelled by the suspension over the session, in mm, as a running
    /// sum of |Velocity[i]| * dt. Uses the smoothed Wheel-domain Velocity (not the raw Travel
    /// array) so ADC noise doesn't accumulate into phantom distance over long sessions.
    /// Shared by the summary "Cum. Travel" row and CumulativeTravelPlot so both report the
    /// same number — the plot's final sample equals cum[^1] / 1000.0 in meters.
    /// </summary>
    public double[] CalculateCumulativeTravel(SuspensionType type) =>
        Memo($"cumulativeTravel/{type}", () => CalculateCumulativeTravelCore(type));

    private double[] CalculateCumulativeTravelCore(SuspensionType type)
    {
        var suspension = type == SuspensionType.Front ? Front : Rear;
        if (!suspension.Present || suspension.Velocity is not { Length: > 0 } || SampleRate <= 0)
        {
            return [];
        }

        var dt = 1.0 / SampleRate;
        var velocity = suspension.Velocity;
        var deadBand = type == SuspensionType.Front
            ? FrontVelocityDeadBand()
            : RearWheelVelocityDeadBand();

        // Restrict integration to active strokes when stroke segmentation is present: this
        // excludes both stationary idle noise and the synthetic 0.5 s transition ramps inserted
        // between sub-sessions in combined sessions (FilterStrokesSegmented never covers ramps).
        bool[]? activeMask = null;
        if (suspension.Strokes is { } strokes)
        {
            var hasAny = false;
            var mask = new bool[velocity.Length];
            void Mark(Stroke[]? list)
            {
                if (list is null) return;
                foreach (var s in list)
                {
                    if (s.End < s.Start || s.Start < 0) continue;
                    var hi = Math.Min(s.End, velocity.Length - 1);
                    for (var i = s.Start; i <= hi; i++) { mask[i] = true; hasAny = true; }
                }
            }
            Mark(strokes.Compressions);
            Mark(strokes.Rebounds);
            if (hasAny) activeMask = mask;
        }

        var cum = new double[velocity.Length];
        var sum = 0.0;
        for (var i = 0; i < velocity.Length; i++)
        {
            var v = velocity[i];
            if ((activeMask is null || activeMask[i]) && double.IsFinite(v) && Math.Abs(v) > deadBand)
            {
                sum += Math.Abs(v) * dt;
            }
            cum[i] = sum;
        }
        return cum;
    }

    public DetailedTravelStatistics CalculateDetailedTravelStatistics(SuspensionType type) =>
        Memo($"detailedTravelStatistics/{type}", () => CalculateDetailedTravelStatisticsCore(type));

    private DetailedTravelStatistics CalculateDetailedTravelStatisticsCore(SuspensionType type)
    {
        var suspension = type == SuspensionType.Front ? Front : Rear;
        var travelValues = new List<double>();

        // Bottom-outs occur at the peak of a compression; counting them on the
        // following rebound as well would double the single event at the reversal point.
        var bottomouts = suspension.Strokes.Compressions.Sum(s => s.Stat.Bottomouts);

        foreach (var stroke in suspension.Strokes.Compressions.Concat(suspension.Strokes.Rebounds).Concat(suspension.Strokes.Idlings))
        {
            if (stroke.End < stroke.Start || stroke.Start < 0 || stroke.End >= suspension.Travel.Length)
            {
                continue;
            }

            for (var i = stroke.Start; i <= stroke.End; i++)
            {
                travelValues.Add(suspension.Travel[i]);
            }
        }

        if (travelValues.Count == 0)
        {
            return new DetailedTravelStatistics(0.0, 0.0, 0.0, 0.0, 0);
        }

        var average = travelValues.Average();
        var max = travelValues.Max();
        var median = travelValues.Median();
        var p95 = travelValues.Percentile(95);

        return new DetailedTravelStatistics(max, average, median, p95, bottomouts);
    }

    public VelocityPercentileStatistics CalculateVelocityPercentileStatistics(SuspensionType type) =>
        Memo($"velocityPercentileStatistics/{type}", () => CalculateVelocityPercentileStatisticsCore(type));

    private VelocityPercentileStatistics CalculateVelocityPercentileStatisticsCore(SuspensionType type)
    {
        var suspension = type == SuspensionType.Front ? Front : Rear;
        var velocity = suspension.Velocity;
        var deadBand = type == SuspensionType.Front
            ? FrontVelocityDeadBand()
            : RearWheelVelocityDeadBand();
        var compression = new List<double>();
        var rebound = new List<double>();

        // Classify active stroke samples by actual velocity sign outside the ADC dead band,
        // matching CalculateVelocityBands / Symmetry / Beta so near-zero reversal plateaus
        // absorbed into strokes by FilterStrokes do not dilute P95.
        foreach (var s in suspension.Strokes.Compressions.Concat(suspension.Strokes.Rebounds))
        {
            if (s.End < s.Start || s.Start < 0 || s.End >= velocity.Length)
                continue;
            for (var i = s.Start; i <= s.End; i++)
            {
                var v = velocity[i];
                if (v > deadBand)
                    compression.Add(v);
                else if (v < -deadBand)
                    rebound.Add(-v);
            }
        }

        return new VelocityPercentileStatistics(
            compression.Count > 0 ? compression.Percentile(95) : 0.0,
            rebound.Count > 0 ? -rebound.Percentile(95) : 0.0);
    }

    public VelocityMedianStatistics CalculateVelocityMedianStatistics(SuspensionType type) =>
        Memo($"velocityMedianStatistics/{type}", () => CalculateVelocityMedianStatisticsCore(type));

    private VelocityMedianStatistics CalculateVelocityMedianStatisticsCore(SuspensionType type)
    {
        var suspension = type == SuspensionType.Front ? Front : Rear;
        var velocity = suspension.Velocity;
        var deadBand = type == SuspensionType.Front
            ? FrontVelocityDeadBand()
            : RearWheelVelocityDeadBand();
        var compression = new List<double>();
        var rebound = new List<double>();

        foreach (var s in suspension.Strokes.Compressions.Concat(suspension.Strokes.Rebounds))
        {
            if (s.End < s.Start || s.Start < 0 || s.End >= velocity.Length)
                continue;
            for (var i = s.Start; i <= s.End; i++)
            {
                var v = velocity[i];
                if (v > deadBand)
                    compression.Add(v);
                else if (v < -deadBand)
                    rebound.Add(-v);
            }
        }

        return new VelocityMedianStatistics(
            compression.Count > 0 ? compression.Median() : 0.0,
            rebound.Count > 0 ? rebound.Median() : 0.0);
    }

    public VelocityStatistics CalculateVelocityStatistics(SuspensionType type) =>
        Memo($"velocityStatistics/{type}", () => CalculateVelocityStatisticsCore(type));

    /// <summary>
    /// Reports multi-sample potentiometer contact-loss bursts for one suspension channel.
    /// This derived diagnostic reads the raw shock/fork travel and never modifies telemetry.
    /// </summary>
    public ChannelIntegrity CalculateSignalIntegrity(SuspensionType type) =>
        Memo($"signalIntegrity/{type}", () =>
        {
            var suspension = type == SuspensionType.Front ? Front : Rear;
            return SignalIntegrity.Detect(suspension.ShockTravel, suspension.TravelPerLsb, SampleRate);
        });

    private VelocityStatistics CalculateVelocityStatisticsCore(SuspensionType type)
    {
        var suspension = type == SuspensionType.Front ? Front : Rear;
        var velocity = suspension.Velocity;
        var deadBand = type == SuspensionType.Front
            ? FrontVelocityDeadBand()
            : RearWheelVelocityDeadBand();

        var csum = 0.0;
        var ccount = 0L;
        var maxc = 0.0;
        var rsum = 0.0;
        var rcount = 0L;
        var maxr = 0.0;

        foreach (var stroke in suspension.Strokes.Compressions.Concat(suspension.Strokes.Rebounds))
        {
            if (stroke.End < stroke.Start || stroke.Start < 0 || stroke.End >= velocity.Length)
                continue;
            for (var i = stroke.Start; i <= stroke.End; i++)
            {
                var v = velocity[i];
                if (v > deadBand)
                {
                    csum += v;
                    ccount++;
                    if (v > maxc) maxc = v;
                }
                else if (v < -deadBand)
                {
                    rsum += v;
                    rcount++;
                    if (v < maxr) maxr = v;
                }
            }
        }

        return new VelocityStatistics(
            rcount > 0 ? rsum / rcount : 0.0,
            maxr,
            ccount > 0 ? csum / ccount : 0.0,
            maxc);
    }

    public VelocityBands CalculateVelocityBands(SuspensionType type, double highSpeedThreshold, double deadBand)
    {
        var suspension = type == SuspensionType.Front ? Front : Rear;
        var velocity = suspension.Velocity;

        var totalCount = 0.0;
        var lsc = 0.0;
        var hsc = 0.0;
        var lsr = 0.0;
        var hsr = 0.0;

        foreach (var stroke in suspension.Strokes.Compressions.Concat(suspension.Strokes.Rebounds))
        {
            if (stroke.End < stroke.Start || stroke.Start < 0 || stroke.End >= velocity.Length)
                continue;
            for (int i = stroke.Start; i <= stroke.End; i++)
            {
                var v = velocity[i];
                if (v > deadBand)
                {
                    totalCount++;
                    if (v < highSpeedThreshold)
                        lsc++;
                    else
                        hsc++;
                }
                else if (v < -deadBand)
                {
                    totalCount++;
                    if (v > -highSpeedThreshold)
                        lsr++;
                    else
                        hsr++;
                }
            }
        }

        if (totalCount == 0)
            return new VelocityBands(0, 0, 0, 0);

        var totalPercentage = 100.0 / totalCount;
        return new VelocityBands(
            lsc * totalPercentage,
            hsc * totalPercentage,
            lsr * totalPercentage,
            hsr * totalPercentage);
    }

    // Gap threshold (in samples) between two strokes for inserting a NaN break in
    // phase-portrait plots. Strokes closer than this stay visually connected so a
    // compression → rebound transition through v=0 is drawn as one continuous loop.
    // Above the threshold we assume an unrelated event (long idle, restart) and break.
    // 10 samples ≈ 12 ms at 860 SPS.
    private const int PhasePortraitStrokeGapThreshold = 10;

    public PositionVelocityData CalculatePositionVelocityData(SuspensionType type)
    {
        var suspension = type == SuspensionType.Front ? Front : Rear;
        var arrayLen = Math.Min(suspension.Travel.Length, suspension.Velocity.Length);
        var travel = new List<double>();
        var velocity = new List<double>();

        var allStrokes = suspension.Strokes.Compressions
            .Concat(suspension.Strokes.Rebounds)
            .OrderBy(s => s.Start)
            .ToList();

        var lastEnd = int.MinValue;
        foreach (var s in allStrokes)
        {
            if (s.End < s.Start || s.Start < 0 || s.End >= arrayLen) continue;
            if (lastEnd != int.MinValue && s.Start - lastEnd > PhasePortraitStrokeGapThreshold)
            {
                travel.Add(double.NaN);
                velocity.Add(double.NaN);
            }
            for (var i = s.Start; i <= s.End; i++)
            {
                travel.Add(suspension.Travel[i]);
                velocity.Add(suspension.Velocity[i]);
            }
            lastEnd = s.End;
        }

        return new PositionVelocityData(travel.ToArray(), velocity.ToArray());
    }

    public PositionVelocityData CalculateDamperPositionVelocityData()
    {
        var sanitizedShock = GetSanitizedRearShockTravel();
        var arrayLen = Math.Min(Rear.Travel.Length, Rear.Velocity.Length);
        if (sanitizedShock is not null)
            arrayLen = Math.Min(arrayLen, sanitizedShock.Length);
        var travel = new List<double>();
        var velocity = new List<double>();

        // Local leverage = dWheel/dShock — converts stored wheel velocity into the
        // shock/damper-domain velocity that matches the X axis.
        var dPolynomial = Linkage.Polynomial.Differentiate();

        var allStrokes = Rear.Strokes.Compressions
            .Concat(Rear.Strokes.Rebounds)
            .OrderBy(s => s.Start)
            .ToList();

        var lastEnd = int.MinValue;
        foreach (var s in allStrokes)
        {
            if (s.End < s.Start || s.Start < 0 || s.End >= arrayLen) continue;
            if (lastEnd != int.MinValue && s.Start - lastEnd > PhasePortraitStrokeGapThreshold)
            {
                travel.Add(double.NaN);
                velocity.Add(double.NaN);
            }
            for (var i = s.Start; i <= s.End; i++)
            {
                var shockPos = sanitizedShock?[i] ?? Linkage.WheelToDamperTravel(Rear.Travel[i]);
                var leverage = dPolynomial.Evaluate(shockPos);
                travel.Add(shockPos);
                velocity.Add(leverage > 0 ? Rear.Velocity[i] / leverage : 0);
            }
            lastEnd = s.End;
        }

        return new PositionVelocityData(travel.ToArray(), velocity.ToArray());
    }

    /// <summary>
    /// Rear stroke samples projected into the shock/damper domain: shaft position (mm) and
    /// shaft velocity (mm/s). Deliberately not memoised — the two arrays are as long as the
    /// session and would stay resident for its whole lifetime; the callers memoise their
    /// scalar results instead.
    /// </summary>
    private (double[] ShockPos, double[] ShockVel) DamperShockSamples()
    {
        var sanitizedShock = GetSanitizedRearShockTravel();
        var arrayLen = Math.Min(Rear.Travel.Length, Rear.Velocity.Length);
        if (sanitizedShock is not null)
            arrayLen = Math.Min(arrayLen, sanitizedShock.Length);

        // Local leverage = dWheel/dShock — converts stored wheel velocity into shaft velocity.
        var dPolynomial = Linkage.Polynomial.Differentiate();

        var shockPos = new List<double>();
        var shockVel = new List<double>();
        foreach (var s in Rear.Strokes.Compressions.Concat(Rear.Strokes.Rebounds))
        {
            if (s.End < s.Start || s.Start < 0 || s.End >= arrayLen) continue;
            for (var i = s.Start; i <= s.End; i++)
            {
                var pos = sanitizedShock?[i] ?? Linkage.WheelToDamperTravel(Rear.Travel[i]);
                var leverage = dPolynomial.Evaluate(pos);
                shockPos.Add(pos);
                shockVel.Add(leverage > 0 ? Rear.Velocity[i] / leverage : 0);
            }
        }

        return (shockPos.ToArray(), shockVel.ToArray());
    }

    /// <summary>
    /// Rear-only velocity histogram in the shock/damper domain: bins by shaft position and
    /// shaft velocity (mm/s) instead of wheel position/velocity. A wheel-velocity bin mixes
    /// different shaft speeds across the stroke under progressive/degressive kinematics, but
    /// the damper's LS/HS knee sits at a fixed shaft speed — so this is the view that matches
    /// the clicker. Mirrors CalculateVelocityHistogram's stacking with the robust tbin rescale.
    /// </summary>
    public StackedHistogramData CalculateDamperVelocityHistogram()
    {
        var (shockPos, shockVel) = DamperShockSamples();

        if (shockPos.Length == 0)
            return new StackedHistogramData([], []);

        var maxShock = Linkage.MaxRearStroke ?? shockPos.Max();
        if (maxShock <= 0) maxShock = shockPos.Max();
        if (maxShock <= 0) maxShock = 1;

        var tbins = Linspace(0, maxShock, Parameters.TravelHistBins + 1);
        var digitizedTravel = Digitize(shockPos, tbins);
        var (vbins, digitizedVelocity) = DigitizeVelocity(shockVel, Parameters.DamperVelocityHistStep);

        var srcBins = tbins.Length - 1;
        var hist = new double[vbins.Length - 1][];
        for (var i = 0; i < hist.Length; i++)
            hist[i] = Generate.Zeros(TravelBinsForVelocityHistogram);

        var totalCount = shockPos.Length;
        for (var i = 0; i < totalCount; i++)
        {
            var vbin = Math.Clamp(digitizedVelocity[i], 0, hist.Length - 1);
            var tbin = Math.Clamp(digitizedTravel[i] * TravelBinsForVelocityHistogram / srcBins, 0, TravelBinsForVelocityHistogram - 1);
            hist[vbin][tbin] += 1;
        }

        foreach (var travelHist in hist)
            for (var j = 0; j < TravelBinsForVelocityHistogram; j++)
                travelHist[j] = travelHist[j] / totalCount * 100.0;

        return new StackedHistogramData(vbins.ToList(), [.. hist]);
    }

    public double CalculateDamperVelocitySymmetry(double binStep, double deadBand) =>
        Memo($"damperVelocitySymmetry/{binStep}/{deadBand}", () =>
        {
            var (_, shockVel) = DamperShockSamples();
            return CalculateSampleVelocitySymmetry(
                shockVel,
                binStep,
                deadBand,
                double.PositiveInfinity);
        });

    public PositionVelocityData CalculateForkPositionVelocityData()
    {
        var sinHeadAngle = Math.Sin(Linkage.HeadAngle * Math.PI / 180.0);
        var arrayLen = Math.Min(Front.Travel.Length, Front.Velocity.Length);
        var travel = new List<double>();
        var velocity = new List<double>();

        var allStrokes = Front.Strokes.Compressions
            .Concat(Front.Strokes.Rebounds)
            .OrderBy(s => s.Start)
            .ToList();

        var lastEnd = int.MinValue;
        foreach (var s in allStrokes)
        {
            if (s.End < s.Start || s.Start < 0 || s.End >= arrayLen) continue;
            if (lastEnd != int.MinValue && s.Start - lastEnd > PhasePortraitStrokeGapThreshold)
            {
                travel.Add(double.NaN);
                velocity.Add(double.NaN);
            }
            // Fork-domain velocity = wheel-domain / sin(HA), same constant scale as the
            // travel conversion. Stored Front.Travel is travel·sin(HA) and Front.Velocity
            // is its derivative, so both undo by the same factor.
            for (var i = s.Start; i <= s.End; i++)
            {
                travel.Add(sinHeadAngle > 0 ? Front.Travel[i] / sinHeadAngle : 0);
                velocity.Add(sinHeadAngle > 0 ? Front.Velocity[i] / sinHeadAngle : 0);
            }
            lastEnd = s.End;
        }

        return new PositionVelocityData(travel.ToArray(), velocity.ToArray());
    }

    private static Func<double, double> FitPolynomial(double[] x, double[] y)
    {
        if (x.Length == 0 || y.Length == 0)
            return _ => 0.0;
        if (x.Length == 1)
            return _ => y[0];

        var x0 = x[0];
        var hasSpread = false;
        for (var i = 1; i < x.Length; i++)
        {
            if (Math.Abs(x[i] - x0) > 1e-9)
            {
                hasSpread = true;
                break;
            }
        }
        if (!hasSpread)
        {
            var mean = y.Average();
            return _ => mean;
        }

        static (double a, double b, bool ok) SolveWeightedLinear(double[] xs, double[] ys, double[] w)
        {
            double sw = 0, swx = 0, swy = 0, swxx = 0, swxy = 0;
            for (var i = 0; i < xs.Length; i++)
            {
                var wi = w[i];
                var xi = xs[i];
                var yi = ys[i];
                sw += wi;
                swx += wi * xi;
                swy += wi * yi;
                swxx += wi * xi * xi;
                swxy += wi * xi * yi;
            }

            var det = sw * swxx - swx * swx;
            if (!(sw > 0) || Math.Abs(det) <= 1e-12) return (0, 0, false);
            var slope = (sw * swxy - swx * swy) / det;
            var intercept = (swy - slope * swx) / sw;
            return (intercept, slope, double.IsFinite(intercept) && double.IsFinite(slope));
        }

        var weights = new double[x.Length];
        Array.Fill(weights, 1.0);
        var (a, b, ok) = SolveWeightedLinear(x, y, weights);
        if (!ok)
        {
            var coefficients = Fit.Polynomial(x, y, 1);
            return t => coefficients[1] * t + coefficients[0];
        }

        // Huber IRLS linear fit: retains ~95% efficiency under normal scatter while resisting
        // leverage from isolated extreme rock-strike or contact-loss strokes at deep travel.
        if (x.Length >= 4)
        {
            var absRes = new double[x.Length];
            var sorted = new double[x.Length];
            for (var iter = 0; iter < 8; iter++)
            {
                for (var i = 0; i < x.Length; i++)
                {
                    var r = Math.Abs(y[i] - (b * x[i] + a));
                    absRes[i] = r;
                    sorted[i] = r;
                }

                Array.Sort(sorted);
                var mid = sorted.Length / 2;
                var mad = (sorted.Length & 1) == 1
                    ? sorted[mid]
                    : 0.5 * (sorted[mid - 1] + sorted[mid]);
                var sigma = 1.4826 * mad;
                if (!(sigma > 1e-6)) break;

                var delta = 1.345 * sigma;
                for (var i = 0; i < x.Length; i++)
                    weights[i] = absRes[i] <= delta ? 1.0 : delta / absRes[i];

                var (na, nb, nextOk) = SolveWeightedLinear(x, y, weights);
                if (!nextOk) break;
                var converged = Math.Abs(na - a) < 1e-6 && Math.Abs(nb - b) < 1e-6;
                a = na;
                b = nb;
                if (converged) break;
            }
        }

        return t => b * t + a;
    }

    /// <summary>
    /// Normalizes <see cref="BalanceData.MeanSignedDeviation"/> as a percentage of the larger
    /// side's 95th-percentile stroke velocity magnitude instead of the single-stroke absolute
    /// maximum, preventing one extreme rock hit or glitch from collapsing the reported MSD.
    /// </summary>
    public static double CalculateBalanceMsdPercent(BalanceData balance)
    {
        static double P95Abs(IReadOnlyList<double> velocities)
        {
            if (velocities.Count == 0) return 0.0;
            var abs = new double[velocities.Count];
            var n = 0;
            for (var i = 0; i < velocities.Count; i++)
            {
                var v = Math.Abs(velocities[i]);
                if (double.IsFinite(v)) abs[n++] = v;
            }
            if (n == 0) return 0.0;
            Array.Sort(abs, 0, n);
            if (n == 1) return abs[0];
            var rank = 0.95 * (n - 1);
            var lo = (int)Math.Floor(rank);
            var hi = Math.Min(n - 1, lo + 1);
            return abs[lo] + (abs[hi] - abs[lo]) * (rank - lo);
        }

        var scale = Math.Max(P95Abs(balance.FrontVelocity), P95Abs(balance.RearVelocity));
        return scale > 1e-6 ? balance.MeanSignedDeviation / scale * 100.0 : 0.0;
    }

    private (double[], double[]) TravelVelocity(SuspensionType suspensionType, BalanceType balanceType)
    {
        var suspension = suspensionType == SuspensionType.Front ? Front : Rear;
        var travelMax = suspensionType == SuspensionType.Front ? Linkage.MaxFrontTravel : Linkage.MaxRearTravel;
        var strokes = balanceType == BalanceType.Compression
            ? suspension.Strokes.Compressions
            : suspension.Strokes.Rebounds;

        var t = new List<double>();
        var v = new List<double>();

        foreach (var s in strokes)
        {
            t.Add(travelMax > 0 ? s.Stat.MaxTravel / travelMax * 100 : 0.0);

            // Rebound velocities are negative, compression velocities are positive.
            v.Add(s.Stat.MaxVelocity);
        }

        var tArray = t.ToArray();
        var vArray = v.ToArray();

        Array.Sort(tArray, vArray);

        return (tArray, vArray);
    }

    public BalanceData CalculateBalance(BalanceType type) =>
        Memo($"balance/{type}", () => CalculateBalanceCore(type));

    private BalanceData CalculateBalanceCore(BalanceType type)
    {
        var frontTravelVelocity = TravelVelocity(SuspensionType.Front, type);
        var rearTravelVelocity = TravelVelocity(SuspensionType.Rear, type);

        var frontPoly = FitPolynomial(frontTravelVelocity.Item1, frontTravelVelocity.Item2);
        var rearPoly = FitPolynomial(rearTravelVelocity.Item1, rearTravelVelocity.Item2);

        // Evaluate the front/rear fit difference only over the travel%-range actually
        // covered by BOTH suspensions, so the MSD is not dominated by extrapolation into
        // unoccupied travel ranges. TravelVelocity returns the travel% arrays sorted ascending.
        var frontT = frontTravelVelocity.Item1;
        var rearT = rearTravelVelocity.Item1;
        double msd;
        if (frontT.Length == 0 || rearT.Length == 0)
        {
            msd = 0;
        }
        else
        {
            var lo = Math.Max(frontT[0], rearT[0]);
            var hi = Math.Min(frontT[^1], rearT[^1]);
            if (lo >= hi)
            {
                msd = 0;
            }
            else
            {
                var evalPoints = Enumerable.Range(0, 100).Select(i => lo + (hi - lo) * (i + 0.5) / 100.0).ToArray();
                msd = evalPoints.Average(t => frontPoly(t) - rearPoly(t));
            }
        }

        return new BalanceData(
            [.. frontTravelVelocity.Item1],
            [.. frontTravelVelocity.Item2],
            frontTravelVelocity.Item1.Select(t => frontPoly(t)).ToList(),
            [.. rearTravelVelocity.Item1],
            [.. rearTravelVelocity.Item2],
            rearTravelVelocity.Item1.Select(t => rearPoly(t)).ToList(),
            msd);
    }

    #endregion

    #region Spectrum / balance metrics

    private const int AutoSpectrumTargetSegments = 8;
    // Exclude nearly-silent trailhead/standing segments (< 0.5 % of peak segment variance,
    // i.e. RMS < 7 % of peak riding RMS) so idle stretches don't dilute Welch ASD levels in
    // Compare mode. Dimensionless and relative, so low-amplitude synthetic signals still pass.
    private const double AutoSpectrumActiveVarianceFrac = 0.005;

    internal static int ResolveAutoSpectrumSegmentLength(int n, int sampleRate, int maxSegLen = 8192)
    {
        if (n < 64 || sampleRate <= 0 || maxSegLen < 64) return 0;

        // Snap maxSegLen down to a power of two so Fourier.Forward always uses radix-2 FFT.
        int segLen = 64;
        while (segLen * 2 <= maxSegLen) segLen *= 2;

        // Cap segment duration (~10.5 s) so lower sample rates don't get 40 s segments.
        while (segLen >= 128 && (double)segLen / sampleRate > CrossSpectrumMaxDurationSec)
            segLen /= 2;

        // Minimum preferred duration (~2 s ⇒ Δf ≤ 0.5 Hz) to resolve the body resonance band.
        int minPreferred = 64;
        while (minPreferred < segLen && (double)minPreferred / sampleRate < CrossSpectrumMinPreferredDurationSec)
            minPreferred *= 2;
        if (minPreferred > segLen) minPreferred = segLen;

        static int SegmentCount(int len, int sl)
        {
            int step = sl / 2;
            return len >= sl && step > 0 ? (len - sl) / step + 1 : 0;
        }

        // Trade excess resolution for averaging until ≥ 8 half-overlapping segments fit.
        while (segLen > minPreferred && SegmentCount(n, segLen) < AutoSpectrumTargetSegments)
            segLen /= 2;

        // On very short signals keep halving down to 64 until ≥ 2 segments fit (or 1 if 64..95).
        while (segLen >= 128 && segLen + segLen / 2 > n)
            segLen /= 2;
        if (segLen > n) return 0;
        return segLen;
    }

    // Welch's method: periodic Hann window (DFT-even), 50% overlap, averaged across active
    // segments with true Amplitude Spectral Density (ASD) scaling 2/(fs·Σw²), returning
    // (frequencies in Hz, single-sided ASD in mm/√Hz). True ASD scaling is invariant to segment
    // length and sample rate — eliminating the +3 dB discontinuity at 10 Hz between the 1–10 Hz
    // (8192) and 10–100 Hz (4096) plots and making Compare spectra directly comparable across
    // different crop lengths and sample rates. Empty arrays if signal is too short.
    public static TravelSpectrum ComputeWelchSpectrum(double[] signal, int sampleRate, int segLen = 8192)
    {
        if (signal == null || sampleRate <= 0) return new TravelSpectrum([], []);

        int n = signal.Length;
        segLen = ResolveAutoSpectrumSegmentLength(n, sampleRate, segLen);
        if (segLen < 64) return new TravelSpectrum([], []);

        var window = Window.HannPeriodic(segLen);
        double winSumSq = 0;
        for (int i = 0; i < segLen; i++) winSumSq += window[i] * window[i];

        int step = segLen / 2;
        int bins = segLen / 2;
        int totalSegs = (n - segLen) / step + 1;
        var segMeans = new double[totalSegs];
        var segVars = new double[totalSegs];
        double maxVar = 0;

        for (int m = 0, start = 0; m < totalSegs; m++, start += step)
        {
            double mean = 0;
            for (int i = 0; i < segLen; i++) mean += signal[start + i];
            mean /= segLen;
            segMeans[m] = mean;

            double v = 0;
            for (int i = 0; i < segLen; i++)
            {
                double d = signal[start + i] - mean;
                v += d * d;
            }
            v /= segLen;
            segVars[m] = v;
            if (v > maxVar) maxVar = v;
        }

        double varFloor = maxVar > 1e-18 ? AutoSpectrumActiveVarianceFrac * maxVar : 0.0;
        var avgPower = new double[bins];
        int segCount = 0;
        var buffer = new Complex[segLen];

        for (int m = 0, start = 0; m < totalSegs; m++, start += step)
        {
            if (maxVar > 1e-18 && segVars[m] < varFloor) continue;
            double mean = segMeans[m];

            for (int i = 0; i < segLen; i++)
                buffer[i] = new Complex((signal[start + i] - mean) * window[i], 0);

            Fourier.Forward(buffer, FourierOptions.NoScaling);

            for (int k = 0; k < bins; k++)
            {
                double re = buffer[k].Real, im = buffer[k].Imaginary;
                avgPower[k] += re * re + im * im;
            }
            segCount++;
        }

        if (segCount == 0) return new TravelSpectrum([], []);

        double powerScale = 2.0 / (sampleRate * winSumSq);
        double dF = (double)sampleRate / segLen;

        var freqs = new double[bins];
        var amps = new double[bins];
        for (int k = 0; k < bins; k++)
        {
            freqs[k] = k * dF;
            var psd = (avgPower[k] / segCount) * powerScale;
            amps[k] = Math.Sqrt(psd);
        }
        return new TravelSpectrum(freqs, amps);
    }

    private const int CrossSpectrumTargetSegments = 12;
    private const double CrossSpectrumMaxDurationSec = 10.5;
    private const double CrossSpectrumMinPreferredDurationSec = 2.0;

    internal static int ResolveCrossSpectrumSegmentLength(int n, int sampleRate, int maxSegLen = 8192)
    {
        if (n <= 0 || sampleRate <= 0 || maxSegLen < 64) return 0;

        int segLen = maxSegLen;
        // Cap segment duration so lower sample rates (e.g. 200 Hz) don't get 40 s segments.
        while (segLen >= 128 && (double)segLen / sampleRate > CrossSpectrumMaxDurationSec)
            segLen /= 2;

        // Minimum preferred segment length (~2 s ⇒ Δf ≤ 0.5 Hz) so the narrowest body band
        // [1.0, 1.6] Hz (DH) always retains at least one interior frequency bin.
        int minPreferred = 64;
        while (minPreferred < segLen && (double)minPreferred / sampleRate < CrossSpectrumMinPreferredDurationSec)
            minPreferred *= 2;
        if (minPreferred > segLen) minPreferred = segLen;

        static int SegmentCount(int len, int sl)
        {
            int step = sl / 2;
            return len >= sl && step > 0 ? (len - sl) / step + 1 : 0;
        }

        // Trade excess frequency resolution for statistical averaging until at least
        // CrossSpectrumTargetSegments (12) half-overlapping segments fit (n_d ≈ 11.4 ⇒
        // γ²_95 ≈ 0.25 and pure-noise E[γ²] ≈ 0.088 < 0.10). This removes the non-monotonic
        // K=2 cliff at n = 1.5·maxSegLen where adding one sample doubled segLen and drove the
        // 95 % noise floor from 0.65 up to 0.96.
        while (segLen > minPreferred && SegmentCount(n, segLen) < CrossSpectrumTargetSegments)
            segLen /= 2;

        // For very short signals (< ~3 s), keep halving down to 64 until ≥2 segments fit.
        while (segLen >= 128 && segLen + segLen / 2 > n)
            segLen /= 2;

        if ((segLen & 1) != 0) segLen--;
        if (segLen < 64 || segLen + segLen / 2 > n) return 0;
        return segLen;
    }

    // Welch cross-spectrum + per-axis auto-spectra computed in a single pass with the
    // same windowing/segmentation as ComputeWelchSpectrum. Returns averaged Pxx, Pyy
    // (real, single-sided power spectral density in mm²/Hz) and the complex cross spectral
    // density Pxy. Scaled by 2/(fs·S2), S2 = Σw², so IntegrateBand over a band yields the signal
    // variance in that band. Every current consumer uses ratios only (coherence, band dB, modal
    // split), which are independent of the scale. Empty arrays if signals are too short or
    // mismatched.
    public static (double[] Freqs, double[] Pxx, double[] Pyy, Complex[] Pxy) ComputeWelchCrossSpectrum(
        double[] x, double[] y, int sampleRate, int segLen = 8192)
    {
        var (freqs, pxx, pyy, pxy, _) = ComputeWelchCrossSpectrumWithDof(x, y, sampleRate, segLen);
        return (freqs, pxx, pyy, pxy);
    }

    // Same Welch cross-spectrum pass, additionally returning the generalized Kish-Welch effective
    // degrees of freedom n_d weighted by each segment's [1, 6] Hz cross-band energy E_m = √(Ex·Ey).
    // For stationary signals (E_m = const) this reduces identically to Welch's formula
    // K / (1 + 2·ρ²·(K−1)/K); when idle/trailhead stretches are present (E_m ≈ 0) they no longer
    // inflate n_d and hide the true coherence noise floor.
    internal static (double[] Freqs, double[] Pxx, double[] Pyy, Complex[] Pxy, double EffectiveDof)
        ComputeWelchCrossSpectrumWithDof(double[] x, double[] y, int sampleRate, int segLen = 8192)
    {
        if (x == null || y == null || sampleRate <= 0 || x.Length != y.Length)
            return ([], [], [], [], 0.0);

        int n = x.Length;
        segLen = ResolveCrossSpectrumSegmentLength(n, sampleRate, segLen);
        if (segLen == 0) return ([], [], [], [], 0.0);

        var window = Window.HannPeriodic(segLen);
        int step = segLen / 2;
        double winSumSq = 0, lagged = 0;
        for (int i = 0; i < segLen; i++) winSumSq += window[i] * window[i];
        for (int i = 0; i + step < segLen; i++) lagged += window[i] * window[i + step];
        double rho = winSumSq > 0 ? lagged / winSumSq : 0.0;

        int bins = segLen / 2;
        double dF = (double)sampleRate / segLen;
        int dofBinLo = Math.Max(1, (int)Math.Ceiling(LagPhaseLowHz / dF));
        int dofBinHi = Math.Min(bins - 1, (int)Math.Floor(LagPhaseHighHz / dF));
        if (dofBinLo > dofBinHi) { dofBinLo = 1; dofBinHi = bins - 1; }

        var pxx = new double[bins];
        var pyy = new double[bins];
        var pxy = new Complex[bins];
        int segCount = 0;
        var segEnergy = new List<double>((n - segLen) / step + 1);
        var bx = new Complex[segLen];
        var by = new Complex[segLen];

        for (int start = 0; start + segLen <= n; start += step)
        {
            double mx = 0, my = 0;
            for (int i = 0; i < segLen; i++) { mx += x[start + i]; my += y[start + i]; }
            mx /= segLen; my /= segLen;

            for (int i = 0; i < segLen; i++)
            {
                bx[i] = new Complex((x[start + i] - mx) * window[i], 0);
                by[i] = new Complex((y[start + i] - my) * window[i], 0);
            }
            Fourier.Forward(bx, FourierOptions.NoScaling);
            Fourier.Forward(by, FourierOptions.NoScaling);

            double exBand = 0, eyBand = 0;
            for (int k = 0; k < bins; k++)
            {
                double mx2 = bx[k].Real * bx[k].Real + bx[k].Imaginary * bx[k].Imaginary;
                double my2 = by[k].Real * by[k].Real + by[k].Imaginary * by[k].Imaginary;
                pxx[k] += mx2;
                pyy[k] += my2;
                pxy[k] += bx[k] * Complex.Conjugate(by[k]);
                if (k >= dofBinLo && k <= dofBinHi)
                {
                    exBand += mx2;
                    eyBand += my2;
                }
            }
            segEnergy.Add(Math.Sqrt(exBand * eyBand));
            segCount++;
        }
        if (segCount == 0) return ([], [], [], [], 0.0);

        double powerScale = 2.0 / (sampleRate * winSumSq);
        var freqs = new double[bins];
        for (int k = 0; k < bins; k++)
        {
            freqs[k] = k * dF;
            pxx[k] = pxx[k] / segCount * powerScale;
            pyy[k] = pyy[k] / segCount * powerScale;
            pxy[k] = pxy[k] / segCount * powerScale;
        }

        double sumE = 0, sumE2 = 0, sumAdj = 0;
        for (int m = 0; m < segEnergy.Count; m++)
        {
            double e = segEnergy[m];
            sumE += e;
            sumE2 += e * e;
            if (m > 0) sumAdj += segEnergy[m - 1] * e;
        }
        double nominalDof = segCount / (1.0 + 2.0 * rho * rho * (segCount - 1) / segCount);
        double denomDof = sumE2 + 2.0 * rho * rho * sumAdj;
        double effectiveDof = denomDof > 0 && sumE > 0
            ? Math.Min(nominalDof, (sumE * sumE) / denomDof)
            : nominalDof;

        return (freqs, pxx, pyy, pxy, effectiveDof);
    }

    // Trapezoidal integration of a single-sided spectrum (e.g. Pxx) over [fLow, fHigh].
    public static double IntegrateBand(double[] freqs, double[] spectrum, double fLow, double fHigh)
    {
        if (freqs.Length < 2 || spectrum.Length != freqs.Length) return 0;
        double sum = 0;
        for (int i = 1; i < freqs.Length; i++)
        {
            double f0 = freqs[i - 1], f1 = freqs[i];
            if (f1 < fLow || f0 > fHigh) continue;
            double a = Math.Max(f0, fLow);
            double b = Math.Min(f1, fHigh);
            if (b <= a) continue;
            // linear interpolation of spectrum at [a, b]
            double s0 = spectrum[i - 1] + (spectrum[i] - spectrum[i - 1]) * (a - f0) / (f1 - f0);
            double s1 = spectrum[i - 1] + (spectrum[i] - spectrum[i - 1]) * (b - f0) / (f1 - f0);
            sum += 0.5 * (s0 + s1) * (b - a);
        }
        return sum;
    }

    // Mean magnitude-squared coherence over [fLow, fHigh].
    // γ²(f) = |Pxy|² / (Pxx · Pyy). Skips DC and uses bin centers within range.
    public static double? MeanCoherence(
        double[] freqs, double[] pxx, double[] pyy, Complex[] pxy, double fLow, double fHigh)
    {
        if (freqs.Length == 0 || pxy.Length != freqs.Length) return null;
        double sum = 0;
        int n = 0;
        for (int k = 1; k < freqs.Length; k++)
        {
            double f = freqs[k];
            if (f < fLow || f > fHigh) continue;
            double denom = pxx[k] * pyy[k];
            if (denom <= 1e-30) continue;
            double mag2 = pxy[k].Real * pxy[k].Real + pxy[k].Imaginary * pxy[k].Imaginary;
            double g2 = mag2 / denom;
            if (g2 > 1.0) g2 = 1.0;
            sum += g2;
            n++;
        }
        return n > 0 ? sum / n : (double?)null;
    }

    // Discipline-aware Low/Mid split frequency. Mid extends to 10 Hz, Wheel is 10–25 Hz,
    // and High is 25–50 Hz.
    public static double FrequencySplitFor(Discipline? d) => d switch
    {
        Discipline.XC       => 2.8,
        Discipline.Trail    => 2.4, // new
        Discipline.Downhill => 1.6,
        _                   => 2.0, // Enduro / default
    };

    // Derived from f = 15.76 / sqrt(sag_mm) using discipline vertical wheel travel & sag targets
    // (23–28 % front, 28–33 % rear, plus modest air-spring / damped velocity-domain headroom).
    // Front/Rear band midpoints sit 0.30–0.35 Hz apart, consistent with the FreqDiff ≤ 0.4 Hz target.
    public static (double FrontLo, double FrontHi, double RearLo, double RearHi) EigenfrequencyTargetBandFor(
        Discipline? d) => d switch
    {
        Discipline.XC       => (3.0, 3.6, 2.7, 3.2),
        Discipline.Trail    => (2.6, 3.2, 2.3, 2.8),
        Discipline.Downhill => (2.1, 2.6, 1.8, 2.2),
        _                   => (2.4, 2.9, 2.1, 2.6),
    };

    // Union body-resonance search band across front and rear (used when no axis is specified).
    public static (double MinHz, double MaxHz) BodyResonancePeakBandFor(Discipline? d)
    {
        var (fLo, fHi, rLo, rHi) = EigenfrequencyTargetBandFor(d);
        return (Math.Max(1.2, Math.Min(fLo, rLo) - 0.6), Math.Max(fHi, rHi) + 0.6);
    }

    // Per-side body-resonance search band: spans the side's green target band plus ±0.6 Hz
    // (covering the full ±0.5 Hz acceptable margin) floored at 1.2 Hz. Separate per-side bands
    // prevent soft DH rear setups (< 1.6 Hz) from being clipped while stopping rear peak detection
    // from wandering up into > 3.8 Hz mid-band chatter.
    public static (double MinHz, double MaxHz) BodyResonancePeakBandFor(Discipline? d, SuspensionType side)
    {
        var (fLo, fHi, rLo, rHi) = EigenfrequencyTargetBandFor(d);
        var (lo, hi) = side == SuspensionType.Front ? (fLo, fHi) : (rLo, rHi);
        return (Math.Max(1.2, lo - 0.6), hi + 0.6);
    }

    // Fractional-octave (~1/5 octave) Gaussian smoothing width in log2(f) for body-resonance
    // detection and velocity-spectrum envelope display. Suppresses single-bin Welch noise spikes
    // on broad damped suspension peaks (ζ ≈ 0.4–0.6) by 2–3× while preserving true peak location.
    internal const double VelocityPeakSmoothingOctaves = 0.18;
    private const double MinPeakProminenceDb = 0.4;

    /// <summary>
    /// Computes the log2-frequency Gaussian-smoothed velocity PSD in raw dB (10·log10((mm/s)²/Hz))
    /// over [minHz, maxHz]. Smoothing runs in linear POWER space (energy-conserving fractional-
    /// octave smoothing, immune to deep spectral notches) with 1/f_j density weighting so the
    /// Gaussian integral is unbiased in log-frequency despite linearly spaced FFT bins.
    /// </summary>
    internal static double[] SmoothVelocitySpectrumDb(
        TravelSpectrum spectrum,
        double minHz = 0.4,
        double maxHz = 15.0,
        double sigmaOctaves = VelocityPeakSmoothingOctaves)
    {
        var freqs = spectrum.Frequencies;
        var amps = spectrum.Amplitudes;
        int n = freqs.Length;
        var result = new double[n];
        if (n == 0) return result;

        const double floorRawDb = -120.0;
        var velPower = new double[n];
        var logF = new double[n];
        result[0] = floorRawDb;

        int loIdx = n, hiIdx = 0;
        for (int k = 1; k < n; k++)
        {
            double f = freqs[k];
            if (f <= 0) { result[k] = floorRawDb; continue; }
            logF[k] = Math.Log2(f);
            double v = amps[k] * 2.0 * Math.PI * f;
            double p = v * v;
            velPower[k] = p;
            result[k] = p > 1e-12 ? 10.0 * Math.Log10(p) : floorRawDb;
            if (f >= minHz && k < loIdx) loIdx = k;
            if (f <= maxHz) hiIdx = k;
        }

        if (loIdx > hiIdx || sigmaOctaves <= 0) return result;

        double invSigma = 1.0 / sigmaOctaves;
        for (int i = loIdx; i <= hiIdx; i++)
        {
            double lf = logF[i];
            double num = 0, den = 0;
            for (int j = loIdx; j <= hiIdx; j++)
            {
                double u = (logF[j] - lf) * invSigma;
                if (u < -3.5) continue;
                if (u > 3.5) break;
                double w = Math.Exp(-0.5 * u * u) / freqs[j];
                num += w * velPower[j];
                den += w;
            }
            if (den > 0)
            {
                double smP = num / den;
                result[i] = smP > 1e-12 ? 10.0 * Math.Log10(smP) : floorRawDb;
            }
        }
        return result;
    }

    // Body-resonance peak detection in the smoothed velocity-ASD domain.
    //
    // Multiplying travel ASD by 2πf removes the low-frequency 1/f-like slope; log2-frequency
    // Gaussian smoothing suppresses single-bin Welch noise spikes on the broad damped suspension
    // resonance (ζ ≈ 0.4–0.6). Only true interior local maxima with at least MinPeakProminenceDb
    // topological prominence are accepted — monotonic curves (overdamped suspension or dominant
    // out-of-band slope) return (NaN, 0) instead of pinning falsely onto fMin or fMax.
    // The returned amplitude is the smoothed travel-ASD amplitude at the interpolated vertex
    // (peakVel / (2π·peakF)), matching the API contract for velocity plots and PeakAmplitudeRatio.
    public static (double Frequency, double Amplitude) FindDominantPeak(
        TravelSpectrum spectrum, double fMin, double fMax)
    {
        var freqs = spectrum.Frequencies;
        var amps = spectrum.Amplitudes;
        int n = amps.Length;
        if (n < 4 || fMax <= fMin) return (double.NaN, 0);

        double smoothLo = Math.Max(0.3, fMin * 0.4);
        double smoothHi = Math.Max(15.0, fMax * 2.0);
        var sm = SmoothVelocitySpectrumDb(spectrum, smoothLo, smoothHi);

        int envLoIdx = 1;
        while (envLoIdx < n && freqs[envLoIdx] < smoothLo) envLoIdx++;
        int envHiIdx = n - 1;
        while (envHiIdx > 1 && freqs[envHiIdx] > smoothHi) envHiIdx--;

        double promLoHz = Math.Max(0.5, fMin * 0.6);
        double promHiHz = Math.Min(10.0, fMax * 1.6);

        int bestK = -1;
        double bestDb = double.NegativeInfinity;
        int searchStart = Math.Max(2, envLoIdx + 1);
        int searchEnd = Math.Min(n - 2, envHiIdx - 1);

        for (int k = searchStart; k <= searchEnd; k++)
        {
            double f = freqs[k];
            if (f < fMin || f > fMax) continue;
            if (sm[k] < sm[k - 1] || sm[k] < sm[k + 1]) continue;
            if (sm[k] == sm[k - 1] && sm[k] == sm[k + 1]) continue;

            // Topological prominence within [promLoHz, promHiHz]: ensures a real resonance hill,
            // rejecting monotonic slopes with tiny numerical ripples.
            double leftMin = sm[k];
            for (int j = k - 1; j >= envLoIdx && freqs[j] >= promLoHz; j--)
            {
                if (sm[j] > sm[k]) break;
                if (sm[j] < leftMin) leftMin = sm[j];
            }
            double rightMin = sm[k];
            for (int j = k + 1; j <= envHiIdx && freqs[j] <= promHiHz; j++)
            {
                if (sm[j] > sm[k]) break;
                if (sm[j] < rightMin) rightMin = sm[j];
            }
            double prominence = sm[k] - Math.Max(leftMin, rightMin);
            if (prominence < MinPeakProminenceDb) continue;

            if (sm[k] > bestDb)
            {
                bestDb = sm[k];
                bestK = k;
            }
        }

        if (bestK < 0) return (double.NaN, 0);

        double bestF = freqs[bestK];
        double peakVelDb = sm[bestK];

        // Sub-bin quadratic refinement on the smoothed velocity-dB curve.
        double alpha = sm[bestK - 1];
        double beta = sm[bestK];
        double gamma = sm[bestK + 1];
        double denom = alpha - 2.0 * beta + gamma;
        if (denom < 0)
        {
            double delta = 0.5 * (alpha - gamma) / denom;
            if (delta > -0.5 && delta < 0.5)
            {
                double dF = freqs[bestK + 1] - freqs[bestK];
                bestF = Math.Clamp(freqs[bestK] + delta * dF, fMin, fMax);
                peakVelDb = beta - 0.25 * (alpha - gamma) * delta;
            }
        }

        double peakVel = Math.Pow(10.0, peakVelDb / 20.0);
        double bestA = bestF > 0 ? peakVel / (2.0 * Math.PI * bestF) : 0.0;
        return (bestF, bestA);
    }

    // ---------------------------------------------------------------------------------------
    // Time-domain pitch attitude
    //
    // The chassis pitch is the angle between the front- and rear-axle contact heights. A naive
    // instantaneous rear[i]−front[i] is contaminated by wheelbase-traversal delay: the fork hits
    // a bump τ seconds before the rear wheel does, so a single ground feature shows up as two
    // out-of-phase pseudo-pitch spikes (zeitversetztes Heave, not real chassis pitch). τ sits
    // inside the pitch band (~1.3–3.3 Hz) and there is no speed channel, so τ is estimated from
    // the signals themselves and the rear is pulled forward by τ before differencing.
    // ---------------------------------------------------------------------------------------

    #region Memoization

    // Per-instance, thread-safe memo cells for derived analysis results that several plots and
    // CalculateBalanceMetrics request independently (plot-cache tasks run on up to 3 threads
    // against ONE shared TelemetryData). Private field ⇒ never MessagePack-serialized (explicit
    // [IgnoreMember] for clarity); null after deserialization and created on demand. Per-key
    // Lazy values give exactly-once computation without funneling independent computations
    // through a single lock. Memoized results are returned by reference — consumers must not
    // mutate them (all current consumers only read).
    [IgnoreMember]
    private ConcurrentDictionary<string, object>? memoCells;

    private T Memo<T>(string key, Func<T> factory)
    {
        var cells = LazyInitializer.EnsureInitialized(ref memoCells,
            static () => new ConcurrentDictionary<string, object>());
        var lazy = (Lazy<T>)cells.GetOrAdd(key,
            _ => new Lazy<T>(factory, LazyThreadSafetyMode.ExecutionAndPublication));
        return lazy.Value;
    }

    /// <summary>
    /// Shared Whittaker-Henderson smoother with the velocity-pipeline parameters. One factored
    /// matrix serves every equal-length travel smoothing on this instance.
    /// </summary>
    internal WhittakerHendersonSmoother GetTravelSmoother() =>
        Memo("smoother/travel", () => new WhittakerHendersonSmoother(Parameters.WhOrder, Parameters.WhLambdaFor(SampleRate)));

    /// <summary>
    /// Shared strong WH smoother used by the acceleration displays (front and rear velocity have
    /// equal lengths, so both reuse one factored matrix).
    /// </summary>
    internal WhittakerHendersonSmoother GetAccelSmoother() =>
        Memo("smoother/accel", () => new WhittakerHendersonSmoother(Parameters.WhAccelOrder, Parameters.WhAccelLambdaFor(SampleRate)));

    public double[] CalculateAcceleration(SuspensionType side) =>
        Memo($"acceleration/{side}", () => CalculateAccelerationCore(side));

    private double[] CalculateAccelerationCore(SuspensionType side)
    {
        const double gravityMmPerS2 = 9806.65;
        var velocity = (side == SuspensionType.Front ? Front : Rear).Velocity;
        var n = velocity.Length;
        var acceleration = new double[n];
        if (n < 2) return acceleration;

        // Strong pre-smoothing suppresses high-frequency residue before the central difference;
        // this is the shared derivation used by every acceleration display and metric.
        var smoothed = GetAccelSmoother().Smooth(velocity);
        acceleration[0] = (smoothed[1] - smoothed[0]) * SampleRate / gravityMmPerS2;
        for (var i = 1; i < n - 1; i++)
            acceleration[i] = (smoothed[i + 1] - smoothed[i - 1]) * SampleRate / 2.0 / gravityMmPerS2;
        acceleration[n - 1] = (smoothed[n - 1] - smoothed[n - 2]) * SampleRate / gravityMmPerS2;
        return acceleration;
    }

    public SuspensionSignalMetrics CalculateSignalMetrics(SuspensionType side) =>
        Memo($"signalMetrics/{side}", () => CalculateSignalMetricsCore(side));

    private SuspensionSignalMetrics CalculateSignalMetricsCore(SuspensionType side)
    {
        var suspension = side == SuspensionType.Front ? Front : Rear;

        static SignalMetrics Calculate(double[] values, bool removeMean)
        {
            if (values.Length == 0) return new SignalMetrics(0, double.NaN);
            var mean = removeMean ? values.Average() : 0.0;
            var sumSq = 0.0;
            var peak = 0.0;
            foreach (var value in values)
            {
                var centered = value - mean;
                sumSq += centered * centered;
                peak = Math.Max(peak, Math.Abs(centered));
            }
            var rms = Math.Sqrt(sumSq / values.Length);
            return new SignalMetrics(rms, rms > 0 ? peak / rms : double.NaN);
        }

        return new SuspensionSignalMetrics(
            Calculate(suspension.Velocity, removeMean: false),
            Calculate(CalculateAcceleration(side), removeMean: false),
            Calculate(suspension.Travel, removeMean: true));
    }

    /// <summary>
    /// WH-smoothed full-length travel of one side (velocity-pipeline parameters), shared by the
    /// travel-over-time plots and the pitch computation.
    /// </summary>
    internal double[] GetSmoothedTravel(SuspensionType side) =>
        Memo($"smoothedTravel/{side}", () =>
            GetTravelSmoother().Smooth((side == SuspensionType.Front ? Front : Rear).Travel));

    /// <summary>
    /// Memoized Welch auto-spectrum of one side's travel (see ComputeWelchSpectrum). The same
    /// spectrum feeds the travel-FFT plot, the velocity-FFT plot (×2πf display transform) and
    /// the resonance-peak metrics.
    /// </summary>
    internal TravelSpectrum GetTravelSpectrum(SuspensionType side, int segLen = 8192) =>
        Memo($"spectrum/{side}/{segLen}", () =>
            ComputeWelchSpectrum((side == SuspensionType.Front ? Front : Rear).Travel, SampleRate, segLen));

    /// <summary>
    /// Memoized Welch cross-spectrum of front vs rear travel over the common length, including
    /// the generalized Kish-Welch effective degrees of freedom (see ComputeWelchCrossSpectrumWithDof).
    /// Passes the original arrays when lengths already match, avoiding two full-signal slice copies.
    /// </summary>
    internal (double[] Freqs, double[] Pxx, double[] Pyy, Complex[] Pxy, double EffectiveDof)
        GetCrossSpectrumWithDof(int segLen = 8192) =>
        Memo($"crossSpectrumDof/{segLen}", () =>
        {
            if (Front.Travel is not { Length: > 0 } || Rear.Travel is not { Length: > 0 })
                return (Array.Empty<double>(), Array.Empty<double>(), Array.Empty<double>(), Array.Empty<Complex>(), 0.0);
            int n = Math.Min(Front.Travel.Length, Rear.Travel.Length);
            var x = Front.Travel.Length == n ? Front.Travel : Front.Travel[..n];
            var y = Rear.Travel.Length == n ? Rear.Travel : Rear.Travel[..n];
            return ComputeWelchCrossSpectrumWithDof(x, y, SampleRate, segLen);
        });

    /// <summary>
    /// Memoized Welch cross-spectrum of front vs rear travel over the common length
    /// (see ComputeWelchCrossSpectrum), shared by lag estimation, the modal split and the
    /// band-energy/coherence metrics.
    /// </summary>
    internal (double[] Freqs, double[] Pxx, double[] Pyy, Complex[] Pxy) GetCrossSpectrum(int segLen = 8192)
    {
        var (cf, pxx, pyy, pxy, _) = GetCrossSpectrumWithDof(segLen);
        return (cf, pxx, pyy, pxy);
    }

    // Shared reliability threshold: when the 95 % coherence noise floor exceeds this value
    // (fewer than ~10 effective independent averages), cross-spectrum phase, band coherence and
    // modal energy split are dominated by small-sample noise and flagged low-confidence.
    public const double CoherenceReliabilityFloor = 0.30;

    /// <summary>
    /// Magnitude-squared coherence that two UNCORRELATED signals exceed with probability
    /// <paramref name="alpha"/> in the memoized front/rear cross-spectrum. Uses the generalized
    /// Kish-Welch effective degrees of freedom n_d from <see cref="GetCrossSpectrumWithDof"/>, so
    /// both overlapping segments and non-stationary idle stretches are accounted for:
    /// γ²_α = 1 − α^(1/(n_d − 1)). Returns 1 when the spectrum is unavailable or n_d ≤ 1.
    /// </summary>
    internal double CoherenceSignificanceLevel(double alpha = 0.05) =>
        Memo($"coherenceSignificance/{alpha}", () =>
        {
            var (cf, _, _, _, nd) = GetCrossSpectrumWithDof();
            if (cf.Length == 0 || nd <= 1.0) return 1.0;
            return 1.0 - Math.Pow(alpha, 1.0 / (nd - 1.0));
        });

    internal double CoherenceEffectiveDof() => GetCrossSpectrumWithDof().EffectiveDof;

    #endregion

    /// <summary>Front→rear traversal lag (rear lags front by this many samples) with a 0..1
    /// confidence and a determinability flag, estimated once and cached. determined=false means τ
    /// could not be pinned to a speed-plausible, coherent value; callers should treat lagSamples as 0
    /// ("no de-lag") rather than a real estimate.</summary>
    internal (int lagSamples, double conf, bool determined) GetFrontRearLag() =>
        Memo("frontRearLag", EstimateFrontRearLag);

    // Speed-plausible bounds for the traversal lag (m/s): τ = wheelbase / speed, so a 1.2 m
    // wheelbase implies τ ∈ [60, 600] ms. Anything outside means the estimate locked onto in-phase
    // heave (τ→0) or noise rather than the terrain traversal.
    private const double LagMinSpeedMs = 2.0;
    private const double LagMaxSpeedMs = 20.0;
    // Band isolating the terrain-following component for the cross-correlation: above the in-phase
    // body heave (τ≈0) and below the uncorrelated high-frequency wheel chatter.
    private const double LagBandLowHz = 3.0;
    private const double LagBandHighHz = 15.0;
    // Phase-slope fit band, anchored in the coherent body band [1, 6] Hz. The lower edge is kept at
    // 1 Hz on purpose: the in-phase heave that dominates there pins a heave-dominated trail's slope
    // to ~0/negative (⇒ "not determinable"), while a real traversal still shows a positive ramp. The
    // old [3, 10] Hz band drifted into the incoherent >6 Hz region, where unwrapping noise fabricated
    // a spurious positive slope (and an implausibly high speed). The coherence floor is the weight
    // cutoff below which a bin is wrapping noise. It deliberately stays fixed rather than following
    // CoherenceSignificanceLevel: on short sessions that level leaves only a few sparse bins, and a
    // single chance-coherent bin then dominates the pair fit (checked on the corpus: a stationary
    // bounce test became "determinable" at 0.19 s).
    private const double LagPhaseLowHz = 1.0;
    private const double LagPhaseHighHz = 6.0;
    private const double LagCoherenceFloor = 0.3;
    private const double LagCcPeakMin = 0.3;          // min normalised CC for the correlation to confirm

    // Estimates the front→rear traversal lag τ via two independent methods over a speed-plausible
    // search window [wheelbase/vmax, wheelbase/vmin]:
    //   1. Band-passed (3–15 Hz, common-mode heave removed) normalised cross-correlation — its peak
    //      lag is the terrain traversal; the peak value is the confidence.
    //   2. Cross-spectrum phase slope dφ/df = 2π·τ over the coherent band, fitted from wrapped
    //      phase differences between consecutive coherent bins (at these lags 2πfτ exceeds π
    //      within a few Hz, so absolute phase wraps; per-bin differences stay within (−π, π]).
    // Determinability is gated on the phase slope (positive, speed-plausible, coherent); the
    // correlation only confirms/refines it. Reports "not determinable" (τ=0) rather than inventing a
    // correction when the phase gives no usable estimate (e.g. heave-dominated trails).
    private (int lagSamples, double conf, bool determined) EstimateFrontRearLag()
    {
        if (!Front.Present || !Rear.Present ||
            Front.Travel is not { Length: > 0 } || Rear.Travel is not { Length: > 0 } ||
            SampleRate <= 0)
            return (0, 0, false);

        int n = Math.Min(Front.Travel.Length, Rear.Travel.Length);

        // Speed-plausible search window in samples. Without a wheelbase we cannot bound by speed,
        // so fall back to a broad 40–600 ms window and lean on coherence to stay honest.
        double wbM = Linkage is { Wheelbase: > 0 } ? Linkage.Wheelbase.Value / 1000.0 : 0.0;
        double tauMinSec = wbM > 0 ? wbM / LagMaxSpeedMs : 0.04;
        double tauMaxSec = wbM > 0 ? wbM / LagMinSpeedMs : 0.6;
        int lagMin = Math.Max(1, (int)Math.Round(tauMinSec * SampleRate));
        int lagMax = (int)Math.Round(tauMaxSec * SampleRate);
        if (lagMax > n / 2) lagMax = n / 2;
        if (lagMax < lagMin) return (0, 0, false);

        // --- Method 1: band-pass cross-correlation over the speed-plausible window ---------------
        var fbp = BandPassZeroPhase(Front.Travel[..n], SampleRate, LagBandLowHz, LagBandHighHz);
        var rbp = BandPassZeroPhase(Rear.Travel[..n], SampleRate, LagBandLowHz, LagBandHighHz);

        const int targetN = 100_000;
        int stride = n > targetN ? n / targetN : 1;
        double fNorm = 0, rNorm = 0;
        for (int i = 0; i < n; i += stride) { fNorm += fbp[i] * fbp[i]; rNorm += rbp[i] * rbp[i]; }
        double denom = Math.Sqrt(fNorm * rNorm);
        int ccLag = 0; double ccPeak = 0;
        if (denom > 1e-12)
        {
            // fbp/rbp are low-passed at 15 Hz (Nyquist 30 Hz), so scanning at ~120 Hz first
            // and refining every integer lag within +/- 2 coarse steps recovers the exact peak
            // with ~15-20x fewer multiply-adds than scanning every sample lag.
            int coarseStep = Math.Clamp(SampleRate / 120, 1, 8);
            if (coarseStep > 1 && lagMax - lagMin > coarseStep * 4)
            {
                int coarseStride = Math.Max(stride, coarseStep);
                int coarseLag = lagMin;
                double coarseBest = double.NegativeInfinity;
                for (int lag = lagMin; lag <= lagMax; lag += coarseStep)
                {
                    double s = 0;
                    for (int i = 0; i + lag < n; i += coarseStride) s += fbp[i] * rbp[i + lag];
                    if (s > coarseBest) { coarseBest = s; coarseLag = lag; }
                }

                int fineMin = Math.Max(lagMin, coarseLag - coarseStep * 2);
                int fineMax = Math.Min(lagMax, coarseLag + coarseStep * 2);
                for (int lag = fineMin; lag <= fineMax; lag++)
                {
                    double s = 0;
                    for (int i = 0; i + lag < n; i += stride) s += fbp[i] * rbp[i + lag];
                    double cc = s / denom;
                    if (cc > ccPeak) { ccPeak = cc; ccLag = lag; }
                }
            }
            else
            {
                for (int lag = lagMin; lag <= lagMax; lag++)
                {
                    double s = 0;
                    for (int i = 0; i + lag < n; i += stride) s += fbp[i] * rbp[i + lag];
                    double cc = s / denom;
                    if (cc > ccPeak) { ccPeak = cc; ccLag = lag; }
                }
            }
        }
        double ccTauSec = (double)ccLag / SampleRate;

        // --- Method 2: free-intercept circular phasor-ML delay over the coherent band ------------
        // Replaces the earlier adjacent-bin wrapped-difference regression: in a contiguous band,
        // summing (φ_i − φ_{i−1})·Δf telescopes so interior bins cancel out and the slope depends
        // mostly on the two boundary bins. Maximising the complex resultant magnitude
        //   R(τ) = |Σ w_k · exp(i·(φ_k − 2π·f_k·τ))| / Σ w_k
        // over [−τmax, +τmax] uses every coherent bin without phase unwrapping or gap skipping,
        // weights bins by inverse phase variance γ²/(1 − min(γ², 0.90)) (Hannan-Thomson / Bendat-
        // Piersol), and cleanly places both pure heave (φ ≈ 0) and pure anti-phase pitch (φ ≈ ±π)
        // near τ = 0 (rejected by the speed-plausible range and |φ₀| gate).
        double phaseTauSec = double.NaN;
        bool phaseOk = false;
        var (cf, pxx, pyy, pxy) = GetCrossSpectrum();
        if (cf.Length > 2)
        {
            var pf = new List<double>();
            var pp = new List<double>();
            var pw = new List<double>();
            double wSum = 0;
            for (int k = 1; k < cf.Length; k++)
            {
                double freq = cf[k];
                if (freq < LagPhaseLowHz || freq > LagPhaseHighHz) continue;
                double d = pxx[k] * pyy[k];
                double g2 = d > 1e-30 ? (pxy[k].Real * pxy[k].Real + pxy[k].Imaginary * pxy[k].Imaginary) / d : 0.0;
                if (g2 > 1.0) g2 = 1.0;
                if (g2 < LagCoherenceFloor) continue;

                double w = g2 / (1.0 - Math.Min(g2, 0.90));
                pf.Add(freq);
                // Pxy = X·conj(Y); rear (Y) lagging front (X) by τ ⇒ φ = +2π·f·τ.
                pp.Add(Math.Atan2(pxy[k].Imaginary, pxy[k].Real));
                pw.Add(w);
                wSum += w;
            }

            if (pf.Count >= 4 && pf[^1] - pf[0] >= 0.5 && wSum > 0)
            {
                (double r, double phi0) EvalTau(double tau)
                {
                    double zr = 0, zi = 0;
                    for (int i = 0; i < pf.Count; i++)
                    {
                        double ang = pp[i] - 2.0 * Math.PI * pf[i] * tau;
                        zr += pw[i] * Math.Cos(ang);
                        zi += pw[i] * Math.Sin(ang);
                    }
                    return (Math.Sqrt(zr * zr + zi * zi) / wSum, Math.Atan2(zi, zr));
                }

                // Coarse 2 ms scan across [−τmax, +τmax], then 0.2 ms refinement around the peak.
                const double coarseStepSec = 0.002;
                const double fineStepSec = 0.0002;
                int nSteps = Math.Max(1, (int)Math.Ceiling(tauMaxSec / coarseStepSec));
                double bestTau = 0, bestR = -1, bestPhi0 = 0;
                for (int s = -nSteps; s <= nSteps; s++)
                {
                    double tau = Math.Clamp(s * coarseStepSec, -tauMaxSec, tauMaxSec);
                    var (r, phi0) = EvalTau(tau);
                    if (r > bestR) { bestR = r; bestTau = tau; bestPhi0 = phi0; }
                }

                double refineLo = Math.Max(-tauMaxSec, bestTau - coarseStepSec * 1.5);
                double refineHi = Math.Min(tauMaxSec, bestTau + coarseStepSec * 1.5);
                for (double tau = refineLo; tau <= refineHi + 1e-9; tau += fineStepSec)
                {
                    var (r, phi0) = EvalTau(tau);
                    if (r > bestR) { bestR = r; bestTau = tau; bestPhi0 = phi0; }
                }

                // Compare against zero-lag in-phase heave (φ(f) = 0). Small bin counts get a
                // stricter resultant floor to prevent multiple-testing across the τ grid from
                // locking onto sparse chance-coherent bins.
                double rHeave0 = 0;
                for (int i = 0; i < pf.Count; i++) rHeave0 += pw[i] * Math.Cos(pp[i]);
                rHeave0 /= wSum;
                double rMin = Math.Max(0.75, 0.95 - 0.025 * Math.Max(0, pf.Count - 4));

                phaseTauSec = bestTau;
                phaseOk = bestTau >= tauMinSec && bestTau <= tauMaxSec
                          && bestR >= rMin
                          && Math.Abs(bestPhi0) <= Math.PI / 3.0
                          && bestR - rHeave0 >= 0.05;
            }
        }

        // --- Decision: the phase slope is primary; the correlation only confirms ----------------
        // A real front→rear traversal shows a positive, speed-plausible phase ramp in the coherent
        // body band. That is the only physically meaningful evidence, so it gates determinability.
        // The band-pass correlation merely *confirms* (blends when it agrees) — it is never trusted
        // on its own, because on heave-dominated trails it locks onto incidental short-lag
        // correlation and would fabricate an implausibly high speed. No usable phase ⇒ "lag n/a".
        // Caveat: with mixed heave + traversal content the cross-spectrum phase lies power-weighted
        // between 0 (pure in-phase heave) and 2π·f·τ (pure traversal), so the fitted τ is a lower
        // bound on the true traversal delay. Consequently the modal-split de-lag (CalculateModalSpectrum)
        // removes traversal pseudo-pitch only partially, and any wheelbase/τ speed readout
        // overestimates the effective speed.
        if (!phaseOk) return (0, ccPeak, false);

        bool ccConfirms = ccPeak >= LagCcPeakMin && ccLag >= lagMin && ccLag <= lagMax
                          && Math.Abs(phaseTauSec - ccTauSec) <= Math.Max(0.04, 0.3 * phaseTauSec);
        double chosenSec = ccConfirms ? 0.5 * (phaseTauSec + ccTauSec) : phaseTauSec;

        int lagSamples = (int)Math.Round(chosenSec * SampleRate);
        if (lagSamples < 1) return (0, ccPeak, false);
        return (lagSamples, ccPeak, true);
    }

    // Zero-phase band-pass: difference of two zero-phase low-passes, keeping [fLow, fHigh] with no
    // group delay (so it cannot bias the lag estimate).
    private static double[] BandPassZeroPhase(double[] x, int sampleRate, double fLow, double fHigh)
    {
        var lo = LowPassZeroPhase(x, sampleRate, fLow);
        var hi = LowPassZeroPhase(x, sampleRate, fHigh);
        var y = new double[x.Length];
        for (int i = 0; i < x.Length; i++) y[i] = hi[i] - lo[i];
        return y;
    }

    /// <summary>
    /// Chassis pitch attitude over time in degrees (nose-down positive, consistent with
    /// <c>HeadAngleShiftDeg</c>). The rear travel is pulled forward by the estimated
    /// front→rear lag, both signals are WH-smoothed, then
    /// <c>pitch(i) = −atan2(rear[i+τ] − front[i], wheelbase)</c>. Both travel arrays are vertical
    /// wheel travel (mm). Returns null without both suspensions or a wheelbase.
    /// </summary>
    public double[]? CalculatePitchDegrees() =>
        Memo("pitchDegrees", CalculatePitchDegreesCore);

    private double[]? CalculatePitchDegreesCore()
    {
        if (!Front.Present || !Rear.Present) return null;
        if (Front.Travel is not { Length: > 0 } || Rear.Travel is not { Length: > 0 }) return null;
        if (Linkage is not { Wheelbase: > 0 }) return null;
        double wb = Linkage.Wheelbase.Value;

        int n = Math.Min(Front.Travel.Length, Rear.Travel.Length);
        var (lag, _, _) = GetFrontRearLag();

        double[] f, r;
        if (Front.Travel.Length == n && Rear.Travel.Length == n)
        {
            // Equal-length case (the norm): reuse the shared smoothed-travel memos — smoothing
            // the [..n] slice of an equal-length array is identical to smoothing the full array.
            f = GetSmoothedTravel(SuspensionType.Front);
            r = GetSmoothedTravel(SuspensionType.Rear);
        }
        else
        {
            var smoother = new WhittakerHendersonSmoother(Parameters.WhOrder, Parameters.WhLambdaFor(SampleRate));
            f = smoother.Smooth(Front.Travel[..n]);
            r = smoother.Smooth(Rear.Travel[..n]);
        }

        // The last `lag` samples have no rear counterpart, so the series is truncated there.
        // Clamping the shifted index instead would difference the moving front against a frozen
        // rear[n−1] and fabricate a pitch ramp at the end of the recording — inside the stats
        // windows and visible in the plot.
        int m = n - lag;
        if (m < 2) return null;
        var pitch = new double[m];
        for (int i = 0; i < m; i++)
        {
            double dz = r[i + lag] - f[i];               // vertical rear − front (mm)
            pitch[i] = -Math.Atan2(dz, wb) * 180.0 / Math.PI;
        }

        // Band-limit to the rigid-body regime. The sprung mass can only pitch at low frequency
        // (around the body resonance); the full-bandwidth rear−front difference is dominated by
        // asynchronous wheel impacts (10–25 Hz), which are NOT chassis attitude. Low-passing here
        // makes σ a genuine "attitude constancy" measure and the plot read as attitude rather than
        // differential noise. The mean (μ) is preserved by the zero-phase average.
        return LowPassZeroPhase(pitch, SampleRate, PitchLowPassHz);
    }

    /// <summary>
    /// Pitch mean/spread statistics over the union of both ends' active stroke windows (front and
    /// rear Compressions + Rebounds). This is a chassis-attitude metric rather than a suspension
    /// travel statistic; including idle samples (both travels ≈ 0 ⇒ pitch ≈ 0) would dilute μ toward
    /// 0°. Falls back to all samples if no stroke selects any (e.g. no stroke data available).
    /// Returns null if pitch itself is unavailable.
    /// </summary>
    public (double Mean, double Std, double P5, double P95, double Min, double Max)? CalculatePitchStatistics() =>
        Memo("pitchStatistics", CalculatePitchStatisticsCore);

    private (double Mean, double Std, double P5, double P95, double Min, double Max)? CalculatePitchStatisticsCore()
    {
        var pitch = CalculatePitchDegrees();
        if (pitch is not { Length: > 0 }) return null;

        var mask = new bool[pitch.Length];
        var any = false;
        void Mark(Stroke[]? strokes, int offset = 0)
        {
            if (strokes is not { Length: > 0 }) return;
            foreach (var s in strokes)
            {
                if (s.End < s.Start) continue;
                int a = Math.Max(0, s.Start + offset);
                int b = Math.Min(pitch.Length - 1, s.End + offset);
                for (int i = a; i <= b; i++) { mask[i] = true; any = true; }
            }
        }
        // The pitch series is on the front timeline (CalculatePitchDegrees pulls the rear forward
        // by the traversal lag), so rear stroke windows must shift by −lag to mark the samples
        // where the rear's contribution actually appears — the same alignment CalculateGoutEvents
        // uses for its response windows. Front windows are already aligned.
        var (statsLag, _, _) = GetFrontRearLag();
        Mark(Front.Strokes?.Compressions);
        Mark(Front.Strokes?.Rebounds);
        Mark(Rear.Strokes?.Compressions, -statsLag);
        Mark(Rear.Strokes?.Rebounds, -statsLag);

        var values = any
            ? Enumerable.Range(0, pitch.Length).Where(i => mask[i]).Select(i => pitch[i]).ToArray()
            : pitch;
        if (values.Length == 0) return null;

        double mean = values.Average();
        double variance = 0;
        double min = values[0], max = values[0];
        for (int i = 0; i < values.Length; i++)
        {
            var d = values[i] - mean;
            variance += d * d;
            if (values[i] < min) min = values[i];
            if (values[i] > max) max = values[i];
        }
        variance /= values.Length;
        double std = Math.Sqrt(variance);

        var sorted = (double[])values.Clone();
        Array.Sort(sorted);
        double P(double p)
        {
            int cnt = sorted.Length;
            if (cnt == 1) return sorted[0];
            double rank = p / 100.0 * (cnt - 1);
            int lo = (int)Math.Floor(rank), hi = (int)Math.Ceiling(rank);
            if (lo == hi) return sorted[lo];
            double frac = rank - lo;
            return sorted[lo] + (sorted[hi] - sorted[lo]) * frac;
        }
        double p5 = P(5.0), p95 = P(95.0);

        return (mean, std, p5, p95, min, max);
    }

    // Rigid-body pitch low-pass cutoff (−3 dB), in Hz. Keeps the body resonance, strongly
    // attenuates the wheel band (10–25 Hz) and above.
    private const double PitchLowPassHz = 4.0;

    // Zero-phase low-pass: three cascaded centered moving averages (≈ Gaussian kernel, low
    // sidelobes). The window radius is derived from the sample rate, so the cutoff stays in Hz
    // regardless of device rate. Edges shrink the window to the available samples (no padding
    // artefacts, no Gibbs ringing).
    private static double[] LowPassZeroPhase(double[] x, int sampleRate, double cutoffHz)
    {
        if (x.Length < 3 || sampleRate <= 0 || cutoffHz <= 0) return (double[])x.Clone();
        int radius = (int)Math.Round(0.13 * sampleRate / cutoffHz);
        if (radius < 1) return (double[])x.Clone();
        var y = MovingAverageCentered(x, radius);
        y = MovingAverageCentered(y, radius);
        y = MovingAverageCentered(y, radius);
        return y;
    }

    private static double[] MovingAverageCentered(double[] x, int radius)
    {
        int n = x.Length;
        var prefix = new double[n + 1];
        for (int i = 0; i < n; i++) prefix[i + 1] = prefix[i] + x[i];
        var y = new double[n];
        for (int i = 0; i < n; i++)
        {
            int a = Math.Max(0, i - radius);
            int b = Math.Min(n - 1, i + radius);
            y[i] = (prefix[b + 1] - prefix[a]) / (b - a + 1);
        }
        return y;
    }

    /// <summary>
    /// Modal decomposition of the front/rear travel cross-spectrum: pitch (anti-phase) and heave
    /// (in-phase) power spectra, plus magnitude-squared coherence γ²(f) and cross phase φ(f) in
    /// degrees. Spp = (Pxx+Pyy−2·Re Pxy)/4, Shh = (Pxx+Pyy+2·Re Pxy)/4, computed on the τ-de-lagged
    /// cross spectrum (Pxy rotated by e^(−i2πfτ) before taking the real part) when the front→rear
    /// traversal lag is determinable, so the traversal delay does not masquerade as anti-phase
    /// (pitch) energy. When τ is not determinable the raw (non-rotated) split is used instead, and
    /// heave leaks into Spp with a sin²(π·f·τ) factor — the resulting fraction is only an upper
    /// bound on the true chassis-pitch energy (hence the metric is labelled "anti-phase energy", not
    /// "pitch energy"). Coherence and PhaseDeg are magnitude/angle of the RAW (non-rotated) Pxy —
    /// rotation does not change |Pxy|, and the displayed phase stays the honest measured phase.
    /// Null without enough data.
    /// </summary>
    public (double[] Freqs, double[] Coherence, double[] PhaseDeg, double[] PitchPsd, double[] HeavePsd)?
        CalculateModalSpectrum() =>
        Memo("modalSpectrum", CalculateModalSpectrumCore);

    private (double[] Freqs, double[] Coherence, double[] PhaseDeg, double[] PitchPsd, double[] HeavePsd)?
        CalculateModalSpectrumCore()
    {
        if (!Front.Present || !Rear.Present || SampleRate <= 0) return null;
        if (Front.Travel is not { Length: > 0 } || Rear.Travel is not { Length: > 0 }) return null;

        var (cf, pxx, pyy, pxy) = GetCrossSpectrum();
        if (cf.Length == 0) return null;

        var (lagSamples, _, lagDetermined) = GetFrontRearLag();
        double tau = lagDetermined && SampleRate > 0 ? (double)lagSamples / SampleRate : 0.0;

        int m = cf.Length;
        var coh = new double[m];
        var phase = new double[m];
        var spp = new double[m];
        var shh = new double[m];
        for (int k = 0; k < m; k++)
        {
            double re = pxy[k].Real, im = pxy[k].Imaginary;
            double d = pxx[k] * pyy[k];
            double g2 = d > 1e-30 ? (re * re + im * im) / d : 0.0;
            coh[k] = g2 > 1.0 ? 1.0 : g2;
            phase[k] = Math.Atan2(im, re) * 180.0 / Math.PI;

            // De-lag the real part used for the modal split only: rotate Pxy by e^(−i2πfτ) so the
            // front→rear traversal delay (a pure phase term) is removed before pitch/heave are
            // separated. Coherence and PhaseDeg above intentionally keep the raw (non-rotated) pxy.
            double reDelagged = re;
            if (tau != 0.0)
            {
                double ang = -2.0 * Math.PI * cf[k] * tau;
                reDelagged = re * Math.Cos(ang) - im * Math.Sin(ang);
            }
            spp[k] = Math.Max(0.0, (pxx[k] + pyy[k] - 2.0 * reDelagged) / 4.0);
            shh[k] = Math.Max(0.0, (pxx[k] + pyy[k] + 2.0 * reDelagged) / 4.0);
        }
        return (cf, coh, phase, spp, shh);
    }

    /// <summary>
    /// Shared anti-phase (pitch-mode) energy fraction ∫Spp / ∫(Spp+Shh) over the body band
    /// [1 Hz, fSplit], paired with whether front→rear traversal de-lagging was applied.
    /// </summary>
    internal (double Fraction, bool DeLagged)? CalculateAntiPhaseEnergyFraction(Discipline? discipline)
    {
        var modal = CalculateModalSpectrum();
        if (modal is not { } md) return null;
        double fSplit = FrequencySplitFor(discipline);
        var sum = new double[md.PitchPsd.Length];
        for (int k = 0; k < sum.Length; k++) sum[k] = md.PitchPsd[k] + md.HeavePsd[k];
        double ep = IntegrateBand(md.Freqs, md.PitchPsd, 1.0, fSplit);
        double et = IntegrateBand(md.Freqs, sum, 1.0, fSplit);
        if (et <= 1e-30) return null;
        var (_, _, lagDetermined) = GetFrontRearLag();
        return (ep / et, lagDetermined);
    }

    // G-out / big-load event gate: a compression qualifies when it is deep (≥ 45 % travel),
    // shows a real compression excursion (≥ 15 % of max travel above the prior 0.25 s baseline,
    // rejecting 2–3 mm chatter ripples while sitting deep in travel), and reaches at least 50 % of
    // that end's robust P90 stroke peak velocity. Using P90 instead of session-max makes the gate
    // immune to a single extreme square-edge rock strike (e.g. 14 m/s), which previously raised
    // the threshold so high that genuine G-outs and landings were dropped and introduced F/R
    // selection bias when only one wheel hit a sharp edge.
    private const double GoutDepthFrac = 0.45;
    private const double GoutVelQuantile = 0.90;
    private const double GoutVelFrac = 0.50;
    private const double GoutMinExcursionFrac = 0.15;
    private const double GoutExcursionLookbackSec = 0.25;
    private const double GoutSameSideNmsSec = 0.15;
    // Cross-end pairing window anchored on the stroke's travel peak (not Start): covers rear-first
    // jump landings (−0.12 s), simultaneous G-outs (0 s), and front→rear terrain hits (+τ + 0.08 s,
    // at least +0.20 s, capped at 0.50 s).
    private const double GoutRearFirstMarginSec = 0.12;
    private const double GoutFrontFirstMinReachSec = 0.20;
    private const double GoutFrontFirstLagMarginSec = 0.08;
    private const double GoutFrontFirstMaxReachSec = 0.50;
    // Below this many events the asymmetry headline is small-N noise and is shown as indicative only.
    public const int GoutMinReliableEvents = 12;
    // A paired G-out event counts as asymmetric when |front% − rear%| exceeds this many points.
    public const double GoutAsymmetryThresholdPp = 25.0;

    /// <summary>
    /// G-out load-symmetry events. Qualifying deep compressions (front or rear) are collapsed per
    /// side via non-maximum suppression at their travel peak, paired 1-to-1 across ends over a
    /// bidirectional window covering simultaneous G-outs, front-first terrain hits and rear-first
    /// landings, and for unmatched single-sided hits paired against the opposite end's peak travel
    /// in that same window. Returns each side's used travel (% of available). Null without both
    /// suspensions / geometry / strokes.
    /// </summary>
    public IReadOnlyList<(double FrontPct, double RearPct)>? CalculateGoutEvents() =>
        Memo("goutEvents", CalculateGoutEventsCore);

    private IReadOnlyList<(double FrontPct, double RearPct)>? CalculateGoutEventsCore()
    {
        if (!Front.Present || !Rear.Present || SampleRate <= 0) return null;
        if (Front.Travel is not { Length: > 0 } || Rear.Travel is not { Length: > 0 }) return null;
        var fStrokes = Front.Strokes?.Compressions;
        var rStrokes = Rear.Strokes?.Compressions;
        if (fStrokes is not { Length: > 0 } && rStrokes is not { Length: > 0 }) return null;
        double maxF = Linkage?.MaxFrontTravel ?? 0;
        double maxR = Linkage?.MaxRearTravel ?? 0;
        if (maxF <= 0 || maxR <= 0) return null;

        int n = Math.Min(Front.Travel.Length, Rear.Travel.Length);
        var (rawLag, _, lagDetermined) = GetFrontRearLag();
        int lag = lagDetermined ? Math.Max(0, rawLag) : 0;

        int lookback = Math.Max(1, (int)Math.Round(GoutExcursionLookbackSec * SampleRate));
        int sameSideNms = Math.Max(1, (int)Math.Round(GoutSameSideNmsSec * SampleRate));
        int rearFirstMargin = Math.Max(1, (int)Math.Round(GoutRearFirstMarginSec * SampleRate));
        int frontFirstReach = Math.Min(
            Math.Max(1, (int)Math.Round(GoutFrontFirstMaxReachSec * SampleRate)),
            Math.Max(
                lag + (int)Math.Round(GoutFrontFirstLagMarginSec * SampleRate),
                (int)Math.Round(GoutFrontFirstMinReachSec * SampleRate)));

        static double LinearPercentile(double[] sorted, double q)
        {
            int cnt = sorted.Length;
            if (cnt == 0) return 0;
            if (cnt == 1) return sorted[0];
            double rank = Math.Clamp(q, 0.0, 1.0) * (cnt - 1);
            int lo = (int)Math.Floor(rank), hi = (int)Math.Ceiling(rank);
            return lo == hi ? sorted[lo] : sorted[lo] + (sorted[hi] - sorted[lo]) * (rank - lo);
        }

        static double RobustVelocityRef(Stroke[]? strokes)
        {
            if (strokes is not { Length: > 0 }) return 0;
            var vels = new List<double>(strokes.Length);
            foreach (var s in strokes)
            {
                double v = s.Stat.MaxVelocity;
                if (double.IsFinite(v) && v > 0) vels.Add(v);
            }
            if (vels.Count == 0) return 0;
            var arr = vels.ToArray();
            Array.Sort(arr);
            return LinearPercentile(arr, GoutVelQuantile);
        }

        double WindowMax(double[] travel, int a, int b)
        {
            double mx = 0;
            for (int i = a; i <= b; i++) if (travel[i] > mx) mx = travel[i];
            return mx;
        }

        List<(int peakIdx, double peakPct)> ExtractPeaks(Stroke[]? strokes, double[] travel, double maxTravel, double velRef)
        {
            var candidates = new List<(int peakIdx, double peakPct)>();
            if (strokes is not { Length: > 0 } || velRef <= 0) return candidates;
            double depthFloor = GoutDepthFrac * maxTravel;
            double velFloor = GoutVelFrac * velRef;
            double excursionFloor = GoutMinExcursionFrac * maxTravel;

            foreach (var s in strokes)
            {
                if (s.End < s.Start || s.Start >= n || s.End < 0) continue;
                if (s.Stat.MaxVelocity < velFloor) continue;

                int start = Math.Max(0, s.Start);
                int end = Math.Min(n - 1, s.End);
                int peakIdx = start;
                double peakMm = travel[start];
                for (int i = start + 1; i <= end; i++)
                {
                    if (travel[i] > peakMm)
                    {
                        peakMm = travel[i];
                        peakIdx = i;
                    }
                }
                if (peakMm < depthFloor) continue;

                // Measure excursion above the minimum travel in [min(start, peak − lookback), peak].
                // Using the pre-peak lookback tolerates chatter-split strokes inside a single G-out
                // while rejecting micro-ripples occurring at steady deep travel.
                int exLo = Math.Max(0, Math.Min(start, peakIdx - lookback));
                double minPre = peakMm;
                for (int i = exLo; i <= peakIdx; i++)
                    if (travel[i] < minPre) minPre = travel[i];
                if (peakMm - minPre < excursionFloor) continue;

                candidates.Add((peakIdx, Math.Min(peakMm / maxTravel * 100.0, 100.0)));
            }

            if (candidates.Count <= 1) return candidates;

            // Greedy descending non-maximum suppression per side: collapses chatter-split sub-peaks
            // within ±sameSideNms into the deepest peak without ever chain-merging separate hits.
            candidates.Sort((a, b) =>
            {
                int cmp = b.peakPct.CompareTo(a.peakPct);
                return cmp != 0 ? cmp : a.peakIdx.CompareTo(b.peakIdx);
            });
            var kept = new List<(int peakIdx, double peakPct)>(candidates.Count);
            foreach (var c in candidates)
            {
                bool suppressed = false;
                for (int j = 0; j < kept.Count; j++)
                {
                    if (Math.Abs(c.peakIdx - kept[j].peakIdx) <= sameSideNms)
                    {
                        suppressed = true;
                        break;
                    }
                }
                if (!suppressed) kept.Add(c);
            }
            kept.Sort((a, b) => a.peakIdx.CompareTo(b.peakIdx));
            return kept;
        }

        double fVelRef = RobustVelocityRef(fStrokes);
        double rVelRef = RobustVelocityRef(rStrokes);
        var fPeaks = ExtractPeaks(fStrokes, Front.Travel, maxF, fVelRef);
        var rPeaks = ExtractPeaks(rStrokes, Rear.Travel, maxR, rVelRef);

        if (fPeaks.Count == 0 && rPeaks.Count == 0)
            return new List<(double FrontPct, double RearPct)>();

        // 1-to-1 pairing of front and rear qualifying peaks within the bidirectional window
        // dt = rearPeak − frontPeak ∈ [−rearFirstMargin, +frontFirstReach]. Scoring by
        // min(|dt|, |dt − lag|) pairs both simultaneous G-outs (dt ≈ 0) and traversal-delayed
        // terrain hits (dt ≈ +lag) cleanly without WindowMax spillover into neighbouring bumps.
        var pairs = new List<(int fi, int ri, int alignDist, int absDt)>();
        for (int fi = 0; fi < fPeaks.Count; fi++)
        {
            int fp = fPeaks[fi].peakIdx;
            for (int ri = 0; ri < rPeaks.Count; ri++)
            {
                int dt = rPeaks[ri].peakIdx - fp;
                if (dt < -rearFirstMargin) continue;
                if (dt > frontFirstReach) break; // rPeaks is sorted chronologically
                int absDt = Math.Abs(dt);
                int alignDist = lag > 0 ? Math.Min(absDt, Math.Abs(dt - lag)) : absDt;
                pairs.Add((fi, ri, alignDist, absDt));
            }
        }
        pairs.Sort((a, b) =>
        {
            int c = a.alignDist.CompareTo(b.alignDist);
            if (c != 0) return c;
            c = a.absDt.CompareTo(b.absDt);
            if (c != 0) return c;
            c = a.fi.CompareTo(b.fi);
            return c != 0 ? c : a.ri.CompareTo(b.ri);
        });

        var matchedF = new bool[fPeaks.Count];
        var matchedR = new bool[rPeaks.Count];
        var resolved = new List<(int sortIdx, double FrontPct, double RearPct)>();

        foreach (var (fi, ri, _, _) in pairs)
        {
            if (matchedF[fi] || matchedR[ri]) continue;
            matchedF[fi] = true;
            matchedR[ri] = true;
            resolved.Add((fPeaks[fi].peakIdx, fPeaks[fi].peakPct, rPeaks[ri].peakPct));
        }

        // Unmatched front-led events: read the actual rear peak across the full unclipped
        // bidirectional window (skipping events near recording edges where the window clips).
        for (int fi = 0; fi < fPeaks.Count; fi++)
        {
            if (matchedF[fi]) continue;
            int lo = fPeaks[fi].peakIdx - rearFirstMargin;
            int hi = fPeaks[fi].peakIdx + frontFirstReach;
            if (lo < 0 || hi > n - 1) continue;
            double rearMm = WindowMax(Rear.Travel, lo, hi);
            resolved.Add((fPeaks[fi].peakIdx, fPeaks[fi].peakPct, Math.Min(rearMm / maxR * 100.0, 100.0)));
        }

        // Unmatched rear-led events: mirror window on Front.Travel.
        for (int ri = 0; ri < rPeaks.Count; ri++)
        {
            if (matchedR[ri]) continue;
            int lo = rPeaks[ri].peakIdx - frontFirstReach;
            int hi = rPeaks[ri].peakIdx + rearFirstMargin;
            if (lo < 0 || hi > n - 1) continue;
            double frontMm = WindowMax(Front.Travel, lo, hi);
            resolved.Add((rPeaks[ri].peakIdx - lag, Math.Min(frontMm / maxF * 100.0, 100.0), rPeaks[ri].peakPct));
        }

        resolved.Sort((a, b) => a.sortIdx.CompareTo(b.sortIdx));
        var events = new List<(double FrontPct, double RearPct)>(resolved.Count);
        foreach (var e in resolved) events.Add((e.FrontPct, e.RearPct));
        return events;
    }

    public BalanceMetrics CalculateBalanceMetrics(Discipline? discipline = null)
    {
        double? fSag = null, rSag = null, sagDiff = null;
        double? fP95Pct = null, rP95Pct = null;
        int? fBO = null, rBO = null;
        double? compRatio = null, rebRatio = null;
        double? compMsd = null, rebMsd = null;
        double? fPeak = null, rPeak = null, fAmp = null, rAmp = null;
        double? freqDiff = null, ampRatio = null;
        double? lowEnergyDb = null, midEnergyDb = null, wheelEnergyDb = null, highEnergyDb = null;
        double? lowCoh = null, midCoh = null, wheelCoh = null, highCoh = null;
        double? haStaticDeg = null, haShiftDeg = null;
        double? frontRebCompP95 = null, rearRebCompP95 = null;
        double? frontTravelP95Median = null, rearTravelP95Median = null;
        double fSplit = FrequencySplitFor(discipline);
        var (frontPeakMinHz, frontPeakMaxHz) = BodyResonancePeakBandFor(discipline, SuspensionType.Front);
        var (rearPeakMinHz, rearPeakMaxHz) = BodyResonancePeakBandFor(discipline, SuspensionType.Rear);

        var maxF = Linkage?.MaxFrontTravel ?? 0;
        var maxR = Linkage?.MaxRearTravel ?? 0;

        static double? MeanTravelOverActiveStrokes(double[]? values, Strokes? strokes)
        {
            if (values is not { Length: > 0 } || strokes is null)
                return null;

            double sum = 0;
            var count = 0;
            void Accumulate(Stroke[]? list)
            {
                if (list is null) return;
                foreach (var stroke in list)
                {
                    if (stroke.End < stroke.Start || stroke.Start < 0 || stroke.End >= values.Length)
                        continue;
                    for (var i = stroke.Start; i <= stroke.End; i++)
                    {
                        sum += values[i];
                        count++;
                    }
                }
            }

            // Exclude Idlings (e.g. standing off-bike at the trailhead near 0% travel) so dynamic
            // SAG and EffectiveHeadAngle match the active-riding sample set used by PitchMeanDeg.
            Accumulate(strokes.Compressions);
            Accumulate(strokes.Rebounds);
            if (count == 0)
                Accumulate(strokes.Idlings);

            return count > 0 ? sum / count : null;
        }

        if (Front.Present)
        {
            var ts = CalculateDetailedTravelStatistics(SuspensionType.Front);
            if (maxF > 0)
            {
                var activeMeanF = MeanTravelOverActiveStrokes(Front.Travel, Front.Strokes);
                fSag = (activeMeanF ?? ts.Average) / maxF * 100.0;
                fP95Pct = ts.P95 / maxF * 100.0;
            }
            fBO = ts.Bottomouts;
            if (ts.Median > 1e-6) frontTravelP95Median = ts.P95 / ts.Median;
            var velocityP95 = CalculateVelocityPercentileStatistics(SuspensionType.Front);
            if (velocityP95.CompressionP95 > 1e-6)
                frontRebCompP95 = Math.Abs(velocityP95.ReboundP95) / velocityP95.CompressionP95;
        }
        if (Rear.Present)
        {
            var ts = CalculateDetailedTravelStatistics(SuspensionType.Rear);
            if (maxR > 0)
            {
                var activeMeanR = MeanTravelOverActiveStrokes(Rear.Travel, Rear.Strokes);
                rSag = (activeMeanR ?? ts.Average) / maxR * 100.0;
                rP95Pct = ts.P95 / maxR * 100.0;
            }
            rBO = ts.Bottomouts;
            if (ts.Median > 1e-6) rearTravelP95Median = ts.P95 / ts.Median;
            var velocityP95 = CalculateVelocityPercentileStatistics(SuspensionType.Rear);
            if (velocityP95.CompressionP95 > 1e-6)
                rearRebCompP95 = Math.Abs(velocityP95.ReboundP95) / velocityP95.CompressionP95;
        }
        if (fSag.HasValue && rSag.HasValue)
            sagDiff = Math.Abs(fSag.Value - rSag.Value);

        // Rear damper (shock-stroke) dynamic sag: mean shock stroke ÷ max shock stroke over the
        // same active-riding window used for rear WHEEL sag. The two differ because wheel travel is
        // a non-linear function of shock stroke (the leverage curve), so reporting both lets the
        // rider compare shock-side sag (what spring/pressure setup targets) with wheel-side sag.
        double? damperSag = null;
        var maxRStroke = Linkage?.MaxRearStroke ?? 0;
        var sanitizedRearShock = Rear.Present ? GetSanitizedRearShockTravel() : null;
        if (Rear.Present && sanitizedRearShock is { Length: > 0 } && maxRStroke > 0)
        {
            var activeMeanShock = MeanTravelOverActiveStrokes(sanitizedRearShock, Rear.Strokes);
            if (activeMeanShock.HasValue)
                damperSag = activeMeanShock.Value / maxRStroke * 100.0;
        }

        // Effective head angle under mean dynamic sag. Pitch (nose-down positive)
        // tips the front of the chassis down → head angle becomes steeper, so the
        // signed shift is −φ in degrees.
        if (Linkage is { Wheelbase: > 0 } && Linkage.MaxFrontStroke is > 0
            && maxR > 0 && fSag.HasValue && rSag.HasValue)
        {
            var haRad = Linkage.HeadAngle * Math.PI / 180.0;
            var sf = fSag.Value / 100.0 * Linkage.MaxFrontStroke.Value;
            var sr = rSag.Value / 100.0 * maxR;
            var phi = Math.Atan2(sr - sf * Math.Sin(haRad), Linkage.Wheelbase.Value);
            haStaticDeg = Linkage.HeadAngle;
            haShiftDeg = -phi * 180.0 / Math.PI;
        }

        if (Front.Present && Rear.Present)
        {
            var fv = CalculateVelocityStatistics(SuspensionType.Front);
            var rv = CalculateVelocityStatistics(SuspensionType.Rear);
            // Michelson-style imbalance index (F-R)/(F+R) — bounded in (-1, +1),
            // 0 = perfect balance, positive = front dominates, negative = rear dominates.
            var fc = fv.AverageCompression;
            var rc = rv.AverageCompression;
            if (fc + rc > 1e-6)
                compRatio = (fc - rc) / (fc + rc);
            var fr = Math.Abs(fv.AverageRebound);
            var rr = Math.Abs(rv.AverageRebound);
            if (fr + rr > 1e-6)
                rebRatio = (fr - rr) / (fr + rr);

            // Normalize MSD by the robust 95th-percentile stroke velocity scale (matches
            // BalancePlot's on-plot label, immune to single-stroke rock-strike outliers).
            try
            {
                var b = CalculateBalance(BalanceType.Compression);
                if (b.FrontVelocity.Count > 0 && b.RearVelocity.Count > 0)
                    compMsd = CalculateBalanceMsdPercent(b);
            }
            catch { /* not enough strokes for polynomial fit */ }
            try
            {
                var b = CalculateBalance(BalanceType.Rebound);
                if (b.FrontVelocity.Count > 0 && b.RearVelocity.Count > 0)
                    rebMsd = CalculateBalanceMsdPercent(b);
            }
            catch { /* not enough strokes for polynomial fit */ }
        }

        if (Front.Present && Front.Travel is { Length: >= 64 })
        {
            var spec = GetTravelSpectrum(SuspensionType.Front);
            if (spec.Amplitudes.Length > 0)
            {
                var (f, a) = FindDominantPeak(spec, frontPeakMinHz, frontPeakMaxHz);
                if (!double.IsNaN(f)) { fPeak = f; fAmp = a * 2.0 * Math.PI * f; }
            }
        }
        if (Rear.Present && Rear.Travel is { Length: >= 64 })
        {
            var spec = GetTravelSpectrum(SuspensionType.Rear);
            if (spec.Amplitudes.Length > 0)
            {
                var (f, a) = FindDominantPeak(spec, rearPeakMinHz, rearPeakMaxHz);
                if (!double.IsNaN(f)) { rPeak = f; rAmp = a * 2.0 * Math.PI * f; }
            }
        }
        if (fPeak.HasValue && rPeak.HasValue)
            freqDiff = Math.Abs(fPeak.Value - rPeak.Value);
        // Michelson-style imbalance index on the smoothed VELOCITY resonance peak amplitude
        // (matching the heights shown on the velocity spectrum plot, without the 1/f penalty that
        // comparing travel amplitude at differing front/rear eigenfrequencies introduced).
        if (fAmp.HasValue && rAmp.HasValue && fAmp.Value + rAmp.Value > 1e-9)
            ampRatio = (fAmp.Value - rAmp.Value) / (fAmp.Value + rAmp.Value);

        // Front/Rear frequency-balance: per-band energy ratio (dB) + magnitude-squared
        // coherence γ²(f). Four bands isolating distinct physical regimes:
        //   Low   [1.0, fSplit]  body / sprung-mass resonance
        //   Mid   [fSplit, 10]   transition / frame transmission
        //   Wheel [10, 25]       unsprung-mass / tire-stiffness resonance
        //   High  [25, 50]       above-resonance noise (spoke modes, drivetrain, frame chatter)
        double? coherenceNoiseLevel = null;
        if (Front.Present && Rear.Present
            && Front.Travel is { Length: > 0 } && Rear.Travel is { Length: > 0 })
        {
            var (cf, pxx, pyy, pxy) = GetCrossSpectrum();
            if (cf.Length > 0)
            {
                coherenceNoiseLevel = CoherenceSignificanceLevel();
                static double? RatioDb(double[] freqs, double[] f, double[] r, double lo, double hi)
                {
                    var ef = IntegrateBand(freqs, f, lo, hi);
                    var er = IntegrateBand(freqs, r, lo, hi);
                    if (ef <= 0 || er <= 0) return null;
                    return 10.0 * Math.Log10(ef / er);
                }
                lowEnergyDb   = RatioDb(cf, pxx, pyy, 1.0,    fSplit);
                midEnergyDb   = RatioDb(cf, pxx, pyy, fSplit, 10.0);
                wheelEnergyDb = RatioDb(cf, pxx, pyy, 10.0,   25.0);
                highEnergyDb  = RatioDb(cf, pxx, pyy, 25.0,   50.0);

                lowCoh   = MeanCoherence(cf, pxx, pyy, pxy, 1.0,    fSplit);
                midCoh   = MeanCoherence(cf, pxx, pyy, pxy, fSplit, 10.0);
                wheelCoh = MeanCoherence(cf, pxx, pyy, pxy, 10.0,   25.0);
                highCoh  = MeanCoherence(cf, pxx, pyy, pxy, 25.0,   50.0);
            }
        }

        // Time-domain pitch attitude (laufzeit-corrected) + modal energy split + G-out symmetry.
        double? pitchMeanDeg = null, pitchStabilityDeg = null, pitchModeEnergy = null, goutAsymPct = null;
        int? goutEventCount = null;
        bool? modalDeLagged = null;
        double? maxFrontTravelMm = maxF > 0 ? maxF : null;
        double? maxRearTravelMm = maxR > 0 ? maxR : null;
        double? wheelbaseMm = Linkage is { Wheelbase: > 0 } ? Linkage.Wheelbase : null;
        var frontVelocityShapeBeta = CalculateVelocityShapeBeta(SuspensionType.Front);
        var rearVelocityShapeBeta = CalculateVelocityShapeBeta(SuspensionType.Rear);

        if (Front.Present && Rear.Present)
        {
            var pitchStats = CalculatePitchStatistics();
            if (pitchStats is { } ps)
            {
                pitchMeanDeg = ps.Mean;
                pitchStabilityDeg = ps.Std;
            }

            if (CalculateAntiPhaseEnergyFraction(discipline) is { } antiPhase)
            {
                pitchModeEnergy = antiPhase.Fraction;
                modalDeLagged = antiPhase.DeLagged;
            }

            var gout = CalculateGoutEvents();
            goutEventCount = gout?.Count;
            if (gout is { Count: > 0 })
            {
                int asym = 0;
                foreach (var (fp, rp) in gout) if (Math.Abs(fp - rp) > GoutAsymmetryThresholdPp) asym++;
                goutAsymPct = 100.0 * asym / gout.Count;
            }
        }

        return new BalanceMetrics(
            fSag, rSag, sagDiff,
            fP95Pct, rP95Pct,
            fBO, rBO,
            compRatio, rebRatio,
            compMsd, rebMsd,
            fPeak, rPeak,
            freqDiff, ampRatio,
            lowEnergyDb, midEnergyDb, wheelEnergyDb, highEnergyDb,
            lowCoh, midCoh, wheelCoh, highCoh,
            fSplit,
            haStaticDeg, haShiftDeg,
            pitchMeanDeg, pitchStabilityDeg, pitchModeEnergy, goutAsymPct, goutEventCount,
            maxFrontTravelMm, maxRearTravelMm, wheelbaseMm,
            damperSag,
            frontVelocityShapeBeta, rearVelocityShapeBeta,
            Linkage?.MaxRearStroke, Linkage?.ShockWheelCoeffs,
            frontRebCompP95, rearRebCompP95,
            frontTravelP95Median, rearTravelP95Median,
            coherenceNoiseLevel, modalDeLagged);
    }

    #endregion
};
