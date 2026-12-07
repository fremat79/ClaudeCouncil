using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using ClaudeCouncilManager.Services;
using CouncilMesh.Core.Protocol;

namespace ClaudeCouncilManager.ViewModels;

/// <summary>A member as the console shows it: where it runs and what it's doing.</summary>
public sealed record ConsoleMember(string Address, string Name, string Node, bool IsCoordinator, string State, Brush Color)
{
    public bool IsRunning => AgentStates.IsRunning(State);
}

/// <summary>
/// A network council's console: what its agents do (text, tool calls, denials, messages between
/// them) and a box to write to one of them, as the user.
/// </summary>
public sealed class ConsoleViewModel : ObservableObject, IDisposable
{
    private readonly HubConnection _hub;
    private ConsoleMember? _target;
    private bool _onlyTarget;
    private string _draft = "";
    private string? _error;
    private bool _sending;

    public ConsoleViewModel(CouncilViewModel council, HubConnection hub)
    {
        Council = council;
        _hub = hub;
        Entries = new ListCollectionView(hub.Log(council.Name));
        SendCommand = new RelayCommand(async _ => await SendAsync(), _ => CanSend);
        _hub.StateChanged += RefreshMembers;
        _hub.PropertyChanged += OnHubPropertyChanged;
        RefreshMembers();
    }

    public CouncilViewModel Council { get; }

    public string Title => $"{Council.Name} · console";

    public string HubStatus => _hub.Status;

    public ListCollectionView Entries { get; }

    public ObservableCollection<ConsoleMember> Members { get; } = new();

    /// <summary>Who the message box writes to; also the filter when <see cref="OnlyTarget"/> is on.</summary>
    public ConsoleMember? Target
    {
        get => _target;
        set
        {
            if (!SetProperty(ref _target, value)) return;
            OnPropertyChanged(nameof(SendLabel));
            ApplyFilter();
        }
    }

    public bool OnlyTarget
    {
        get => _onlyTarget;
        set
        {
            if (SetProperty(ref _onlyTarget, value)) ApplyFilter();
        }
    }

    public string Draft
    {
        get => _draft;
        set
        {
            if (SetProperty(ref _draft, value)) CommandManager.InvalidateRequerySuggested();
        }
    }

    public string SendLabel => Target is null ? "Send" : $"Send to {Target.Name}";

    public string? Error
    {
        get => _error;
        private set => SetProperty(ref _error, value);
    }

    public ICommand SendCommand { get; }

    private bool CanSend => !_sending && Target is not null && _hub.IsConnected && !string.IsNullOrWhiteSpace(Draft);

    private async Task SendAsync()
    {
        if (Target is not { } target) return;
        _sending = true;
        Error = null;
        try
        {
            // Delivered when the agent is running; queued on the hub until then.
            await _hub.SayAsync(target.Address, Draft.Trim());
            Draft = "";
        }
        catch (InvalidOperationException ex)
        {
            Error = ex.Message;
        }
        finally
        {
            _sending = false;
            CommandManager.InvalidateRequerySuggested();
        }
    }

    private void RefreshMembers()
    {
        var selected = Target?.Address;
        var coordinator = Council.Coordinator;
        var rows = Council.Members.Select(m =>
        {
            var address = CouncilMesh.Core.Naming.SessionName(Council.Name, m.Name);
            var state = _hub.Agent(address)?.State ?? "not started";
            var node = _hub.Node(m.Node);
            if (node is { Online: false } && AgentStates.IsRunning(state)) state = "node offline";
            return new ConsoleMember(address, m.Name, m.Node, m == coordinator, state, m.ColorBrush);
        }).ToList();

        // Clear() makes the ListBox push a null selection into Target: restore it through the
        // setter, so the button label and the member filter follow.
        Members.Clear();
        foreach (var r in rows) Members.Add(r);
        _target = null;
        Target = Members.FirstOrDefault(m => m.Address == selected)
                 ?? Members.FirstOrDefault(m => m.IsCoordinator) ?? Members.FirstOrDefault();
        OnPropertyChanged(nameof(HubStatus));
        CommandManager.InvalidateRequerySuggested();
    }

    private void ApplyFilter()
    {
        var target = Target?.Address;
        Entries.Filter = OnlyTarget && target is not null
            ? o => o is ConsoleEntry e && (Same(e.Agent, target) || Same(e.To, target))
            : null;
    }

    private static bool Same(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private void OnHubPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(HubConnection.Status)) OnPropertyChanged(nameof(HubStatus));
    }

    public void Dispose()
    {
        _hub.StateChanged -= RefreshMembers;
        _hub.PropertyChanged -= OnHubPropertyChanged;
        Entries.DetachFromSourceCollection();
    }
}
