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
}
