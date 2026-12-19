using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia;
using Avalonia.Svg.Skia;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ScottPlot;
using Sufni.Bridge.Models.Telemetry;
using Sufni.Bridge.Plots;
using static Sufni.Bridge.Extensions.SvgHelpers;

namespace Sufni.Bridge.ViewModels.SessionPages;

public partial class CropPageViewModel() : PageViewModelBase("Crop")
{
    [ObservableProperty] private SvgImage? travelTimeHistory;
    [ObservableProperty] private SvgImage? cropPreview;
    [ObservableProperty] private int totalSamples;
    [ObservableProperty] private int cropStartSample;
    [ObservableProperty] private int cropEndSample;
    [ObservableProperty] private int sampleRate = 1;

    private TelemetryData? _fullData;
    internal TelemetryData? FullData
    {
        get => _fullData;
        set
        {
            _fullData = value;
            if (IsOverlayVisible && TotalSamples > 0)
                SchedulePreviewUpdate(immediate: true);
        }
    }

    private bool _isOverlayVisible;
    internal bool IsOverlayVisible
    {
        get => _isOverlayVisible;
        set
        {
            if (_isOverlayVisible == value) return;
            _isOverlayVisible = value;
            if (value)
            {
                if (_fullData is not null && TotalSamples > 0)
                    SchedulePreviewUpdate(immediate: true);
            }
            else
            {
                _previewCts?.Cancel();
            }
        }
    }
    internal Rect ViewBounds { get; set; }

    // Snapshot of values at the time the crop page was last initialized — used to detect user changes.
    internal int OriginalStartSample { get; set; }
    internal int OriginalEndSample { get; set; }

    public string CropStartTime => FormatTime(CropStartSample, SampleRate);
    public string CropEndTime   => FormatTime(CropEndSample,   SampleRate);
    public string CropDuration  => FormatTime(CropEndSample - CropStartSample, SampleRate);

    public bool IsCropped    => CropStartSample != 0 || CropEndSample != TotalSamples;
    public bool IsModified   => CropStartSample != OriginalStartSample || CropEndSample != OriginalEndSample;

    private CancellationTokenSource? _previewCts;

    partial void OnCropStartSampleChanged(int value)
    {
        OnPropertyChanged(nameof(CropStartTime));
        OnPropertyChanged(nameof(CropDuration));
        OnPropertyChanged(nameof(IsCropped));
        OnPropertyChanged(nameof(IsModified));
        SchedulePreviewUpdate();
    }

    partial void OnCropEndSampleChanged(int value)
    {
        OnPropertyChanged(nameof(CropEndTime));
        OnPropertyChanged(nameof(CropDuration));
        OnPropertyChanged(nameof(IsCropped));
        OnPropertyChanged(nameof(IsModified));
        SchedulePreviewUpdate();
    }

    partial void OnTotalSamplesChanged(int value)
    {
        OnPropertyChanged(nameof(IsCropped));
    }

    public ICommand? ApplyCropCommand { get; set; }
    public ICommand? ResetCropCommand { get; set; }
    public ICommand? SaveCropAsCopyCommand { get; set; }

    private int NudgeStep => Math.Max(1, SampleRate / 2);

    [RelayCommand] private void NudgeStartBack()    => CropStartSample = Math.Max(0, CropStartSample - NudgeStep);
    [RelayCommand] private void NudgeStartForward() => CropStartSample = Math.Min(CropEndSample, CropStartSample + NudgeStep);
    [RelayCommand] private void NudgeEndBack()      => CropEndSample   = Math.Max(CropStartSample, CropEndSample - NudgeStep);
    [RelayCommand] private void NudgeEndForward()    => CropEndSample   = Math.Min(TotalSamples, CropEndSample + NudgeStep);

    private void SchedulePreviewUpdate(bool immediate = false)
    {
        if (!IsOverlayVisible || FullData is null) return;

        _previewCts?.Cancel();
        _previewCts = new CancellationTokenSource();
        var token = _previewCts.Token;

        Task.Run(async () =>
        {
            try
            {
                if (!immediate)
                    await Task.Delay(250, token);
                if (token.IsCancellationRequested) return;
                await GeneratePreviewAsync(token);
            }
            catch (OperationCanceledException) { }
        }, token);
    }

