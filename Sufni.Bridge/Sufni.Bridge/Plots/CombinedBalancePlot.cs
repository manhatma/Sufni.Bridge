using System;
using System.Linq;
using ScottPlot;
using ScottPlot.TickGenerators;
using Sufni.Bridge.Models.Telemetry;

namespace Sufni.Bridge.Plots;

public class CombinedBalancePlot(Plot plot) : TelemetryPlot(plot)
{
    public override void LoadTelemetryData(TelemetryData telemetryData)
    {
        base.LoadTelemetryData(telemetryData);

        SetTitle("Balance");
        Plot.Axes.Bottom.Label.Text = "Suspension travel (%)";
        Plot.Axes.Bottom.Label.ForeColor = Color.FromHex("#D0D0D0");
        Plot.Axes.Left.Label.Text = "Velocity (mm/s)";
        Plot.Axes.Left.Label.ForeColor = Color.FromHex("#D0D0D0");
        Plot.Layout.Fixed(new PixelPadding(76, 14, 50, 40));

        var compBalance = telemetryData.CalculateBalance(BalanceType.Compression);
        var rebBalance = telemetryData.CalculateBalance(BalanceType.Rebound);

        // Determine axis limits from both compression and rebound
        var maxCompVelocity = Math.Max(
            compBalance.FrontTrend.Select(Math.Abs).DefaultIfEmpty(0).Max(),
            compBalance.RearTrend.Select(Math.Abs).DefaultIfEmpty(0).Max());
        var maxRebVelocity = Math.Max(
            rebBalance.FrontTrend.Select(Math.Abs).DefaultIfEmpty(0).Max(),
            rebBalance.RearTrend.Select(Math.Abs).DefaultIfEmpty(0).Max());

        var roundedMaxComp = Math.Max(100, (int)Math.Ceiling(maxCompVelocity / 100.0) * 100);
        var roundedMaxReb = Math.Max(100, (int)Math.Ceiling(maxRebVelocity / 100.0) * 100);

        // Q1: compression (positive), Q4: rebound (negative, natural sign)
        Plot.Axes.SetLimits(0, 100, -roundedMaxReb, roundedMaxComp);

        var tickInterval = Math.Max(100, (int)Math.Ceiling(Math.Max(maxCompVelocity, maxRebVelocity) / 5 / 100.0) * 100);
        Plot.Axes.Left.TickGenerator = new NumericFixedInterval(tickInterval);
        Plot.Axes.Bottom.TickGenerator = new NumericManual(
            [0.0, 10.0, 20.0, 30.0, 40.0, 50.0, 60.0, 70.0, 80.0, 90.0, 100.0],
            ["0", "10", "20", "30", "40", "50", "60", "70", "80", "90", "100"]);

        // Zero velocity reference line
        Plot.Add.HorizontalLine(0, 1f, Color.FromHex("#dddddd"), LinePattern.Dotted);

        // Compression trend lines (Q1) — linear fit needs only the two endpoints.
        if (compBalance.FrontTravel.Count >= 2)
        {
            var frontCompTrend = Plot.Add.Scatter(
                new[] { compBalance.FrontTravel[0], compBalance.FrontTravel[^1] },
                new[] { compBalance.FrontTrend[0], compBalance.FrontTrend[^1] });
            frontCompTrend.MarkerStyle.IsVisible = false;
            frontCompTrend.LineStyle.Color = FrontColor;
            frontCompTrend.LineStyle.Width = 2;
        }

        if (compBalance.RearTravel.Count >= 2)
        {
            var rearCompTrend = Plot.Add.Scatter(
                new[] { compBalance.RearTravel[0], compBalance.RearTravel[^1] },
                new[] { compBalance.RearTrend[0], compBalance.RearTrend[^1] });
            rearCompTrend.MarkerStyle.IsVisible = false;
            rearCompTrend.LineStyle.Color = RearColor;
            rearCompTrend.LineStyle.Width = 2;
        }

        // Rebound trend lines (Q4 — velocities are already negative)
        if (rebBalance.FrontTravel.Count >= 2)
        {
            var frontRebTrend = Plot.Add.Scatter(
                new[] { rebBalance.FrontTravel[0], rebBalance.FrontTravel[^1] },
                new[] { rebBalance.FrontTrend[0], rebBalance.FrontTrend[^1] });
            frontRebTrend.MarkerStyle.IsVisible = false;
            frontRebTrend.LineStyle.Color = FrontColor;
            frontRebTrend.LineStyle.Width = 2;
        }

        if (rebBalance.RearTravel.Count >= 2)
        {
            var rearRebTrend = Plot.Add.Scatter(
                new[] { rebBalance.RearTravel[0], rebBalance.RearTravel[^1] },
                new[] { rebBalance.RearTrend[0], rebBalance.RearTrend[^1] });
            rearRebTrend.MarkerStyle.IsVisible = false;
            rearRebTrend.LineStyle.Color = RearColor;
            rearRebTrend.LineStyle.Width = 2;
        }

        // Legend (upper-left, with larger vertical spacing)
        var legendX = 2.0;
        var legendYTop = roundedMaxComp * 0.95;
        var legendStep = roundedMaxComp * 0.08;

        var frontLegend = Plot.Add.Text("Front", legendX, legendYTop);
        frontLegend.LabelFontColor = FrontColor;
        frontLegend.LabelFontSize = 12;
        frontLegend.LabelAlignment = Alignment.UpperLeft;
        frontLegend.LabelOffsetX = 4;

        var rearLegend = Plot.Add.Text("Rear", legendX, legendYTop - legendStep);
        rearLegend.LabelFontColor = RearColor;
        rearLegend.LabelFontSize = 12;
        rearLegend.LabelAlignment = Alignment.UpperLeft;
        rearLegend.LabelOffsetX = 4;
        rearLegend.LabelOffsetY = 8;
    }
}
