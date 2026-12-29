using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;
using SendAlerts.Converters;
using SendAlerts.Core.Interfaces;
using SendAlerts.Models;
using SendAlerts.ViewModels;

namespace SendAlerts.Tests;

public class ConvertersTests
{
    private static object? Convert(IValueConverter converter, object? value)
        => converter.Convert(value, typeof(object), null, CultureInfo.InvariantCulture);

    // One test for all brush converters: a brush can only be read on the thread that created it,
    // and the converters create their static brushes on first use.
    [Fact]
    public void BrushConverters_ReturnColorForState()
    {
        (IValueConverter Converter, string On, string Off)[] cases =
        [
            (StatusColorConverter.Instance, ChartColors.StatusActive, ChartColors.StatusInactive),
            (EnabledForegroundConverter.Instance, ChartColors.EnabledFg, ChartColors.DisabledFg),
            (EnabledColorConverter.Instance, ChartColors.EnabledGreen, ChartColors.DisabledGray)
        ];

        foreach (var (converter, on, off) in cases)
        {
            Assert.Equal(Color.Parse(on), ColorFor(converter, true));
            Assert.Equal(Color.Parse(off), ColorFor(converter, false));
            Assert.Equal(Color.Parse(off), ColorFor(converter, null));
            Assert.Equal(Color.Parse(off), ColorFor(converter, "true"));
        }

        static Color ColorFor(IValueConverter converter, object? value)
            => Assert.IsType<SolidColorBrush>(Convert(converter, value)).Color;
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(0, false)]
    [InlineData(-1, false)]
    [InlineData(0.1, true)]
    [InlineData(0.0, false)]
    [InlineData(-0.1, false)]
    [InlineData(double.NaN, false)]
    [InlineData(0.1f, true)]
    [InlineData(0f, false)]
    [InlineData(float.NaN, false)]
    [InlineData("5", false)]
    [InlineData(null, false)]
    public void GreaterThanZeroConverter_VariousInputs(object? value, bool expected)
    {
        Assert.Equal(expected, Convert(GreaterThanZeroConverter.Instance, value));
    }

    [Theory]
    [InlineData(true, "ON")]
    [InlineData(false, "OFF")]
    [InlineData(null, "OFF")]
    [InlineData("true", "OFF")]
    public void EnabledTextConverter_VariousInputs(object? value, string expected)
    {
        Assert.Equal(expected, Convert(EnabledTextConverter.Instance, value));
    }

    [Fact]
    public void ActionTypeVisibilityConverter_EachPanelMatchesOnlyItsOwnType()
    {
        var panels = new Dictionary<AlertActionType, ActionTypeMatchConverter>
        {
            [AlertActionType.CommandLine] = ActionTypeVisibilityConverter.CommandLine,
            [AlertActionType.Telegram] = ActionTypeVisibilityConverter.Telegram,
            [AlertActionType.Discord] = ActionTypeVisibilityConverter.Discord,
            [AlertActionType.Email] = ActionTypeVisibilityConverter.Email,
            [AlertActionType.HttpWebhook] = ActionTypeVisibilityConverter.HttpWebhook,
            [AlertActionType.SystemShutdown] = ActionTypeVisibilityConverter.SystemShutdown
        };

        // Exactly one settings panel is visible for every type, including types added later
        foreach (var selected in Enum.GetValues<AlertActionType>())
        {
            var visible = panels.Where(p => Equals(true, Convert(p.Value, selected))).Select(p => p.Key);
            Assert.Equal([selected], visible);
        }

        Assert.All(panels.Values, c => Assert.Equal(false, Convert(c, null)));
    }

    [Fact]
    public void ActionTypeIconConverter_EveryTypeHasItsOwnIcon()
    {
        var fallback = Convert(ActionTypeIconConverter.Instance, null);
        var icons = Enum.GetValues<AlertActionType>()
            .Select(t => Convert(ActionTypeIconConverter.Instance, t))
            .ToList();

        Assert.Equal("\u2022", fallback);
        Assert.DoesNotContain(fallback, icons);
        Assert.Equal(icons.Count, icons.Distinct().Count());
    }
}