    private static double[] SliceTravel(double[] travel, int start, int end)
    {
        var s = Math.Max(0, Math.Min(start, travel.Length - 1));
        var e = Math.Max(s + 1, Math.Min(end, travel.Length));
        return travel[s..e];
    }

    private async Task GeneratePreviewAsync(CancellationToken token)
    {
        var fullData = FullData;
        if (fullData is null) return;
        var start = Math.Max(0, Math.Min(CropStartSample, TotalSamples));
        var end   = Math.Max(start + 1, Math.Min(CropEndSample, TotalSamples));
        if (end - start < 2) return;

        // Lightweight travel-only slice: TravelTimeHistoryPlot only plots Front/Rear.Travel,
        // so running the full Whittaker-Henderson smoother + stroke detector via CreateCroppedCopy
        // on every slider drag was unnecessary work.
        var previewData = new TelemetryData
        {
            SampleRate = fullData.SampleRate,
            Linkage = fullData.Linkage,
            Front = new Suspension
            {
                Present = fullData.Front.Present && fullData.Front.Travel is { Length: > 0 },
                Travel = fullData.Front.Present && fullData.Front.Travel is { Length: > 0 }
                    ? SliceTravel(fullData.Front.Travel, start, end)
                    : []
            },
            Rear = new Suspension
            {
                Present = fullData.Rear.Present && fullData.Rear.Travel is { Length: > 0 },
                Travel = fullData.Rear.Present && fullData.Rear.Travel is { Length: > 0 }
                    ? SliceTravel(fullData.Rear.Travel, start, end)
                    : []
            }
        };

        var bounds = ViewBounds;
        var w = bounds.Width > 0 ? bounds.Width : 393;
        var hFallback = bounds.Height > 0 ? bounds.Height : w;
        // Match full-chart height in SessionViewModel, including the absorbed tab-bar space
        // so the crop sliders keep their position when the tab bar collapses.
        const double CollapsedTabBarHeight = 30.0;
        var h = ((hFallback - CollapsedTabBarHeight) * 0.4 + w / 2.0 + CollapsedTabBarHeight) / 2.0;

        var plot = new Plot();
        plot.FigureBackground.Color = ScottPlot.Color.FromHex("#15191C");
        plot.DataBackground.Color  = ScottPlot.Color.FromHex("#15191C");
        var chartPlot = new TravelTimeHistoryPlot(plot);
        chartPlot.LoadTelemetryData(previewData);
        plot.Axes.Title.Label.Text = "Travel over time (cropped)";

        // Rescale Y-axis to the actual max travel within the cropped range,
        // rather than the linkage-defined max used by the full chart.
        double actualMax = 0;
        if (previewData.Front.Present && previewData.Front.Travel.Length > 0)
            for (int i = 0; i < previewData.Front.Travel.Length; i++)
                if (previewData.Front.Travel[i] > actualMax) actualMax = previewData.Front.Travel[i];
        if (previewData.Rear.Present && previewData.Rear.Travel.Length > 0)
            for (int i = 0; i < previewData.Rear.Travel.Length; i++)
                if (previewData.Rear.Travel[i] > actualMax) actualMax = previewData.Rear.Travel[i];
        if (actualMax > 0)
            plot.Axes.SetLimitsY(bottom: actualMax * 1.05, top: -actualMax * 0.05);
        var svgXml = plot.GetSvgXml((int)w, (int)h);

        if (token.IsCancellationRequested) return;

        var source = SvgToSource(svgXml);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (!token.IsCancellationRequested)
                CropPreview = SourceToImage(source);
        });
    }

    private static string FormatTime(int samples, int rate)
    {
        if (rate <= 0) return "0:00.0";
        var totalSeconds = samples / (double)rate;
        var minutes = (int)(totalSeconds / 60);
        var seconds = totalSeconds % 60;
        return $"{minutes}:{seconds:00.0}";
    }
}
