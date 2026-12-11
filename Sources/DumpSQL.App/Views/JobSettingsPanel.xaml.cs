using System.Windows;
using System.Windows.Controls;

namespace DumpSQL.App.Views;

public partial class JobSettingsPanel : UserControl
{
    /// <summary>Starts with the server load settings folded away (their defaults suit most jobs); keeps dialogs short on small screens.</summary>
    public static readonly DependencyProperty ThrottleCollapsedProperty = DependencyProperty.Register(
        nameof(ThrottleCollapsed), typeof(bool), typeof(JobSettingsPanel),
        new PropertyMetadata(false, (d, e) => ((JobSettingsPanel)d).ThrottleExpander.IsExpanded = !(bool)e.NewValue));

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
