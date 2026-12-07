using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using ClaudeCouncilManager.ViewModels;

namespace ClaudeCouncilManager;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            // The token box can't bind (PasswordBox): it is cleared once Connect has saved the token.
            if (e.NewValue is MainViewModel vm) vm.Settings.HubTokenSaved += () => HubTokenBox.Clear();
        };
    }

    private void OnHubTokenChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm) vm.Settings.HubTokenInput = HubTokenBox.Password;
    }

    /// <summary>The ▾ next to Resume opens the list of the council's runs (also on right-click).</summary>
    private void OnRunsMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button) return;
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    /// <summary>Reads the runs each time the menu opens: sessions may have been renamed or added since.</summary>
    private void OnRunsMenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu { DataContext: CouncilViewModel council }) _ = council.LoadRunsAsync();
    }
}
