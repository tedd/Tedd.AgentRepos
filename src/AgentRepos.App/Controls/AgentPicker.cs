namespace AgentRepos.App.Controls;

/// <summary>Switches agents on and off in a filter. Nothing selected = all.</summary>
public sealed class AgentPicker : HorizontalStackLayout
{
    readonly Dictionary<string, (IconButton Button, AgentIcon Icon)> _parts = [];
    HashSet<string> _selected = [];

    /// <summary>The agents to choose from, in this order. A selected agent that is not in a new list is not selected any more.</summary>
    public IReadOnlyList<string> Agents { get => [.. _parts.Keys]; set { if (!_parts.Keys.SequenceEqual(value)) Make(value); } }
    public IReadOnlySet<string> Selected { get => _selected; set { _selected = [.. value]; Paint(); } }
    /// <summary>The user changed the filter.</summary>
    public event Action? Changed;

    public AgentPicker()
    {
        Spacing = 2;
        VerticalOptions = LayoutOptions.Center;
        SemanticProperties.SetDescription(this, "Filter by agent");
        Make(AgentIds.Trackable);
    }

    void Make(IReadOnlyList<string> agents)
    {
        _parts.Clear();
        Children.Clear();
        foreach (var a in agents)
        {
            var b = new IconButton { Kind = ButtonKind.Quiet, WidthRequest = 30, HeightRequest = 30, AutomationId = "agent-" + a };
            var i = new AgentIcon { Agent = a, InputTransparent = true, HorizontalOptions = LayoutOptions.Center };
            b.Clicked += (_, _) => Toggle(a);
            _parts[a] = (b, i);
            Children.Add(new Grid { b, i });
        }
        _selected.IntersectWith(agents);
        Paint();
    }

    void Toggle(string a)
    {
        if (!_selected.Remove(a)) _selected.Add(a);
        if (_selected.Count == _parts.Count) _selected.Clear();
        Paint();
        Changed?.Invoke();
    }

    void Paint()
    {
        foreach (var (a, (b, i)) in _parts)
        {
            bool on = _selected.Count == 0 || _selected.Contains(a);
            i.Opacity = on ? 1 : 0.35;
            var name = AgentIds.DisplayName(a);
            ToolTipProperties.SetText(b, _selected.Count == 0 ? "Show only " + name : !on ? "Show " + name + " too" : _selected.Count == 1 ? "Show all agents" : "Hide " + name);
            SemanticProperties.SetDescription(b, AgentIds.DisplayName(a) + (on ? ", shown" : ", not shown"));
        }
    }
}
