using System;
using System.IO;
using System.Linq;
using System.Text;
using Sufni.Bridge.Models.Telemetry;
using Sufni.Bridge.Plots;
using Sufni.Bridge.ViewModels.Items;
using Xunit;

namespace Sufni.Bridge.Tests;

public class LinkageAndSummaryTests
{
    [Fact]
    public void LeverageRatioData_ProgressiveCurve_TrapezoidalIntegrationMatchesAnalytical()
    {
        // LR(w) = 3.0 - 0.005 * w over [0, 160] mm (progressive from 3.0 to 2.2).
        // Exact analytical shock travel: integral_0^160 dw / (3 - 0.005 w) = 200 * ln(3.0 / 2.2).
        var expectedShock = 200.0 * Math.Log(3.0 / 2.2);

        var csv = new StringBuilder("Wheel_T,Leverage_R\n");
        var pairs = new double[17][];
        for (var i = 0; i <= 16; i++)
        {
            var w = i * 10.0;
            var lr = 3.0 - 0.005 * w;
            csv.AppendLine(FormattableString.Invariant($"{w},{lr}"));
            pairs[i] = [w, lr];
        }

        var fromCsv = new LeverageRatioData(new StringReader(csv.ToString()));
        var fromArray = new LeverageRatioData(pairs);

        Assert.Equal(0, fromCsv.SkippedRows);
        Assert.Equal(0, fromArray.SkippedRows);
        // Trapezoidal rule error is ~0.001 mm vs ~0.61 mm for left-endpoint rectangle rule.
        Assert.Equal(expectedShock, fromCsv.ShockTravel[^1], 2);
        Assert.Equal(expectedShock, fromArray.ShockTravel[^1], 2);
    }

    [Fact]
    public void LeverageRatioData_NonPositiveLeverageRow_SkippedWithoutVerticalJump()
    {
        var csv = """
            Wheel_T,Leverage_R
            0,3.0
            20,2.8
            40,0.0
            50,-1.5
            60,2.4
            """;

        var parsed = new LeverageRatioData(new StringReader(csv));

        Assert.Equal(2, parsed.SkippedRows);
        Assert.Equal([0.0, 20.0, 60.0], parsed.WheelTravel);
        Assert.Equal([3.0, 2.8, 2.4], parsed.LeverageRatio);

        var s1 = 0.5 * (1.0 / 3.0 + 1.0 / 2.8) * 20.0;
        var s2 = s1 + 0.5 * (1.0 / 2.8 + 1.0 / 2.4) * 40.0;
        Assert.Equal(0.0, parsed.ShockTravel[0], 6);
        Assert.Equal(s1, parsed.ShockTravel[1], 6);
        Assert.Equal(s2, parsed.ShockTravel[2], 6);
    }

