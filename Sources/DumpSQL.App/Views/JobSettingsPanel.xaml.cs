using System.Windows;
using System.Windows.Controls;

namespace DumpSQL.App.Views;

public partial class JobSettingsPanel : UserControl
{
    /// <summary>Starts with the server load settings folded away (their defaults suit most jobs); keeps dialogs short on small screens.</summary>
    public static readonly DependencyProperty ThrottleCollapsedProperty = DependencyProperty.Register(
        nameof(ThrottleCollapsed), typeof(bool), typeof(JobSettingsPanel),
        new PropertyMetadata(false, (d, e) => ((JobSettingsPanel)d).ThrottleExpander.IsExpanded = !(bool)e.NewValue));

    /// <summary>Which parts are shown, so a dialog can put "when to start" in view and the rest under "More options".</summary>
    public static readonly DependencyProperty ShowThrottleProperty = DependencyProperty.Register(
        nameof(ShowThrottle), typeof(bool), typeof(JobSettingsPanel), new PropertyMetadata(true, (d, _) => ((JobSettingsPanel)d).UpdateParts()));

    public static readonly DependencyProperty ShowStartProperty = DependencyProperty.Register(
        nameof(ShowStart), typeof(bool), typeof(JobSettingsPanel), new PropertyMetadata(true, (d, _) => ((JobSettingsPanel)d).UpdateParts()));

    public static readonly DependencyProperty ShowCompletionProperty = DependencyProperty.Register(
        nameof(ShowCompletion), typeof(bool), typeof(JobSettingsPanel), new PropertyMetadata(true, (d, _) => ((JobSettingsPanel)d).UpdateParts()));

    public bool ShowThrottle
    {
        get => (bool)GetValue(ShowThrottleProperty);
        set => SetValue(ShowThrottleProperty, value);
    }

    public bool ShowStart
    {
        get => (bool)GetValue(ShowStartProperty);
        set => SetValue(ShowStartProperty, value);
    }

    public bool ShowCompletion
    {
        get => (bool)GetValue(ShowCompletionProperty);
        set => SetValue(ShowCompletionProperty, value);
    }

    private void UpdateParts()
    {
        static Visibility V(bool b) => b ? Visibility.Visible : Visibility.Collapsed;
        ThrottleExpander.Visibility = V(ShowThrottle);
        StartPart.Visibility = V(ShowStart);
        CompletionPart.Visibility = V(ShowCompletion);
        ScheduleGroup.Visibility = V(ShowStart || ShowCompletion);
        ScheduleGroup.Header = ShowStart && ShowCompletion ? "Schedule and completion" : ShowStart ? "When to run" : "When finished";
    }

    public JobSettingsPanel()
    {
        InitializeComponent();
    }

    public bool ThrottleCollapsed
    {
        get => (bool)GetValue(ThrottleCollapsedProperty);
        set => SetValue(ThrottleCollapsedProperty, value);
    }
}
