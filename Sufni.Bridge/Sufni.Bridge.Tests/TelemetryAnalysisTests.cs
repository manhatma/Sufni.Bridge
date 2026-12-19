using System;
using System.Buffers.Binary;
using System.Linq;
using System.Text;
using Sufni.Bridge.Models.Telemetry;
using Xunit;

namespace Sufni.Bridge.Tests;

public class TelemetryAnalysisTests
{
    private static Linkage CreateLinearLinkage(double maxFrontTravel = 152.3, double maxRearStroke = 60.0)
    {
        // Linear 2.5:1 leverage ratio CSV so Linkage.Polynomial is deterministic.
        var csv = new StringBuilder();
        for (var wheel = 0.0; wheel <= maxRearStroke * 2.5; wheel += 10.0)
            csv.AppendLine($"{wheel:F1},2.5");
        return new Linkage(Guid.NewGuid(), "Test", 90.0, maxFrontTravel, maxRearStroke, 1250.0, csv.ToString())
        {
            MaxFrontTravel = maxFrontTravel
        };
    }

    [Fact]
    public void TravelHistogram_MaxTravelBoundaryFloat_IncludesBottomOutSamplesAndSetsProcessingVersion()
    {
        // 152.3 is one of the IEEE-754 values where (max / 20.0) * 20.0 < max by 1 ULP;
        // previously Digitize mapped exact-max samples to bin 20 (out of range for 20 bins).
        const double maxTravel = 152.3;
        const int sampleRate = 200;
        const int n = 400;
        var travel = new double[n];
        for (var i = 0; i < n; i++)
        {
            // Smooth cycle hitting exact bottom-out maxTravel at the peak.
            var phase = 2.0 * Math.PI * i / 100.0;
            travel[i] = Math.Min(maxTravel, 0.5 * (1.0 - Math.Cos(phase)) * (maxTravel + 5.0));
        }

        var data = new TelemetryData
        {
            Name = "BottomOutBoundary",
            SampleRate = sampleRate,
            Linkage = CreateLinearLinkage(maxFrontTravel: maxTravel),
            Front = new Suspension
            {
                Present = true,
                Travel = travel,
                ShockTravel = (double[])travel.Clone(),
                TravelPerLsb = 0.05,
                Strokes = new Strokes()
            },
            Rear = new Suspension { Present = false, Strokes = new Strokes() }
        };

        var cropped = data.CreateCroppedCopy(0, n);

        Assert.Equal(TelemetryData.CurrentProcessingVersion, cropped.ProcessingVersion);
        Assert.True(cropped.Front.Present);
        Assert.Equal(maxTravel, cropped.Front.TravelBins[^1]);

        var hist = cropped.CalculateTravelHistogram(SuspensionType.Front);
        Assert.Equal(100.0, hist.Values.Sum(), 6);
        Assert.True(hist.Values[^1] > 0, "Bottom-out bin must retain exact-MaxTravel samples.");

        var detailed = cropped.CalculateDetailedTravelHistogram(SuspensionType.Front);
        Assert.Equal(100.0, detailed.TimePercentage.Sum(), 6);
        Assert.True(detailed.TimePercentage[^1] > 0);
    }

    [Fact]
    public void VelocityMetrics_MixedSignMergedStroke_ClassifySamplesByActualVelocitySign()
    {
        // Simulate a compression stroke that absorbed a brief negative rebound oscillation
        // (as happens when FilterStrokes merges sub-15 mm micro-strokes).
        var velocity = new double[] { 100, 150, 300, -120, -250, 100 };
        var travel = new double[] { 10, 20, 35, 30, 22, 40 };
        var stroke = new Stroke(0, velocity.Length - 1, 0.06, travel, velocity, 150.0);

        var data = new TelemetryData
        {
            SampleRate = 100,
            Linkage = CreateLinearLinkage(150.0),
            Front = new Suspension
            {
                Present = true,
                Travel = travel,
                Velocity = velocity,
                Strokes = new Strokes
                {
                    Compressions = [stroke],
                    Rebounds = [],
                    Idlings = []
                }
            },
            Rear = new Suspension { Present = false, Strokes = new Strokes() }
        };

        var bands = data.CalculateVelocityBands(SuspensionType.Front, highSpeedThreshold: 200.0, deadBand: 20.0);
        // 6 active samples: 3 LSC (100, 150, 100), 1 HSC (300), 1 LSR (-120), 1 HSR (-250)
        Assert.Equal(50.0, bands.LowSpeedCompression, 6);
        Assert.Equal(100.0 / 6.0, bands.HighSpeedCompression, 6);
        Assert.Equal(100.0 / 6.0, bands.LowSpeedRebound, 6);
        Assert.Equal(100.0 / 6.0, bands.HighSpeedRebound, 6);

        var stats = data.CalculateVelocityStatistics(SuspensionType.Front);
        Assert.Equal((100.0 + 150.0 + 300.0 + 100.0) / 4.0, stats.AverageCompression, 6);
        Assert.Equal(300.0, stats.MaxCompression, 6);
        Assert.Equal((-120.0 - 250.0) / 2.0, stats.AverageRebound, 6);
        Assert.Equal(-250.0, stats.MaxRebound, 6);

        var p95 = data.CalculateVelocityPercentileStatistics(SuspensionType.Front);
        Assert.True(p95.CompressionP95 > 0);
        Assert.True(p95.ReboundP95 < 0);

        var med = data.CalculateVelocityMedianStatistics(SuspensionType.Front);
        Assert.Equal(125.0, med.CompressionMedian, 6);
        Assert.Equal(185.0, med.ReboundMedian, 6);
    }

