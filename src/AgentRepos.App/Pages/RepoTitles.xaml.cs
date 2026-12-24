namespace AgentRepos.App.Pages;

/// <summary>The title row of the repositories. A click on a title sorts the rows.</summary>
public partial class RepoTitles : ContentView
{
    /// <summary>The key of the title.</summary>
    public event Action<string>? Clicked;

    public RepoTitles()
    {
        InitializeComponent();
        foreach (var t in Row.OfType<SortTitle>()) t.Clicked += k => Clicked?.Invoke(k);
    }

    public void Show(string sort, bool down) { foreach (var t in Row.OfType<SortTitle>()) t.Show(t.Key == sort ? down : null); }
}

/// <summary>The title of a column: a button, with an arrow when the rows are sorted by it. The titles of numbers are at the right side, like the numbers.</summary>
public sealed class SortTitle : Grid
{
    // A card without colours: only this kind of button is as wide as the cell.
    readonly IconButton _button = new() { Kind = ButtonKind.Card, HeightRequest = 26, Margin = new(-6, 0), VerticalOptions = LayoutOptions.Center };
    readonly Label _text = new() { StyleClass = ["ColumnHead"], VerticalOptions = LayoutOptions.Center };
    readonly Icon _arrow = new() { Size = 11, IsVisible = false };
    readonly HorizontalStackLayout _line = new() { Spacing = 3, InputTransparent = true };

    public string Text { get => _text.Text; set { _text.Text = value; Show(null); } }
    public string Tip { set => ToolTipProperties.SetText(_button, value); }
    public string Key { get; set { field = value; _button.AutomationId = "sort-" + value; } } = "";
    /// <summary>The arrow is on the free side of the text, and it can use the space between the columns. So the text does not move.</summary>
    public bool Number
    {
        set
        {
            _line.HorizontalOptions = value ? LayoutOptions.End : LayoutOptions.Start;
            _line.Margin = value ? new(-14, 0, 0, 0) : new(0, 0, -14, 0);
            _line.Remove(_arrow);
            _line.Insert(value ? 0 : 1, _arrow);
        }
    }
    public event Action<string>? Clicked;

    public SortTitle()
    {
        _line.Add(_text);
        _line.Add(_arrow);
        Number = true;
        _button.SetDynamicResource(IconButton.FillProperty, "None");
        _button.SetDynamicResource(IconButton.EdgeProperty, "None");
        _button.Clicked += (_, _) => Clicked?.Invoke(Key);
        Add(_button);
        Add(_line);
    }

    /// <param name="down">Null when the rows are not sorted by this column.</param>
    public void Show(bool? down)
    {
        _arrow.IsVisible = down is not null;
        _arrow.Name = down == true ? "down" : "up";
        SemanticProperties.SetDescription(_button, Text + (down is null ? "" : down.Value ? ", sorted down" : ", sorted up"));
    }
}
