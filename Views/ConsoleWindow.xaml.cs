using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using ClaudeCouncilManager.Services;
using ClaudeCouncilManager.ViewModels;

namespace ClaudeCouncilManager.Views;

/// <summary>
/// The console of a network council: one window per council, reused when opened again. It follows
/// the newest entries unless the user scrolled up to read.
/// </summary>
public partial class ConsoleWindow : Window
{
    private static readonly Dictionary<Guid, ConsoleWindow> Open_ = new();

    private readonly ConsoleViewModel _vm;
    private bool _follow = true;

    private ConsoleWindow(ConsoleViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        ((INotifyCollectionChanged)EntryList.Items).CollectionChanged += OnEntriesChanged;
        Loaded += (_, _) =>
        {
            ScrollToEnd();
            DraftBox.Focus();
        };
        Closed += (_, _) =>
        {
            ((INotifyCollectionChanged)EntryList.Items).CollectionChanged -= OnEntriesChanged;
            Open_.Remove(vm.Council.Id);
            vm.Dispose();
        };
    }

    public static void Open(CouncilViewModel council, HubConnection hub)
    {
        if (Open_.TryGetValue(council.Id, out var existing))
        {
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }
        var window = new ConsoleWindow(new ConsoleViewModel(council, hub));
        Open_[council.Id] = window;
        window.Show();
    }

    /// <summary>Closes every console (the app is exiting).</summary>
    public static void CloseAll()
    {
        foreach (var w in Open_.Values.ToList()) w.Close();
    }

    private void OnEntriesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_follow && e.Action is NotifyCollectionChangedAction.Add or NotifyCollectionChangedAction.Reset)
            Dispatcher.BeginInvoke(ScrollToEnd);
    }

    private void ScrollToEnd()
    {
        if (EntryList.Items.Count > 0) EntryList.ScrollIntoView(EntryList.Items[^1]);
    }

    private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        // Only the user's scrolling changes the mode; growth of the list doesn't.
        if (e.ExtentHeightChange == 0)
            _follow = e.VerticalOffset >= e.ExtentHeight - e.ViewportHeight - 4;
    }
}
