using System;
using System.Collections.Generic;
using System.Globalization;
using ScottPlot;
using ScottPlot.TickGenerators;
using Sufni.Bridge.Models.Telemetry;

namespace Sufni.Bridge.Plots;

/// <summary>
/// G-out load symmetry: each paired G-out event plotted as rear-vs-front used travel (% of
/// available). Points on the dashed 1:1 line are balanced; the ±TelemetryData
/// .GoutAsymmetryThresholdPp pp tolerance band brackets acceptable asymmetry, with asymmetric
/// front-heavy / rear-heavy outliers tinted in FrontColor / RearColor. The stats box sits in the
/// guaranteed-empty lower-left corner ([0..45 %]²) and separates systematic directional bias
/// (median F−R) from event-to-event spread (std / P95).
/// </summary>
public class GoutScatterPlot(Plot plot) : TelemetryPlot(plot)
{
    private static readonly Color StatColor = Color.FromHex("#FFD700");
    private static readonly Color BalancedPointColor = Color.FromHex("#e0b83a");

    public override void LoadTelemetryData(TelemetryData telemetryData)
    {
        base.LoadTelemetryData(telemetryData);

        SetTitle("G-out load symmetry");
        Plot.Layout.Fixed(new PixelPadding(65 - (int)Plot.Axes.Left.TickLabelStyle.FontSize, 24, 50, 40));
        Plot.Axes.Bottom.Label.Text = "Rear travel used (%)";
        Plot.Axes.Left.Label.Text = "Front travel used (%)";

        var events = telemetryData.CalculateGoutEvents();
        if (events is null || events.Count == 0)
        {
            AddLabel("Not enough G-out events", 0.5, 0.5, 0, 0, Alignment.MiddleCenter, "#aaaaaa");
            return;
        }

        var n = events.Count;
        var thr = TelemetryData.GoutAsymmetryThresholdPp;

        var rear = new double[n];
        var front = new double[n];
        var diffs = new double[n];
        var absDiffs = new double[n];

        var balR = new List<double>(n);
        var balF = new List<double>(n);
        var frontHeavyR = new List<double>();
        var frontHeavyF = new List<double>();
        var rearHeavyR = new List<double>();
        var rearHeavyF = new List<double>();

        double sum = 0;
        var asym = 0;
        for (var i = 0; i < n; i++)
        {
            var r = events[i].RearPct;
            var f = events[i].FrontPct;
            rear[i] = r;
            front[i] = f;
            var d = f - r;
            diffs[i] = d;
            absDiffs[i] = Math.Abs(d);
            sum += d;
            if (d > thr)
            {
                asym++;
                frontHeavyR.Add(r);
                frontHeavyF.Add(f);
            }
            else if (d < -thr)
            {
                asym++;
                rearHeavyR.Add(r);
                rearHeavyF.Add(f);
            }
            else
            {
                balR.Add(r);
                balF.Add(f);
            }
        }

        // 1:1 reference line (neutral dashed grey so it does not clash with rear-heavy points).
        var oneToOne = Plot.Add.Scatter(new[] { 0.0, 100.0 }, new[] { 0.0, 100.0 });
        oneToOne.MarkerStyle.IsVisible = false;
        oneToOne.LineStyle.Color = Color.FromHex("#CCCCCC");
        oneToOne.LineStyle.Width = 1.6f;
        oneToOne.LineStyle.Pattern = LinePattern.Dashed;

        // Tolerance band (dashed grey), ± TelemetryData.GoutAsymmetryThresholdPp pp around 1:1.
        var upper = Plot.Add.Scatter(new[] { 0.0, 100.0 - thr }, new[] { thr, 100.0 });
        upper.MarkerStyle.IsVisible = false;
        upper.LineStyle.Color = Color.FromHex("#888888");
        upper.LineStyle.Width = 1.3f;
        upper.LineStyle.Pattern = LinePattern.Dashed;

        var lower = Plot.Add.Scatter(new[] { thr, 100.0 }, new[] { 0.0, 100.0 - thr });
        lower.MarkerStyle.IsVisible = false;
        lower.LineStyle.Color = Color.FromHex("#888888");
        lower.LineStyle.Width = 1.3f;
        lower.LineStyle.Pattern = LinePattern.Dashed;

        // Tolerance caption + subtle corner orientation labels (front-heavy above 1:1, rear-heavy below).
        var thrLabel = Plot.Add.Text(
            string.Format(CultureInfo.InvariantCulture, "±{0:0} pp", thr),
            100.0 - thr, 100.0);
        thrLabel.LabelFontSize = 8.5f;
        thrLabel.LabelFontColor = Color.FromHex("#999999");
        thrLabel.LabelAlignment = Alignment.UpperRight;
        thrLabel.LabelOffsetX = -4;
        thrLabel.LabelOffsetY = 4;

        var frontZone = Plot.Add.Text("front-heavy", 2.0, 98.0);
        frontZone.LabelFontSize = 8.5f;
        frontZone.LabelFontColor = FrontColor.WithAlpha(190);
        frontZone.LabelAlignment = Alignment.UpperLeft;

        var rearZone = Plot.Add.Text("rear-heavy", 98.0, 2.0);
        rearZone.LabelFontSize = 8.5f;
        rearZone.LabelFontColor = RearColor.WithAlpha(190);
        rearZone.LabelAlignment = Alignment.LowerRight;

        // Event points grouped by symmetry zone.
        if (balR.Count > 0)
        {
            var s = Plot.Add.Scatter(balR.ToArray(), balF.ToArray());
            s.LineStyle.IsVisible = false;
            s.MarkerStyle.FillColor = BalancedPointColor.WithOpacity(0.65);
            s.MarkerStyle.LineColor = BalancedPointColor.WithOpacity(0.65);
            s.MarkerStyle.Size = 2.5f;
        }
        if (frontHeavyR.Count > 0)
        {
            var s = Plot.Add.Scatter(frontHeavyR.ToArray(), frontHeavyF.ToArray());
            s.LineStyle.IsVisible = false;
            s.MarkerStyle.FillColor = FrontColor.WithOpacity(0.80);
            s.MarkerStyle.LineColor = FrontColor.WithOpacity(0.80);
            s.MarkerStyle.Size = 2.75f;
        }
        if (rearHeavyR.Count > 0)
        {
            var s = Plot.Add.Scatter(rearHeavyR.ToArray(), rearHeavyF.ToArray());
            s.LineStyle.IsVisible = false;
            s.MarkerStyle.FillColor = RearColor.WithOpacity(0.80);
            s.MarkerStyle.LineColor = RearColor.WithOpacity(0.80);
            s.MarkerStyle.Size = 2.75f;
        }

        static double LinearPercentile(double[] sorted, double q)
        {
            var cnt = sorted.Length;
            if (cnt == 1) return sorted[0];
            var rank = Math.Clamp(q, 0.0, 1.0) * (cnt - 1);
            var lo = (int)Math.Floor(rank);
            var hi = (int)Math.Ceiling(rank);
            return lo == hi ? sorted[lo] : sorted[lo] + (sorted[hi] - sorted[lo]) * (rank - lo);
        }

        // Median centroid marker (when enough events exist) to anchor the visual balance centre.
        if (n >= 5)
        {
            var sortedR = (double[])rear.Clone();
            var sortedF = (double[])front.Clone();
            Array.Sort(sortedR);
            Array.Sort(sortedF);
            var centroid = Plot.Add.Scatter(
                new[] { LinearPercentile(sortedR, 0.5) },
                new[] { LinearPercentile(sortedF, 0.5) });
            centroid.LineStyle.IsVisible = false;
            centroid.MarkerStyle.Shape = MarkerShape.OpenDiamond;
            centroid.MarkerStyle.Size = 6f;
            centroid.MarkerStyle.LineWidth = 1.5f;
            centroid.MarkerStyle.LineColor = Colors.White;
        }

        // Statistics on the signed front−rear difference: separates systematic directional bias
        // (median F−R: spring/pressure balance) from spread (sample std / interpolated P95).
        var meanDiff = sum / n;
        double sumSq = 0;
        for (var i = 0; i < n; i++)
        {
            var e = diffs[i] - meanDiff;
            sumSq += e * e;
        }
        var std = n > 1 ? Math.Sqrt(sumSq / (n - 1)) : 0.0;
        var pct = 100.0 * asym / n;

        Array.Sort(diffs);
        Array.Sort(absDiffs);
        var medDiff = LinearPercentile(diffs, 0.50);
        var medAbs = LinearPercentile(absDiffs, 0.50);
        var p95 = LinearPercentile(absDiffs, 0.95);
        var maxAbs = absDiffs[n - 1];

        // Gold stats box placed in the guaranteed-empty lower-left corner ([0..45 %]² can never
        // contain a qualifying G-out event), leaving the front-heavy upper-left outlier zone clear.
        var lowN = n < TelemetryData.GoutMinReliableEvents;
        var statsText = lowN
            ? string.Format(CultureInfo.InvariantCulture,
                "indicative (N={0})\nasymmetric: {1:0}%\nbias (F−R): {2:+0.0;-0.0;0.0} pp\nmed |F−R|: {3:0.0} pp\nmax |F−R|: {4:0.0} pp",
                n, pct, medDiff, medAbs, maxAbs)
            : string.Format(CultureInfo.InvariantCulture,
                "N events: {0}\nasymmetric: {1:0}%\nbias (F−R): {2:+0.0;-0.0;0.0} pp\nstd (F−R): {3:0.0} pp\nP95 |F−R|: {4:0.0} pp",
                n, pct, medDiff, std, p95);

        var statsLabel = Plot.Add.Text(statsText, 0, 0);
        statsLabel.LabelFontColor = StatColor;
        statsLabel.LabelFontSize = 9;
        statsLabel.LabelFontName = "Menlo";
        statsLabel.LabelAlignment = Alignment.LowerLeft;
        statsLabel.LabelOffsetX = 8;
        statsLabel.LabelOffsetY = -8;
        statsLabel.LabelBold = true;
        statsLabel.LabelBackgroundColor = Color.FromHex("#15191C").WithAlpha(220);
        statsLabel.LabelBorderColor = StatColor.WithAlpha(80);
        statsLabel.LabelBorderWidth = 1;
        statsLabel.LabelPadding = 5;

        Plot.Axes.SetLimits(0, 100, 0, 100);
        Plot.Axes.Bottom.TickGenerator = new NumericManual(
            [0.0, 10.0, 20.0, 30.0, 40.0, 50.0, 60.0, 70.0, 80.0, 90.0, 100.0],
            ["0", "10", "20", "30", "40", "50", "60", "70", "80", "90", "100"]);
        Plot.Axes.Left.TickGenerator = new NumericManual(
            [0.0, 10.0, 20.0, 30.0, 40.0, 50.0, 60.0, 70.0, 80.0, 90.0, 100.0],
            ["0", "10", "20", "30", "40", "50", "60", "70", "80", "90", "100"]);
    }
}
