using System;
using System.Collections.Generic;
using System.Globalization;
using ScottPlot;
using ScottPlot.TickGenerators;
using Sufni.Bridge.Models;
using Sufni.Bridge.Models.Telemetry;

namespace Sufni.Bridge.Plots;

/// <summary>
/// Front/rear cross-spectrum diagnostics on a frequency axis: magnitude-squared coherence γ²(f)
/// on the left axis and the cross phase φ(f) (positive = rear lags front) on the right axis. The
/// body/pitch band [1 Hz, fSplit] is shaded and labelled. A dashed horizontal line marks the 95 %
/// noise level of the coherence estimate, derived from the effective (Kish-Welch) segment count.
/// Phase is shown only where coherence exceeds both that level and a fixed readability floor. An
/// anti-phase energy summary shows how much of the in-band modal energy lives in the anti-phase
/// (pitch) mode, clearly distinguishing τ-de-lagged values from raw upper bounds.
/// </summary>
public class PitchCoherencePlot(Plot plot, Discipline? discipline) : TelemetryPlot(plot)
{
    private const double DisplayMaxHz = 6.0;
    private const double PhaseCoherenceFloor = TelemetryData.CoherenceReliabilityFloor;
    private static readonly Color CoherenceColor = Color.FromHex("#9E8CFF");
    private static readonly Color NoiseLevelColor = Color.FromHex("#888888");
    private static readonly Color PhaseColor = Color.FromHex("#F4511E");

