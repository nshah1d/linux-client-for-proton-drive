using System.Globalization;
using Avalonia;
using Avalonia.Data.Converters;

namespace DriveLinux.App.Views;

/// <summary>Finds a drawing or brush by the key a view model names, in the appearance the app is showing.</summary>
public sealed class ResourceKeyConverter : IValueConverter
{
    public static ResourceKeyConverter Instance { get; } = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string key && Application.Current is { } app && app.TryGetResource(key, app.ActualThemeVariant, out var found) ? found : null;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