    [Fact]
    public void SessionSummaryBuilder_ForkAndShockStats_MatchWheelBottomoutsAndSignClassification()
    {
        const double headAngle = 64.0;
        const double maxFrontStroke = 180.0;
        const double maxRearStroke = 65.0;
        var sinHa = Math.Sin(headAngle * Math.PI / 180.0);
        var maxFrontTravel = maxFrontStroke * sinHa; // ~161.78 mm

        var csv = new StringBuilder();
        for (var w = 0.0; w <= 162.5; w += 12.5)
            csv.AppendLine(FormattableString.Invariant($"{w},2.5"));
        var linkage = new Linkage(Guid.NewGuid(), "Enduro", headAngle, maxFrontStroke, maxRearStroke, 1260.0, csv.ToString());

        // Front peak reaches 97.8% of stroke (~176 mm fork / ~158.2 mm wheel), which is BELOW
        // maxFrontTravel - BottomoutThreshold (159.78 mm) so wheel bottom-outs = 0.
        // Previously BuildForkStats used 97% of fork stroke and falsely reported 1 bottom-out!
        var frontTravel = new[] { 20.0, 80.0, maxFrontTravel - 3.5, 90.0, 25.0 };
        var frontVelocity = new[] { 200.0, 400.0, 100.0, -300.0, -150.0 };
        var frontComp = new Stroke(0, 2, 0.03, frontTravel, frontVelocity, maxFrontTravel);
        var frontReb = new Stroke(3, 4, 0.02, frontTravel, frontVelocity, maxFrontTravel);

        // Rear hits 1 genuine bottom-out (> maxRearTravel - 2 mm) and has a mixed-sign merged compression stroke.
        var maxRearTravel = linkage.MaxRearTravel;
        var rearTravel = new[] { 10.0, 80.0, maxRearTravel - 1.0, 75.0, 15.0 };
        var rearShockTravel = rearTravel.Select(w => w / 2.5).ToArray();
        var rearVelocity = new[] { 250.0, 500.0, -125.0, -250.0, 50.0 };
        var rearComp = new Stroke(0, 2, 0.03, rearTravel, rearVelocity, maxRearTravel);
        var rearReb = new Stroke(3, 4, 0.02, rearTravel, rearVelocity, maxRearTravel);

        var data = new TelemetryData
        {
            SampleRate = 100,
            Linkage = linkage,
            Front = new Suspension
            {
                Present = true,
                Travel = frontTravel,
                Velocity = frontVelocity,
                Strokes = new Strokes { Compressions = [frontComp], Rebounds = [frontReb], Idlings = [] }
            },
            Rear = new Suspension
            {
                Present = true,
                Travel = rearTravel,
                ShockTravel = rearShockTravel,
                Velocity = rearVelocity,
                Strokes = new Strokes { Compressions = [rearComp], Rebounds = [rearReb], Idlings = [] }
            }
        };

        var frontWheel = SessionSummaryBuilder.BuildWheelStats(data, SuspensionType.Front)!;
        var forkStats = SessionSummaryBuilder.BuildForkStats(data, frontWheel)!;
        Assert.Equal(frontWheel.Bottomouts, forkStats.Bottomouts);
        Assert.Equal(0, forkStats.Bottomouts);
        Assert.Equal(frontWheel.MaxTravel / sinHa, forkStats.MaxTravel, 6);
        Assert.Equal(frontWheel.AvgTravel / sinHa, forkStats.AvgTravel, 6);
        Assert.Equal(frontWheel.AvgCompression / sinHa, forkStats.AvgCompression, 6);
        Assert.Equal(frontWheel.AvgRebound / sinHa, forkStats.AvgRebound, 6);

        var rearWheel = SessionSummaryBuilder.BuildWheelStats(data, SuspensionType.Rear)!;
        var shockStats = SessionSummaryBuilder.BuildShockStats(data)!;
        Assert.Equal(rearWheel.Bottomouts, shockStats.Bottomouts);
        Assert.Equal(1, shockStats.Bottomouts);
        Assert.Equal(rearShockTravel.Max(), shockStats.MaxTravel, 6);
        // Active positive wheel velocities: 250, 500, 50 → shock velocities: 100, 200, 20 → avg = 320/3
        Assert.Equal(320.0 / 3.0, shockStats.AvgCompression, 3);
        Assert.Equal(200.0, shockStats.MaxCompression, 3);
        // Active negative wheel velocities: -125, -250 → shock velocities: -50, -100 → avg = -75
        Assert.Equal(-75.0, shockStats.AvgRebound, 3);
        Assert.Equal(-100.0, shockStats.MaxRebound, 3);
    }

    [Fact]
    public void FrontRearTravelScatterPlot_OriginRmaSlope_IsSymmetricAndImmuneToWheelLag()
    {
        const int n = 400;
        var front = new double[n];
        var rear = new double[n];
        for (var i = 0; i < n; i++)
        {
            // Periodic wave with 15-sample front-to-rear wheel lag (same travel %, shifted in time).
            front[i] = 50.0 + 40.0 * Math.Sin(2.0 * Math.PI * i / 40.0);
            rear[i] = 50.0 + 40.0 * Math.Sin(2.0 * Math.PI * (i - 15) / 40.0);
        }

        var balancedSlope = FrontRearTravelScatterPlot.ComputeOriginRmaSlope(front, 160.0, rear, 160.0);
        Assert.NotNull(balancedSlope);
        Assert.Equal(1.0, balancedSlope.Value, 6);

        var frontSofter = front.Select(v => v * 1.15).ToArray();
        var slopeFR = FrontRearTravelScatterPlot.ComputeOriginRmaSlope(frontSofter, 160.0, rear, 160.0);
        var slopeRF = FrontRearTravelScatterPlot.ComputeOriginRmaSlope(rear, 160.0, frontSofter, 160.0);
        Assert.Equal(1.15, slopeFR!.Value, 6);
        Assert.Equal(1.0 / 1.15, slopeRF!.Value, 6);

        Assert.Null(FrontRearTravelScatterPlot.ComputeOriginRmaSlope(front, 0.0, rear, 160.0));
    }
}
