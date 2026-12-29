using System;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using Humanizer;
using Humanizer.Localisation;
using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.Lib.Controllers.Telemetry;
using LenovoLegionToolkit.Lib.Settings;
using LenovoLegionToolkit.Lib.System;
using LenovoLegionToolkit.Lib.Utils;
using LenovoLegionToolkit.WPF.Resources;
using LenovoLegionToolkit.WPF.Utils;
using Wpf.Ui.Common;

namespace LenovoLegionToolkit.WPF.Pages;

public partial class BatteryPage
{
    private static readonly TimeSpan SparkWindow = TimeSpan.FromMinutes(10);

    private readonly ApplicationSettings _settings = IoCContainer.Resolve<ApplicationSettings>();
    private readonly TelemetryService _telemetry = IoCContainer.Resolve<TelemetryService>();

    private IDisposable? _subscription;
    private DateTime? _onBatterySince;
    private DateTime _onBatterySinceRead;
    private PowerAdapterStatus? _onBatterySinceAdapter;

    public BatteryPage()
    {
        InitializeComponent();

        IsVisibleChanged += BatteryPage_IsVisibleChanged;
        SizeChanged += (_, e) =>
        {
            var columns = e.NewSize.Width switch { < 620 => 2, < 900 => 3, _ => 4 };
            _limitsGrid.Columns = columns;
            _healthGrid.Columns = columns;
            _sessionGrid.Columns = columns;
            DrawSparkline();
        };
    }

