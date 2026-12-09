using System.Windows;
using System.Windows.Threading;
using DumpSQL.Core.Engine;

namespace DumpSQL.App.Views;

/// <summary>60 second countdown before sleep / hibernate / shutdown.</summary>
public partial class CountdownWindow : Window
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly CompletionAction _action;
    private int _left = 60;

    public CountdownWindow(CompletionAction action)
    {
        InitializeComponent();
        _action = action;
        Update();
        _timer.Tick += (_, _) =>
        {
            _left--;
            Update();
            if (_left <= 0)
            {
                _timer.Stop();
                DialogResult = true;
            }
        };
        _timer.Start();
        Closed += (_, _) => _timer.Stop();
    }

    private void Update()
    {
        Message.Text = $"All tasks completed. {_action} in {_left} seconds…";
        Bar.Value = 60 - _left;
    }

    private void Now_Click(object sender, RoutedEventArgs e)
    {
        _timer.Stop();
        DialogResult = true;
    }
}
