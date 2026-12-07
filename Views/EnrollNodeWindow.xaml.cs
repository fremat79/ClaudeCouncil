using System;
using System.Threading.Tasks;
using System.Windows;
using CouncilMesh.Core;

namespace ClaudeCouncilManager.Views;

/// <summary>
/// Enrolls a node on the hub (or rotates the token of an enrolled one) and shows its token, once:
/// the hub stores only its hash.
/// </summary>
public partial class EnrollNodeWindow : Window
{
    private readonly Func<string, Task<string>> _enroll;

    /// <param name="node">An enrolled node to give a new token, or null to ask for a name.</param>
    /// <param name="enroll">Asks the hub for the node's token.</param>
    public EnrollNodeWindow(string? node, Func<string, Task<string>> enroll)
    {
        InitializeComponent();
        _enroll = enroll;
        if (node is not null)
        {
            Heading.Text = $"New token for {node}";
            NodeName.Text = node;
            NodeName.IsReadOnly = true;
        }
        Loaded += (_, _) => NodeName.Focus();
    }

    private async void OnEnroll(object sender, RoutedEventArgs e)
    {
        var name = NodeName.Text.Trim();
        if (!Naming.IsValid(name))
        {
            ShowError("Use only letters, digits, - and _ (max 40).");
            return;
        }
        EnrollButton.IsEnabled = false;
        try
        {
            TokenBox.Text = await _enroll(name);
            Heading.Text = $"Node {name} enrolled";
            NamePanel.Visibility = Visibility.Collapsed;
            TokenPanel.Visibility = Visibility.Visible;
            TokenBox.Focus();
            TokenBox.SelectAll();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Net.WebSockets.WebSocketException)
        {
            ShowError(ex.Message);
            EnrollButton.IsEnabled = true;
        }
    }

    private void OnCopy(object sender, RoutedEventArgs e) => Clipboard.SetText(TokenBox.Text);

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }
}