    private void BatteryPage_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible)
        {
            _telemetry.Updated += Telemetry_Updated;
            _subscription = _telemetry.Subscribe(TimeSpan.FromSeconds(2), TelemetrySources.Battery | TelemetrySources.PowerLimits);
            if (_telemetry.Latest.Battery is not null)
                Telemetry_Updated(this, _telemetry.Latest);
            return;
        }

        _telemetry.Updated -= Telemetry_Updated;
        _subscription?.Dispose();
        _subscription = null;
    }

    private void Telemetry_Updated(object? sender, TelemetrySnapshot snapshot)
    {
        if (snapshot.Battery is not { } batteryInfo)
            return;

        // This searches the whole Windows event log. The answer only changes with the charger.
        if (_onBatterySinceAdapter != snapshot.Adapter || DateTime.UtcNow - _onBatterySinceRead > TimeSpan.FromMinutes(1))
        {
            _onBatterySinceAdapter = snapshot.Adapter;
            _onBatterySinceRead = DateTime.UtcNow;
            try
            {
                _onBatterySince = Battery.GetOnBatterySince();
            }
            catch (Exception ex)
            {
                _onBatterySince = null;
                if (Log.Instance.IsTraceEnabled)
                    Log.Instance.Trace($"Could not read on-battery-since.", ex);
            }
        }

        var onBatterySince = _onBatterySince;

        Dispatcher.BeginInvoke(() =>
        {
            try
            {
                Set(batteryInfo, snapshot.Adapter ?? PowerAdapterStatus.Connected, onBatterySince);
                SetPower(snapshot);
                DrawSparkline();
            }
            catch (Exception ex)
            {
                if (Log.Instance.IsTraceEnabled)
                    Log.Instance.Trace($"Battery page render failed.", ex);
            }
        });
    }

    private void SetPower(TelemetrySnapshot s)
    {
        var watts = s.BatteryWatts ?? 0;
        var charging = watts > 0.05;
        _powerDirection.Text = s.OnBattery ? "Drawing from battery (whole system)" : charging ? "Charging the battery" : "On charger · battery idle";
        _batteryDischargeRateText.Text = $"{Math.Abs(watts):0.0} W";
        if (s.OnBattery && Math.Abs(watts) >= 30)
            _batteryDischargeRateText.Foreground = Math.Abs(watts) >= 60 ? Brushes.IndianRed : Brushes.Orange;
        else
            _batteryDischargeRateText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");

        _powerAverages.Text = $"1 min avg {Avg(s.BatteryWattsAvg1Min)} · 5 min avg {Avg(s.BatteryWattsAvg5Min)}";
        _powerRuntime.Text = s.OnBattery
            ? s.RuntimeAtAverage is { } r ? $"≈ {(int)r.TotalHours}h {r.Minutes:00}m left at the 1-minute average" : "Estimating time left…"
            : string.Empty;

        _cpuPl1Text.Text = W(s.Limits.CpuLongTermWatts, s.Limits.CpuLongTermMaxWatts);
        _cpuPl2Text.Text = W(s.Limits.CpuShortTermWatts, null);
        _gpuTgpText.Text = W(s.Limits.GpuTgpWatts, s.Limits.GpuTgpMaxWatts);
        _modeText.Text = (s.PowerMode is { } m ? ProfileVisuals.PowerModeName(m) : "—") +
                         (s.LimitsBatteryCapped ? " (limited)" : string.Empty);
        _modeText.ToolTip = s.ProfileName is { } p ? $"Profile: {p}" : "No profile active";

        static string Avg(double? w) => w is { } v ? $"{Math.Abs(v):0.0} W" : "—";
        static string W(int? value, int? max) => value is { } v ? max is { } mx && mx > v ? $"{v} of {mx} W" : $"{v} W" : "—";
    }

    private void DrawSparkline()
    {
        var width = _sparkCanvas.ActualWidth;
        var height = _sparkCanvas.ActualHeight;
        if (width <= 0 || height <= 0)
            return;

        if (_sparkLine.Stroke is null)
            _sparkLine.Stroke = new SolidColorBrush(Color.FromRgb(0x4C, 0x9A, 0xFF));

        var now = DateTime.Now;
        var samples = _telemetry.BatteryHistory.Snapshot().Where(p => p.Time >= now - SparkWindow).ToList();
        if (samples.Count < 2)
        {
            _sparkLine.Points = new PointCollection();
            _sparkRange.Text = "collecting…";
            return;
        }

        var values = samples.Select(p => Math.Abs(p.Watts)).ToList();
        var max = Math.Max(5, values.Max());
        var points = new PointCollection(samples.Count);
        for (var i = 0; i < samples.Count; i++)
        {
            var x = (1 - (now - samples[i].Time).TotalSeconds / SparkWindow.TotalSeconds) * width;
            var y = height - 4 - values[i] / max * (height - 8);
            points.Add(new Point(x, y));
        }
        points.Freeze();
        _sparkLine.Points = points;
        _sparkRange.Text = $"min {values.Min():0.0} W · max {values.Max():0.0} W";
    }

    private void Set(BatteryInformation batteryInfo, PowerAdapterStatus powerAdapterStatus, DateTime? onBatterySince)
    {
        var number = (int)Math.Round(batteryInfo.BatteryPercentage / 10.0);
        _batteryIcon.Symbol = number switch
        {
            10 => SymbolRegular.Battery1024,
            9 => SymbolRegular.Battery924,
            8 => SymbolRegular.Battery824,
            7 => SymbolRegular.Battery724,
            6 => SymbolRegular.Battery624,
            5 => SymbolRegular.Battery524,
            4 => SymbolRegular.Battery424,
            3 => SymbolRegular.Battery324,
            2 => SymbolRegular.Battery224,
            1 => SymbolRegular.Battery124,
            _ => SymbolRegular.Battery024,
        };

        _percentRemaining.Text = $"{batteryInfo.BatteryPercentage}%";
        _status.Text = GetStatusText(batteryInfo);
        _lowBattery.Visibility = batteryInfo.IsLowBattery ? Visibility.Visible : Visibility.Collapsed;
        _lowWattageCharger.Visibility = powerAdapterStatus == PowerAdapterStatus.ConnectedLowWattage ? Visibility.Visible : Visibility.Collapsed;

        if (batteryInfo.BatteryTemperatureC is not null)
            _batteryTemperatureText.Text = GetTemperatureText(batteryInfo.BatteryTemperatureC);
        else
            _batteryTemperatureCardControl.Visibility = Visibility.Collapsed;

        if (!batteryInfo.IsCharging && onBatterySince.HasValue)
        {
            var onBatterySinceValue = onBatterySince.Value;
            var dateText = onBatterySinceValue.ToString("G", Resource.Culture);
            var duration = DateTime.Now.Subtract(onBatterySinceValue);
            _onBatterySinceText.Text = $"{dateText} ({duration.Humanize(2, Resource.Culture, minUnit: TimeUnit.Second)})";
        }
        else
        {
            _onBatterySinceText.Text = "-";
        }

        _batteryMinDischargeRateText.Text = $"{batteryInfo.MinDischargeRate / 1000.0:+0.00;-0.00;0.00} W";
        _batteryMaxDischargeRateText.Text = $"{batteryInfo.MaxDischargeRate / 1000.0:+0.00;-0.00;0.00} W";
        _batteryCapacityText.Text = $"{batteryInfo.EstimateChargeRemaining / 1000.0:0.00} Wh";
        _batteryFullChargeCapacityText.Text = $"{batteryInfo.FullChargeCapacity / 1000.0:0.00} Wh";
        _batteryDesignCapacityText.Text = $"{batteryInfo.DesignCapacity / 1000.0:0.00} Wh";
        _batteryHealthText.Text = $"{batteryInfo.BatteryHealth:0.00} %";

        if (batteryInfo.ManufactureDate is not null)
            _batteryManufactureDateText.Text = batteryInfo.ManufactureDate?.ToString(LocalizationHelper.ShortDateFormat) ?? "-";
        else
            _batteryManufactureDateCardControl.Visibility = Visibility.Collapsed;

        if (batteryInfo.FirstUseDate is not null)
            _batteryFirstUseDateText.Text = batteryInfo.FirstUseDate?.ToString(LocalizationHelper.ShortDateFormat) ?? "-";
        else
            _batteryFirstUseDateCardControl.Visibility = Visibility.Collapsed;

        _batteryCycleCountText.Text = $"{batteryInfo.CycleCount}";
    }

    private static string GetStatusText(BatteryInformation batteryInfo)
    {
        if (batteryInfo.IsCharging)
        {
            if (batteryInfo.DischargeRate > 0)
                return Resource.BatteryPage_ACAdapterConnectedAndCharging;

            return Resource.BatteryPage_ACAdapterConnectedNotCharging;
        }

        if (batteryInfo.BatteryLifeRemaining < 0)
            return Resource.BatteryPage_EstimatingBatteryLife;

        var time = TimeSpan.FromSeconds(batteryInfo.BatteryLifeRemaining).Humanize(2, Resource.Culture);
        return string.Format(Resource.BatteryPage_EstimatedBatteryLifeRemaining, time);
    }

    private string GetTemperatureText(double? temperature)
    {
        _batteryTemperatureCardControl.Tag = temperature;

        if (temperature is null)
            return "—";

        if (_settings.Store.TemperatureUnit == TemperatureUnit.F)
        {
            temperature *= 9.0 / 5.0;
            temperature += 32;
            return $"{temperature:0.0} {Resource.Fahrenheit}";
        }

        return $"{temperature:0.0} {Resource.Celsius}";
    }
}
