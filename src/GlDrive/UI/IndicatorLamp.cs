using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media.Animation;

namespace GlDrive.UI;

public enum LampState
{
    /// <summary>Unlit: the subsystem is off, unconfigured or idle.</summary>
    Off,
    /// <summary>Steady green: healthy and at rest.</summary>
    Ok,
    /// <summary>Breathing: work is in flight right now.</summary>
    Live,
    /// <summary>Slow amber pulse: degraded or waiting on something.</summary>
    Warn,
    /// <summary>Steady red: down or failed.</summary>
    Bad,
}

/// <summary>
/// A panel indicator lamp: an LED with a halo, and an optional label as its content. The state
/// is always carried by the label/tooltip and the automation help text too, never by hue alone.
/// </summary>
public class IndicatorLamp : ContentControl
{
    public static readonly DependencyProperty StateProperty = DependencyProperty.Register(
        nameof(State), typeof(LampState), typeof(IndicatorLamp),
        new PropertyMetadata(LampState.Off, (d, _) => ((IndicatorLamp)d).OnStateChanged()));

    private static readonly DependencyPropertyKey IsPulsingKey = DependencyProperty.RegisterReadOnly(
        nameof(IsPulsing), typeof(bool), typeof(IndicatorLamp), new PropertyMetadata(false));
    public static readonly DependencyProperty IsPulsingProperty = IsPulsingKey.DependencyProperty;

    public static readonly DependencyProperty LampSizeProperty = DependencyProperty.Register(
        nameof(LampSize), typeof(double), typeof(IndicatorLamp), new PropertyMetadata(8.0));

    static IndicatorLamp()
    {
        FocusableProperty.OverrideMetadata(typeof(IndicatorLamp), new FrameworkPropertyMetadata(false));
        IsTabStopProperty.OverrideMetadata(typeof(IndicatorLamp), new FrameworkPropertyMetadata(false));
    }

    public IndicatorLamp() => OnStateChanged();

    public LampState State
    {
        get => (LampState)GetValue(StateProperty);
        set => SetValue(StateProperty, value);
    }

    /// <summary>True while the lamp should breathe (in-flight or degraded, and motion is allowed).</summary>
    public bool IsPulsing => (bool)GetValue(IsPulsingProperty);

    /// <summary>Diameter of the lit core; the halo extends past it.</summary>
    public double LampSize
    {
        get => (double)GetValue(LampSizeProperty);
        set => SetValue(LampSizeProperty, value);
    }

    private void OnStateChanged()
    {
        SetValue(IsPulsingKey, Fx.MotionEnabled && State is LampState.Live or LampState.Warn);
        AutomationProperties.SetHelpText(this, LampStates.Describe(State));
    }
}

/// <summary>Motion helpers shared by the themed control templates.</summary>
public static class Fx
{
    /// <summary>
    /// False when Windows has "animation effects" turned off, so every pulse, shimmer and fade
    /// stays still for people who asked for that.
    /// </summary>
    public static bool MotionEnabled { get; set; } = SystemParameters.ClientAreaAnimation;

    /// <summary>Marks a progress bar (or any control) as showing work in flight right now.</summary>
    public static readonly DependencyProperty IsLiveProperty = DependencyProperty.RegisterAttached(
        "IsLive", typeof(bool), typeof(Fx),
        new PropertyMetadata(false, null, (_, value) => (bool)value && MotionEnabled));

    public static bool GetIsLive(DependencyObject o) => (bool)o.GetValue(IsLiveProperty);
    public static void SetIsLive(DependencyObject o, bool value) => o.SetValue(IsLiveProperty, value);

    /// <summary>Short opacity fade for content that was just swapped in.</summary>
    public static void FadeIn(UIElement? element, double fromOpacity = 0.0, int milliseconds = 160)
    {
        if (element == null || !MotionEnabled) return;
        var fade = new DoubleAnimation(fromOpacity, 1.0, TimeSpan.FromMilliseconds(milliseconds))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop,
        };
        Timeline.SetDesiredFrameRate(fade, 60);
        element.BeginAnimation(UIElement.OpacityProperty, fade);
    }
}

/// <summary>Maps the dashboard's existing status values onto lamp states.</summary>
public static partial class LampStates
{
    public static string Describe(LampState state) => state switch
    {
        LampState.Ok => "OK",
        LampState.Live => "Active",
        LampState.Warn => "Needs attention",
        LampState.Bad => "Down",
        _ => "Off",
    };

    /// <summary>Lit with <paramref name="lit"/> while the count is above zero.</summary>
    public static LampState FromCount(int count, LampState lit) => count > 0 ? lit : LampState.Off;

    public static LampState FromServers(int connected, int configured)
    {
        if (configured <= 0) return LampState.Off;
        if (connected >= configured) return LampState.Ok;
        return connected > 0 ? LampState.Warn : LampState.Bad;
    }

