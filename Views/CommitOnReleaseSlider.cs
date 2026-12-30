using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using VrcPhotoManager.ViewModels;

namespace VrcPhotoManager.Views;

/// <summary>For a Slider whose Value binding uses UpdateSourceTrigger=Explicit: pushes the value
/// to the view model only when the user lets go (thumb drag finished, a click on the track, or a
/// key press) rather than on every step of a drag. Used by the face-match confidence sliders - a
/// filter change can ask before deselecting photos (MainViewModel.ConfirmDeselectHidden), and that
/// question must come once, at the value the user settled on, not dozens of times mid-drag.</summary>
public static class CommitOnReleaseSlider
{
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(CommitOnReleaseSlider), new PropertyMetadata(false, OnIsEnabledChanged));

    public static bool GetIsEnabled(DependencyObject d) => (bool)d.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject d, bool value) => d.SetValue(IsEnabledProperty, value);

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Slider slider || e.NewValue is not true) return;
        slider.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) => Commit(slider)));
        // handledEventsToo: the Slider marks the track click handled itself.
        slider.AddHandler(UIElement.PreviewMouseLeftButtonUpEvent,
            new MouseButtonEventHandler((_, _) => Commit(slider)), handledEventsToo: true);
        slider.KeyUp += (_, _) => Commit(slider);
    }

    /// <summary>Only when the value actually moved: a drag fires both DragCompleted and the
    /// mouse-up, and a key-up or a click on the thumb moves nothing - each of those pushing an
    /// unchanged value would re-run the filter guard (a second deselect question, or "Selected
    /// only" dropping its dimmed photos with no filter change at all).</summary>
    private static void Commit(Slider slider)
    {
        var expression = BindingOperations.GetBindingExpression(slider, RangeBase.ValueProperty);
        if (expression?.IsDirty == true) expression.UpdateSource();
    }
}

/// <summary>Formats a slider's live (not yet committed) value the same way as
/// MainViewModel.MinSuggestionConfidenceLabel, so the label next to a commit-on-release slider
/// still follows the drag.
///
/// Bound as a MultiBinding of (slider Value, the committed view-model value): the two sliders have
/// different maximums (0.25 on the main bar, 0.5 in Filter Photos), so a value set past a slider's
/// end leaves that slider pinned at its maximum - the label then shows the real committed value,
/// not the pinned one.</summary>
public sealed class ConfidenceLabelConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        double live = values.Length > 0 && values[0] is double l ? l : 0;
        double committed = values.Length > 1 && values[1] is double c ? c : live;
        double max = values.Length > 2 && values[2] is double m ? m : double.MaxValue;
        bool pinned = committed > max && Math.Abs(live - max) < 1e-9;
        return MainViewModel.FormatConfidenceLabel(pinned ? committed : live);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