    public override void LoadTelemetryData(TelemetryData telemetryData)
    {
        base.LoadTelemetryData(telemetryData);

        SetTitle("Front/rear coherence & phase");
        Plot.Layout.Fixed(new PixelPadding(58, 66, 50, 40));
        Plot.Axes.Bottom.Label.Text = "Frequency (Hz)";
        Plot.Axes.Left.Label.Text = "Coherence γ²";

        if (!telemetryData.Front.Present || !telemetryData.Rear.Present)
        {
            AddLabel("Coherence needs front and rear travel", 0.5, 0.5, 0, 0, Alignment.MiddleCenter, "#aaaaaa");
            return;
        }

        var modal = telemetryData.CalculateModalSpectrum();
        if (modal is null)
        {
            AddLabel("Session too short for coherence analysis", 0.5, 0.5, 0, 0, Alignment.MiddleCenter, "#aaaaaa");
            return;
        }

        var (freqs, coherence, phaseDeg, _, _) = modal.Value;
        var fSplit = TelemetryData.FrequencySplitFor(discipline);

        // Restrict the displayed series to (0, DisplayMaxHz] (skipping DC, which carries no
        // front/rear relation after per-segment mean removal).
        var dispF = new List<double>(freqs.Length);
        var dispCoh = new List<double>(freqs.Length);
        var dispPhase = new List<double>(freqs.Length);
        for (var k = 0; k < freqs.Length; k++)
        {
            if (freqs[k] <= 0.0 || freqs[k] > DisplayMaxHz) continue;
            dispF.Add(freqs[k]);
            dispCoh.Add(coherence[k]);
            dispPhase.Add(phaseDeg[k]);
        }

        if (dispF.Count == 0)
        {
            AddLabel("No spectral data in display range", 0.5, 0.5, 0, 0, Alignment.MiddleCenter, "#aaaaaa");
            return;
        }

        // Body/pitch band [1 Hz, fSplit]: subtle shaded region + dotted boundaries + band caption.
        var band = Plot.Add.Rectangle(1.0, fSplit, 0.0, 1.0);
        band.FillStyle.Color = Color.FromHex("#FFFFFF").WithAlpha(12);
        band.LineStyle.IsVisible = false;
        Plot.Add.VerticalLine(1.0, 1f, Color.FromHex("#888888"), LinePattern.Dotted);
        Plot.Add.VerticalLine(fSplit, 1f, Color.FromHex("#888888"), LinePattern.Dotted);
        var bandLabel = Plot.Add.Text(
            string.Format(CultureInfo.InvariantCulture, "1–{0:0.0} Hz", fSplit),
            0.5 * (1.0 + fSplit), 0.0);
        bandLabel.LabelFontSize = 8.5f;
        bandLabel.LabelFontColor = Color.FromHex("#AAAAAA");
        bandLabel.LabelAlignment = Alignment.LowerCenter;
        bandLabel.LabelOffsetY = -4;

        // RIGHT axis: cross phase in degrees, range [-180, 180]. Ticks at 90° steps align with
        // left-axis quarters (0.50 ↔ 0° in-phase heave, 0/1 ↔ ±180° anti-phase pitch).
        var rightAxis = Plot.Axes.Right;
        rightAxis.Label.Text = "Phase (°, rear lags +)";
        // ScottPlot's RightAxis defaults its label to Rotation = 90 (reads top-to-bottom); flip it
        // 180° to -90 so it reads bottom-to-top, matching the left axis.
        rightAxis.Label.Rotation = -90f;
        rightAxis.Label.ForeColor = Color.FromHex("#D0D0D0");
        rightAxis.Label.FontSize = 13;
        rightAxis.Label.Bold = false;
        rightAxis.Label.OffsetX = -10;
        rightAxis.TickLabelStyle.ForeColor = Color.FromHex("#D0D0D0");
        rightAxis.TickLabelStyle.FontSize = 11;
        rightAxis.TickGenerator = new NumericManual(
            [-180.0, -90.0, 0.0, 90.0, 180.0],
            ["-180", "-90", "0", "+90", "+180"]);

        // Subtle 0° (in-phase heave) reference line aligned with γ² = 0.50.
        var zeroPhaseLine = Plot.Add.HorizontalLine(0.0, 1f, Color.FromHex("#DDDDDD").WithAlpha(65), LinePattern.Dotted);
        zeroPhaseLine.Axes.YAxis = rightAxis;

        // LEFT axis: coherence γ² in [0, 1], drawn in a distinct combined-chassis colour (not
        // FrontColor) tinted to match the left axis label.
        var cohLine = Plot.Add.Scatter(dispF.ToArray(), dispCoh.ToArray());
        cohLine.MarkerStyle.IsVisible = false;
        cohLine.LineStyle.Color = CoherenceColor;
        cohLine.LineStyle.Width = 1.6f;

        // 95 % noise level of γ² for this session's effective segment count: coherence below the
        // line is indistinguishable from two unrelated signals. Move the caption to the left edge
        // when noiseLevel sits in the upper half so it never collides with the info box or legend.
        var noiseLevel = telemetryData.CoherenceSignificanceLevel();
        if (noiseLevel < 1.0)
        {
            Plot.Add.HorizontalLine(noiseLevel, 1f, NoiseLevelColor, LinePattern.Dashed);
            var moveLeft = noiseLevel > 0.58;
            var noiseLabel = Plot.Add.Text("95 % noise", moveLeft ? 0.0 : DisplayMaxHz, noiseLevel);
            noiseLabel.LabelFontSize = 9;
            noiseLabel.LabelFontColor = Color.FromHex("#AAAAAA");
            if (moveLeft)
            {
                var below = noiseLevel >= 0.90;
                noiseLabel.LabelAlignment = below ? Alignment.UpperLeft : Alignment.LowerLeft;
                noiseLabel.LabelOffsetX = 4;
                noiseLabel.LabelOffsetY = below ? 2 : -2;
            }
            else
            {
                noiseLabel.LabelAlignment = Alignment.LowerRight;
                noiseLabel.LabelOffsetX = -4;
                noiseLabel.LabelOffsetY = -2;
            }
        }

        // Phase only where coherence is significant and high enough to be readable; elsewhere the
        // cross phase is ±180° wrapping noise. Drawn as dots so no false connectors bridge gaps.
        var phaseFloor = Math.Max(PhaseCoherenceFloor, noiseLevel);
        var phaseF = new List<double>();
        var phaseP = new List<double>();
        for (var k = 0; k < dispF.Count; k++)
        {
            if (dispCoh[k] < phaseFloor) continue;
            phaseF.Add(dispF[k]);
            phaseP.Add(dispPhase[k]);
        }
        if (phaseF.Count > 0)
        {
            var phaseDots = Plot.Add.Scatter(phaseF.ToArray(), phaseP.ToArray());
            phaseDots.LineStyle.IsVisible = false;
            phaseDots.MarkerStyle.IsVisible = true;
            phaseDots.MarkerStyle.Size = 4f;
            phaseDots.MarkerStyle.FillColor = PhaseColor;
            phaseDots.MarkerStyle.LineColor = PhaseColor;
            phaseDots.Axes.YAxis = rightAxis;
        }

        // Anti-phase energy fraction over [1, fSplit], shared with CalculateBalanceMetrics.
        // Clearly indicates whether τ de-lagging was applied (exact modal split) or not (raw upper
        // bound), and flags few effective Welch segments as low-confidence.
        var antiPhase = telemetryData.CalculateAntiPhaseEnergyFraction(discipline);
        var frac = antiPhase?.Fraction ?? 0.0;
        var deLagged = antiPhase?.DeLagged ?? false;
        var fewSegments = noiseLevel > PhaseCoherenceFloor;
        var modeTag = (deLagged, fewSegments) switch
        {
            (true, false)  => "(de-lagged)",
            (false, false) => "(raw)",
            (true, true)   => "(de-lagged, short)",
            (false, true)  => "(raw, short)",
        };
        var infoText = string.Format(CultureInfo.InvariantCulture,
            "anti-phase: {0}{1:0.00} {2}", deLagged ? "" : "≤ ", frac, modeTag);
        var info = Plot.Add.Text(infoText, DisplayMaxHz, 1.0);
        info.LabelFontColor = Color.FromHex("#FFD700");
        info.LabelFontSize = 9;
        info.LabelFontName = "Menlo";
        info.LabelAlignment = Alignment.UpperRight;
        info.LabelOffsetX = -8;
        info.LabelOffsetY = 8;
        info.LabelBold = true;
        info.LabelBackgroundColor = Color.FromHex("#15191C").WithAlpha(220);
        info.LabelBorderColor = Color.FromHex("#FFD700").WithAlpha(80);
        info.LabelBorderWidth = 1;
        info.LabelPadding = 4;

        // Compact legend right below the anti-phase info box (upper-right empty region):
        // solid line swatch for Coherence γ² and three dots matching the Phase φ markers.
        const double legLeft = 3.92;
        const double legRight = 5.86;
        const double legBottom = 0.68;
        const double legTop = 0.87;
        const double cohY = 0.815;
        const double phaseY = 0.735;
        const double swatchLeft = 4.06;
        const double swatchRight = 4.52;
        const double labelX = 4.64;

        var legBox = Plot.Add.Rectangle(legLeft, legRight, legBottom, legTop);
        legBox.FillStyle.Color = Color.FromHex("#15191C").WithAlpha(220);
        legBox.LineStyle.Color = Color.FromHex("#505558");
        legBox.LineStyle.Width = 1f;

        var cohSwatch = Plot.Add.Scatter(new[] { swatchLeft, swatchRight }, new[] { cohY, cohY });
        cohSwatch.MarkerStyle.IsVisible = false;
        cohSwatch.LineStyle.Color = CoherenceColor;
        cohSwatch.LineStyle.Width = 1.8f;

        var cohLegText = Plot.Add.Text("Coherence", labelX, cohY);
        cohLegText.LabelFontColor = Color.FromHex("#D0D0D0");
        cohLegText.LabelFontSize = 9.5f;
        cohLegText.LabelAlignment = Alignment.MiddleLeft;

        var phaseSwatch = Plot.Add.Scatter(
            new[] { swatchLeft + 0.06, 0.5 * (swatchLeft + swatchRight), swatchRight - 0.06 },
            new[] { phaseY, phaseY, phaseY });
        phaseSwatch.LineStyle.IsVisible = false;
        phaseSwatch.MarkerStyle.IsVisible = true;
        phaseSwatch.MarkerStyle.Size = 4f;
        phaseSwatch.MarkerStyle.FillColor = PhaseColor;
        phaseSwatch.MarkerStyle.LineColor = PhaseColor;

        var phaseLegText = Plot.Add.Text("Phase", labelX, phaseY);
        phaseLegText.LabelFontColor = Color.FromHex("#D0D0D0");
        phaseLegText.LabelFontSize = 9.5f;
        phaseLegText.LabelAlignment = Alignment.MiddleLeft;

        // Axis limits & synchronized ticks: X 0..DisplayMaxHz, left Y 0..1 (quarters), right Y -180..180.
        Plot.Axes.SetLimits(left: 0, right: DisplayMaxHz, bottom: 0, top: 1);
        Plot.Axes.Left.TickGenerator = new NumericManual(
            [0.0, 0.25, 0.5, 0.75, 1.0],
            ["0", "0.25", "0.5", "0.75", "1"]);
        rightAxis.Min = -180;
        rightAxis.Max = 180;
    }
}