    /// <summary>Reads the status-strip segment: "IRC ○ off", "IRC ● site", "IRC ◌ site", "IRC ● 1/2".</summary>
    public static LampState FromIrc(string? compactStatus)
    {
        if (string.IsNullOrWhiteSpace(compactStatus) || compactStatus.Contains("off", StringComparison.OrdinalIgnoreCase))
            return LampState.Off;
        if (compactStatus.Contains('◌')) return LampState.Warn;
        if (!compactStatus.Contains('●')) return LampState.Bad;
        var ratio = RatioRegex().Match(compactStatus);
        return ratio.Success && ratio.Groups[1].Value != ratio.Groups[2].Value ? LampState.Warn : LampState.Ok;
    }

    /// <summary>Reads "Problems (N)".</summary>
    public static LampState FromProblems(string? badge)
    {
        var match = CountRegex().Match(badge ?? "");
        return match.Success && int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) > 0
            ? LampState.Warn
            : LampState.Ok;
    }

    /// <summary>
    /// Overall readiness from connectivity alone: the worse of the FTP sites and IRC. Open
    /// problems are advisories with their own tile, so a long-standing list cannot pin this amber.
    /// </summary>
    public static LampState Overall(LampState servers, LampState irc)
    {
        if (servers == LampState.Bad) return LampState.Bad;
        if (servers == LampState.Warn || irc is LampState.Warn or LampState.Bad) return LampState.Warn;
        return servers == LampState.Off && irc == LampState.Off ? LampState.Off : LampState.Ok;
    }

    public static string Word(LampState state) => state switch
    {
        LampState.Ok or LampState.Live => "NOMINAL",
        LampState.Warn => "DEGRADED",
        LampState.Bad => "ALERT",
        _ => "STANDBY",
    };

    /// <summary>Short tile value for the IRC status-strip segment: a ratio, or UP / LINKING / DOWN / OFF.</summary>
    public static string IrcValue(string? compactStatus)
    {
        var ratio = RatioRegex().Match(compactStatus ?? "");
        if (ratio.Success) return ratio.Value;
        return FromIrc(compactStatus) switch
        {
            LampState.Ok => "UP",
            LampState.Warn => "LINKING",
            LampState.Bad => "DOWN",
            _ => "OFF",
        };
    }

    public static int ProblemCount(string? badge)
    {
        var match = CountRegex().Match(badge ?? "");
        return match.Success ? int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
    }

    public static LampState FromSiteTag(string? tag) => tag switch
    {
        "OFFLINE" => LampState.Bad,
        "DISABLED" or "IRC ONLY" or null or "" => LampState.Off,
        _ => LampState.Ok,
    };

    /// <summary>Download, race and extraction status words.</summary>
    public static LampState FromStatus(string? status) => status switch
    {
        "Downloading" or "Extracting" or "Verifying" or "Transferring" or "Racing" or "Running" or "Scanning" => LampState.Live,
        "Completed" or "Done" or "Complete" => LampState.Ok,
        "Queued" or "Paused" or "Waiting" or "Pending" => LampState.Warn,
        "Failed" or "Error" => LampState.Bad,
        _ => LampState.Off,
    };

    [GeneratedRegex(@"(\d+)/(\d+)")]
    private static partial Regex RatioRegex();

    [GeneratedRegex(@"\((\d+)\)")]
    private static partial Regex CountRegex();
}

/// <summary>True while a download/race/extraction status word means work is in flight.</summary>
public sealed class LiveStatusConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        LampStates.FromStatus(value as string) == LampState.Live;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

/// <summary>
/// XAML bridge to <see cref="LampStates"/>. ConverterParameter picks the mapping: "servers"
/// (multi: connected, configured), "irc", "problems", "sitetag", "status", or a lamp state name
/// ("Live", "Warn", "Ok", "Bad") to light while a count is above zero.
/// </summary>
public sealed class LampStateConverter : IValueConverter, IMultiValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var kind = parameter as string ?? "";
        return kind switch
        {
            "irc" => LampStates.FromIrc(value as string),
            "problems" => LampStates.FromProblems(value as string),
            "sitetag" => LampStates.FromSiteTag(value as string),
            "status" => LampStates.FromStatus(value as string),
            "word" => LampStates.Word(value is LampState state ? state : LampState.Off),
            "ircvalue" => LampStates.IrcValue(value as string),
            "problemcount" => LampStates.ProblemCount(value as string).ToString(culture),
            _ => LampStates.FromCount(ToInt(value), Enum.TryParse<LampState>(kind, out var lit) ? lit : LampState.Ok),
        };
    }

    public object Convert(object?[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        if (values.Length < 2) return LampState.Off;
        var servers = LampStates.FromServers(ToInt(values[0]), ToInt(values[1]));
        return parameter as string == "overall" && values.Length >= 3
            ? LampStates.Overall(servers, LampStates.FromIrc(values[2] as string))
            : servers;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;

    public object[] ConvertBack(object? value, Type[] targetTypes, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    private static int ToInt(object? value) => value switch
    {
        int i => i,
        long l => (int)Math.Min(l, int.MaxValue),
        double d => (int)d,
        string s when int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) => n,
        _ => 0,
    };
}