    [Fact]
    public void StatsAndBalance_EmptyOrDegenerateStrokes_NeverThrowOrProduceNaN()
    {
        var data = new TelemetryData
        {
            SampleRate = 100,
            Linkage = CreateLinearLinkage(150.0),
            Front = new Suspension
            {
                Present = true,
                Travel = [10, 20, 30],
                Velocity = [50, 100, 50],
                TravelBins = [0, 75, 150],
                VelocityBins = [-100, 0, 100],
                FineVelocityBins = [-100, 0, 100],
                Strokes = new Strokes { Compressions = [], Rebounds = [], Idlings = [] }
            },
            Rear = new Suspension
            {
                Present = true,
                Travel = [10, 20, 30],
                Velocity = [50, 100, 50],
                TravelBins = [0, 75, 150],
                VelocityBins = [-100, 0, 100],
                FineVelocityBins = [-100, 0, 100],
                Strokes = new Strokes { Compressions = [], Rebounds = [], Idlings = [] }
            }
        };

        var travelStats = data.CalculateTravelStatistics(SuspensionType.Front);
        Assert.True(double.IsFinite(travelStats.Average));
        Assert.Equal(0.0, travelStats.Average);

        var travelHist = data.CalculateTravelHistogram(SuspensionType.Front);
        Assert.All(travelHist.Values, v => Assert.True(double.IsFinite(v)));

        var velHist = data.CalculateVelocityHistogram(SuspensionType.Front);
        Assert.All(velHist.Values.SelectMany(x => x), v => Assert.True(double.IsFinite(v)));

        var velStats = data.CalculateVelocityStatistics(SuspensionType.Front);
        Assert.Equal(0.0, velStats.AverageCompression);
        Assert.Equal(0.0, velStats.AverageRebound);

        var emptyBalance = data.CalculateBalance(BalanceType.Compression);
        Assert.Equal(0.0, emptyBalance.MeanSignedDeviation);

        // Single stroke (1 point) and identical-X strokes (zero variance) must also not throw.
        var singleStroke = new Stroke(0, 2, 0.03, data.Front.Travel, data.Front.Velocity, 150.0);
        data.Front.Strokes.Compressions = [singleStroke];
        data.Rear.Strokes.Compressions = [singleStroke, singleStroke];
        var degenerateBalance = data.CalculateBalance(BalanceType.Compression);
        Assert.True(double.IsFinite(degenerateBalance.MeanSignedDeviation));
    }

    [Fact]
    public void RawTelemetryData_LeadingDropoutOnPresentChannel_PreservesChannelAndBackfills()
    {
        // 16-byte SST header + 5 records (4 bytes each).
        // Front: [0xffff, 0xffff, 1000, 0xffff, 1200] (present with leading & interior dropouts)
        // Rear:  [0xffff, 0xffff, 0xffff, 0xffff, 0xffff] (truly absent)
        ushort[] frontRaw = [0xffff, 0xffff, 1000, 0xffff, 1200];
        ushort[] rearRaw = [0xffff, 0xffff, 0xffff, 0xffff, 0xffff];

        var bytes = new byte[16 + frontRaw.Length * 4];
        Encoding.ASCII.GetBytes("SST").CopyTo(bytes, 0);
        bytes[3] = 2;
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(4, 2), 860);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(8, 8), 1700000000);
        for (var i = 0; i < frontRaw.Length; i++)
        {
            var offset = 16 + i * 4;
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(offset, 2), frontRaw[i]);
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(offset + 2, 2), rearRaw[i]);
        }

        var parsed = new RawTelemetryData(bytes);

        Assert.Equal([1000, 1000, 1000, 1100, 1200], parsed.Front);
        Assert.Equal(3, parsed.FrontDropouts);
        Assert.Empty(parsed.Rear);
        Assert.Equal(0, parsed.RearDropouts);
    }
}
