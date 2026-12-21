using System;
using System.Linq;
using ScottPlot;
using ScottPlot.TickGenerators;
using Sufni.Bridge.Models.Telemetry;

namespace Sufni.Bridge.Plots;

public class VelocityDistributionComparisonPlot(Plot plot) : TelemetryPlot(plot)
{
    // Display range ±2 m/s
    private const double VelocityLimitMs = 2.0;

    public override void LoadTelemetryData(TelemetryData telemetryData)
    {
        base.LoadTelemetryData(telemetryData);

        if (!telemetryData.Front.Present && !telemetryData.Rear.Present)
        {
            return;
        }

        SetTitle("Velocity distribution comparison");
        // Match VelocityHistogramPlot padding: left=50, right=20, bottom=50, top=40
        Plot.Layout.Fixed(new PixelPadding(50, 24, 50, 40));

        Plot.Axes.Bottom.Label.Text = "Velocity (m/s)";
        Plot.Axes.Left.Label.Text = "Time (%)";

        var maxY = 1.0;

        void AddSuspension(SuspensionType type)
        {
            var data = telemetryData.CalculateVelocityHistogram(type);
            if (data.Bins.Count < 2)
                return;

            var step = data.Bins[1] - data.Bins[0];
            var color = type == SuspensionType.Front ? FrontColor : RearColor;

            var summedValues = new double[data.Values.Count];
            for (var i = 0; i < data.Values.Count; i++)
            {
                summedValues[i] = data.Values[i].Sum();
                var midMs = (data.Bins[i] + step / 2.0) / 1000.0;
                if (Math.Abs(midMs) <= VelocityLimitMs && summedValues[i] > maxY)
                    maxY = summedValues[i];
            }

            // Velocity on X (m/s), time% on Y — vertical bars
            var bars = summedValues.Select((value, i) => new Bar
            {
                Position = (data.Bins[i] + step / 2.0) / 1000.0,   // mm/s → m/s, centered on bin midpoint
                Value = value,
                FillColor = color.WithOpacity(),
                LineColor = color,
                LineWidth = 1f,
                Orientation = Orientation.Vertical,
                Size = step / 1000.0 * 0.9,         // mm/s → m/s
            }).ToList();

            if (bars.Count > 0)
                Plot.Add.Bars(bars);
        }

        if (telemetryData.Front.Present)
            AddSuspension(SuspensionType.Front);
        if (telemetryData.Rear.Present)
            AddSuspension(SuspensionType.Rear);

        var topLimit = maxY * 1.3;
        Plot.Axes.SetLimits(left: -VelocityLimitMs, right: VelocityLimitMs, bottom: 0, top: topLimit);
        Plot.Axes.Bottom.TickGenerator = new NumericFixedInterval(0.5);

        Plot.Add.VerticalLine(0, 1f, Color.FromHex("#dddddd"), LinePattern.Dotted);

        // Legend — only when both suspensions are present
        if (telemetryData.Front.Present && telemetryData.Rear.Present)
        {
            var frontLegend = Plot.Add.Text("Front", VelocityLimitMs, topLimit * 0.97);
            frontLegend.LabelFontColor = FrontColor;
            frontLegend.LabelFontSize = 12;
            frontLegend.LabelAlignment = Alignment.UpperRight;
            frontLegend.LabelOffsetX = -6;

            var rearLegend = Plot.Add.Text("Rear", VelocityLimitMs, topLimit * 0.88);
            rearLegend.LabelFontColor = RearColor;
            rearLegend.LabelFontSize = 12;
            rearLegend.LabelAlignment = Alignment.UpperRight;
            rearLegend.LabelOffsetX = -6;
        }
    }
}
