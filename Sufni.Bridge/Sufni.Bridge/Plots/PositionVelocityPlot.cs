using System;
using ScottPlot;
using Sufni.Bridge.Models.Telemetry;

namespace Sufni.Bridge.Plots;

public class PositionVelocityPlot(Plot plot, SuspensionType type) : TelemetryPlot(plot)
{
    public override void LoadTelemetryData(TelemetryData telemetryData)
    {
        base.LoadTelemetryData(telemetryData);

        SetTitle(type == SuspensionType.Front
            ? "Fork position vs. velocity"
            : "Damper position vs velocity");
        Plot.Layout.Fixed(new PixelPadding(70, 14, 50, 40));

        var useDamperTravel = type == SuspensionType.Rear;
        var useForkTravel = type == SuspensionType.Front;
        Plot.Axes.Bottom.Label.Text = useDamperTravel ? "Damper travel (mm)" : "Fork travel (mm)";
        Plot.Axes.Left.Label.Text = useDamperTravel ? "Damper velocity (mm/s)" : "Fork velocity (mm/s)";

        var data = useDamperTravel
            ? telemetryData.CalculateDamperPositionVelocityData()
            : useForkTravel
                ? telemetryData.CalculateForkPositionVelocityData()
                : telemetryData.CalculatePositionVelocityData(type);
        var maxTravel = useDamperTravel
            ? telemetryData.Linkage.MaxRearStroke ?? 0
            : useForkTravel
                ? telemetryData.Linkage.MaxFrontStroke ?? 0
                : telemetryData.Linkage.MaxRearTravel;
        if (!(maxTravel > 0) || !double.IsFinite(maxTravel))
        {
            var dataMax = 0.0;
            foreach (var t in data.Travel)
                if (double.IsFinite(t) && t > dataMax) dataMax = t;
            maxTravel = dataMax > 0 ? dataMax : 1.0;
        }
        var color = type == SuspensionType.Front ? FrontColor : RearColor;

        var velocityMaxPositive = 0.0;
        var velocityMaxNegative = 0.0;
        if (data.Travel.Length > 0)
        {
            // Decimate only the plotted polyline; axis-limit scan below stays on the full
            // (memoized, shared-by-reference) arrays so limits/labels are unaffected.
            var (plotTravel, plotVelocity) = PathDecimation.DecimatePolyline(data.Travel, data.Velocity);
            var scatter = Plot.Add.Scatter(plotTravel, plotVelocity);
            scatter.MarkerStyle.IsVisible = false;
            scatter.LineStyle.IsVisible = true;
            scatter.LineStyle.Width = 1;
            scatter.LineStyle.Color = color.WithOpacity(0.9);

            foreach (var v in data.Velocity)
            {
                if (!double.IsFinite(v)) continue;
                if (v > 0)
                    velocityMaxPositive = Math.Max(velocityMaxPositive, v);
                else
                    velocityMaxNegative = Math.Max(velocityMaxNegative, Math.Abs(v));
            }
        }

        // Add 10% padding and round up to nearest 500 independently
        var topLimit = Math.Ceiling(velocityMaxPositive * 1.1 / 500.0) * 500.0;
        if (topLimit < 500.0) topLimit = 500.0;
        var bottomLimit = Math.Ceiling(velocityMaxNegative * 1.1 / 500.0) * 500.0;
        if (bottomLimit < 500.0) bottomLimit = 500.0;

        // Zero velocity reference line
        Plot.Add.HorizontalLine(0, 1f, Color.FromHex("#dddddd"), LinePattern.Dotted);

        Plot.Axes.SetLimits(
            left: 0,
            right: maxTravel,
            bottom: -bottomLimit,
            top: topLimit);

        var label = type == SuspensionType.Front ? "Front" : "Rear";
        var legend = Plot.Add.Text(label, maxTravel, topLimit * 0.95);
        legend.LabelFontColor = color;
        legend.LabelFontSize = 12;
        legend.LabelAlignment = Alignment.UpperRight;
        legend.LabelOffsetX = -6;
    }
}
