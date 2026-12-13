using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Sparkie.Core.Devices;

namespace Sparkie.App.Controls;

public static class Converters
{
    public static readonly IBrush RunningBrush = new ImmutableSolidColorBrush(Color.Parse("#4ADE80"));
    public static readonly IBrush BusyBrush = new ImmutableSolidColorBrush(Color.Parse("#FFB547"));
    public static readonly IBrush ErrorBrush = new ImmutableSolidColorBrush(Color.Parse("#FF5D73"));
    public static readonly IBrush IdleBrush = new ImmutableSolidColorBrush(Color.Parse("#5C6370"));

    /// <summary>A light's connection state as a status-dot colour.</summary>
    public static readonly IValueConverter StateBrush = new FuncValueConverter<OutputState?, IBrush>(state => state switch
    {
        OutputState.Running => RunningBrush,
        OutputState.Connecting or OutputState.Retrying => BusyBrush,
        OutputState.Unavailable => ErrorBrush,
        _ => IdleBrush,
    });

    public static readonly IValueConverter SyncBrush = new FuncValueConverter<bool, IBrush>(syncing => syncing ? RunningBrush : IdleBrush);

    public static readonly IValueConverter Percent = new FuncValueConverter<double, string>(v => string.Create(CultureInfo.InvariantCulture, $"{v:0}%"));

    public static readonly IValueConverter Decimal2 = new FuncValueConverter<double, string>(v => v.ToString("0.00", CultureInfo.InvariantCulture));

    public static readonly IValueConverter Whole = new FuncValueConverter<double, string>(v => v.ToString("0", CultureInfo.InvariantCulture));

    public static readonly IValueConverter Milliseconds = new FuncValueConverter<double, string>(v => string.Create(CultureInfo.InvariantCulture, $"{v:0} ms"));
}
