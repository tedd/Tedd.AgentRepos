using System.Collections.ObjectModel;
using System.Diagnostics;
using Microsoft.UI.Dispatching;
using W = Microsoft.UI.Xaml;
using WC = Microsoft.UI.Xaml.Controls;

namespace AgentRepos.App.Pages;

public sealed class MessageLine(long id, MessageItem m) : Line<MessageItem>("m" + id, m) { public long Id => id; }
/// <summary>A tool call, or a note of the agent program. One line of text.</summary>
public sealed class ToolLine(long id, string text) : Line<string>("m" + id, text);

/// <summary>The right side: one chat with its messages.</summary>
public partial class ChatBrowser
{
    const int Page = 80, ClipAt = 6000, StartOfLong = 4000;
    /// <summary>Time for one part of the messages. After it the window can answer.</summary>
    const int PartMs = 5;

    /// <param name="Body">Null for a tool call or a note.</param>
    sealed record Message(MessageRow Row, MessageBody? Body);

    readonly ObservableCollection<Line> _shown = [];
    readonly HashSet<long> _full = [];
    ConversationRow? _chat;
    /// <summary>The messages that were read. The first one has the position <see cref="_from"/> in the chat, and the chat has <see cref="_count"/>.</summary>
    readonly List<Message> _msgs = [];
    int _from, _count, _opens, _opensAtForget;
    /// <summary>The part of <see cref="_msgs"/> that has controls, and the message from which this part grows.</summary>
    int _top, _end, _near;
    long? _hit, _at;
    string _words = "";
    bool _tools, _paging, _filling;
    /// <summary>The messages that the user sees first are not made yet.</summary>
    bool _first;
    Task _settled = Task.CompletedTask;

    void SetupMessages()
    {
        BindableLayout.SetItemTemplateSelector(Messages, new ByLine((DataTemplate)Resources[nameof(MessageLine)], (DataTemplate)Resources[nameof(ToolLine)]));
        BindableLayout.SetItemsSource(Messages, _shown);
        Tools.HandlerChanged += (_, _) =>
        {
            // The check box of MAUI has no text. That of Windows has one, and a click on it works too.
            if (Tools.Handler?.PlatformView is not WC.CheckBox c) return;
            c.Content = new WC.TextBlock { Text = "Show tool calls", FontSize = 13, Foreground = ChatBrushes.Of("Ink2") };
            c.Padding = new(8, 0, 0, 0);
            c.VerticalContentAlignment = W.VerticalAlignment.Center;
        };
        View.HandlerChanged += (_, _) =>
        {
            if (Viewer is not { } v) return;
            // The message at the top edge stays in its place when messages come above it. With 0 Windows does not do this at the start of the chat.
            v.VerticalAnchorRatio = 0.000001;
            v.IsTabStop = true; // for the arrow keys and "page down"
            // At the first visit of the page the chat can be read before the view has a size.
            v.SizeChanged += (_, _) => { if (_first) Dispatcher.Later(ShowMessages); };
        };
    }

    sealed class ByLine(DataTemplate message, DataTemplate tool) : DataTemplateSelector
    {
        protected override DataTemplate OnSelectTemplate(object item, BindableObject container) => item is ToolLine ? tool : message;
    }

    WC.ScrollViewer? Viewer => View.Handler?.PlatformView as WC.ScrollViewer;

    // ---------- open ----------

    async Task OpenChatAsync(long id, long? hit, long? at = null)
    {
        int mine = ++_opens;
        bool tools = _tools = Ui.ShowTools;
        var index = Engine.Index;
        var (chat, count, from, msgs) = await Task.Run(() =>
        {
            int n = index.CountMessages(id, tools);
            // At a hit: some messages before it. Else the end, as in a chat program.
            int start = (hit ?? at) is { } m ? Math.Max(0, index.GetMessagePosition(m, tools) - 12) : Math.Max(0, n - Page);
            return (index.GetConversation(id), n, start, index.GetMessages(id, tools, start, Page).Select(m => Load(m, m.Id == hit)).ToList());
        });
        // The user can select another chat during the read.
        if (mine != _opens) return;
        if (hit is not null && msgs.All(m => m.Row.Id != hit))
        {
            await OpenChatAsync(id, null);
            _ = SearchAsync(TimeSpan.Zero);
            return;
        }
        ShowChat(chat, count, from, msgs, hit, at);
        if (chat is not null) ChatOpened?.Invoke(id);
    }

    static Message Load(MessageRow m, bool whole) => new(m, m.Role is MessageRole.Tool or MessageRole.Notice ? null : BodyOf(m.Text, whole));

    static MessageBody BodyOf(string text, bool whole)
    {
        if (whole || text.Length <= ClipAt) return new(MessageParts.From(text), false);
        int line = text.LastIndexOf('\n', StartOfLong);
        return new(MessageParts.From(text[..(line > StartOfLong / 2 ? line : StartOfLong)]), true);
    }

    void ShowChat(ConversationRow? chat, int count, int from, List<Message> msgs, long? hit, long? at = null)
    {
        if (chat is null) _opensAtForget = ++_opens;
        _chat = chat;
        _count = count;
        _from = from;
        _hit = hit;
        _words = WordsOfSearch;
        _full.Clear();
        _msgs.Clear();
        _msgs.AddRange(msgs);
        _at = hit ?? at;
        int near = _at is null ? -1 : _msgs.FindIndex(m => m.Row.Id == _at);
        if (near < 0) _at = null;
        _near = near < 0 ? _msgs.Count : near;
        _top = _end = _near;
        _first = msgs.Count > 0;
        _shown.Clear();
        NoChat.IsVisible = chat is null;
        Head.IsVisible = View.IsVisible = chat is not null;
        ShowList(); // the selected line
        if (chat is null) return;
        ShowHead(chat);
        ShowEnds();
        ShowMessages();
    }

    void ShowHead(ConversationRow c)
    {
        static void Put(Label l, string? text, string? tip = null) { l.Text = text; l.IsVisible = text is not null; ToolTipProperties.SetText(l, tip!); }
        Agent.Agent = c.Agent;
        ToolTipProperties.SetText(Agent, AgentIds.DisplayName(c.Agent));
        Put(Title, c.Title ?? "Chat without a title", c.Title);
        Put(Started, Format.Date(c.StartedAt), $"First message {Format.Date(c.StartedAt)}\nLast message {Format.Date(c.LastActiveAt)}");
        Put(Model, c.Model);
        Put(Subagents, c.Subagents > 0 ? ItemText.Count(c.Subagents, "subagent") : null);
        Put(Tokens, c.Tokens.IsZero ? "Tokens not recorded" : Format.Short(c.Tokens.Total) + " tokens", c.Tokens.IsZero ? "The agent does not store token counts for this chat."
            : $"Tokens, with subagents\nOutput: {Format.Number(c.Tokens.Output)}\nNew input: {Format.Number(c.Tokens.Input)}\nWritten to cache: {Format.Number(c.Tokens.CacheWrite)}\nRead from cache: {Format.Number(c.Tokens.CacheRead)}");
        Put(Folder, c.Folder, "Working folder\n" + c.Folder);
        FilePart.IsVisible = c.SourcePath is not null;
        ToolTipProperties.SetText(FileButton, "Show the file of the agent\n" + c.SourcePath);
        NotePart.IsVisible = c.Note is not null;
        Note.Text = c.Note;
        _own = true;
        Tools.IsChecked = _tools;
        _own = false;
    }

    void ShowEnds()
    {
        int after = _count - _from - _msgs.Count;
        Earlier.IsVisible = _from > 0 && _top == 0;
        EarlierButton.Text = $"Show {Math.Min(Page, _from)} earlier messages";
        EarlierCount.Text = $"{_from} before this";
        Later.IsVisible = after > 0 && _end == _msgs.Count;
        LaterButton.Text = $"Show {Math.Min(Page, after)} later messages";
        LaterCount.Text = $"{after} after this";
        NoMessages.IsVisible = _count == 0;
    }

    void OnTools(object? sender, CheckedChangedEventArgs e)
    {
        if (_own) return;
        Ui.ShowTools = e.Value;
        if (_chat is not null) _ = OpenChatAsync(_chat.Id, _hit, MessageInMiddle());
    }

    /// <summary>Null at the end of the chat, so that it stays at its end.</summary>
    long? MessageInMiddle()
    {
        if (Viewer is not { } v || v.VerticalOffset >= v.ScrollableHeight - 1) return null;
        double y = v.VerticalOffset + v.ViewportHeight / 2;
        for (int i = _shown.Count - 1; i >= 0; i--)
            if (_shown[i] is MessageLine l && TopOf((W.UIElement)((View)Messages.Children[i]).Handler!.PlatformView!) <= y) return l.Id;
        return null;
    }

    void OnFile(object? sender, EventArgs e) { if (_chat?.SourcePath is { } path) _ = Ui.OpenPathAsync(path); }

    // ---------- controls of the messages ----------

    Line LineOf(Message m) => m.Body is null ? new ToolLine(m.Row.Id, m.Row.Text)
        : new MessageLine(m.Row.Id, new(m.Row.Role == MessageRole.User ? "You" : AgentIds.DisplayName(_chat!.Agent), m.Row.At is null ? "" : Format.Date(m.Row.At), m.Row.Text, m.Body, _words, m.Row.Role == MessageRole.User, m.Row.Id == _hit));

    /// <summary>The words or the hit changed.</summary>
    void SetWords(long? hit)
    {
        (_hit, _words) = (hit, WordsOfSearch);
        for (int i = 0; i < _shown.Count; i++) _shown[i].Take(LineOf(_msgs[_top + i]));
    }

    /// <summary>In a chat behind the list there is no place for the messages, so the view cannot go to the end.</summary>
    bool MoreToMake => _open && ChatPane.IsVisible && (_top > 0 || _end < _msgs.Count);

    void ShowMessages()
    {
        if (_first) MakeFirst();
        _ = FillAsync();
    }

    /// <summary>Makes the controls of the next messages, above and below those that have controls, for a short time.</summary>
    void MakePart()
    {
        var time = Stopwatch.StartNew();
        int top = _top, shown = _shown.Count;
        while (MoreToMake && time.ElapsedMilliseconds < PartMs)
        {
            bool below = _end < _msgs.Count && (_top == 0 || _end - _near <= _near - _top);
            int at = below ? _shown.Count : 0;
            _shown.Insert(at, LineOf(_msgs[below ? _end++ : --_top]));
            if (((View)Messages.Children[at]).Handler?.PlatformView is W.UIElement e) e.CanBeScrollAnchor = true;
        }
        ShowEnds();
        if (Viewer is not { } view) return;
        // Windows holds the text at the top edge in its place, so the view moves by the height of the new messages above it.
        var first = shown == 0 ? null : (W.UIElement)Messages.Children[top - _top].Handler!.PlatformView!;
        double to = view.VerticalOffset - (first is null ? 0 : TopOf(first));
        view.UpdateLayout();
        if (first is not null) to += TopOf(first);
        to = Math.Clamp(to, 0, view.ScrollableHeight);
        if (Math.Abs(view.VerticalOffset - to) >= 1) view.ChangeView(null, to, null, true); // sometimes it does not find the text to hold
        _settled = SettledAsync(view, to);
    }

    /// <summary>The messages that the user sees first, all in one step.</summary>
    void MakeFirst()
    {
        if (!MoreToMake || Viewer is not { } view) return;
        view.UpdateLayout();
        if (view.ViewportHeight <= 0) return; // the change of the size starts this again
        do MakePart(); while (MoreToMake && !IsFull(view));
        _first = false;
        double to = Math.Clamp(_at is null ? view.ScrollableHeight : MiddleOfHit() - view.ViewportHeight / 2, 0, view.ScrollableHeight);
        view.ChangeView(null, to, null, true);
        _settled = SettledAsync(view, to);
    }

    bool IsFull(WC.ScrollViewer v) => _at is null ? v.ExtentHeight >= v.ViewportHeight
        : MiddleOfHit() is var y && (y >= v.ViewportHeight / 2 || _top == 0) && (v.ExtentHeight - y >= v.ViewportHeight / 2 || _end == _msgs.Count);

    /// <summary>In the content of the view. For a long message it is the place of the first marked word.</summary>
    double MiddleOfHit()
    {
        var message = (MessageTextHandler)Messages.Children[_near - _top].Handler!;
        var view = message.PlatformView;
        double y = view.ActualHeight < Viewer!.ViewportHeight * 0.7 ? view.ActualHeight / 2 : message.FirstMark();
        return TopOf(view) + y;
    }

    double TopOf(W.UIElement message) => message.TransformToVisual((W.UIElement)Viewer!.Content).TransformPoint(new()).Y;

    /// <summary>Makes the other messages in parts. Between two parts the window answers.</summary>
    async Task FillAsync()
    {
        // The loop that runs takes the new messages too.
        if (_filling) return;
        _filling = true;
        try
        {
            while (!_first && MoreToMake && Viewer is not null)
            {
                var settled = _settled;
                await settled;
                if (settled == _settled) MakePart(); // else another chat is open now
            }
        }
        finally { _filling = false; }
    }

    /// <summary>Lets the window answer, and waits until the view is at its new place. When messages come above it before that, their height is lost and the text jumps.</summary>
    static async Task SettledAsync(WC.ScrollViewer view, double to)
    {
        var time = Stopwatch.StartNew();
        do
        {
            var next = new TaskCompletionSource();
            view.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, next.SetResult);
            await next.Task;
            if (Math.Abs(view.VerticalOffset - to) < 1) return;
            await Task.Delay(8);
        }
        while (time.ElapsedMilliseconds < 300); // the user moved the view too, or the window is not visible
    }

    void OnAllWanted(object? sender, EventArgs e) { if (((BindableObject)sender!).BindingContext is MessageLine l) _ = ShowAllAsync(l.Id); }

    async Task ShowAllAsync(long id)
    {
        if (!_full.Add(id) || _msgs.Find(m => m.Row.Id == id) is not { } old) return;
        var body = await Task.Run(() => BodyOf(old.Row.Text, true));
        int i = _msgs.IndexOf(old);
        if (i < 0) return; // another chat is open now
        _msgs[i] = old with { Body = body };
        if (i >= _top && i < _end) _shown[i - _top].Take(LineOf(_msgs[i]));
    }

    // ---------- more messages ----------

    /// <summary>Adds messages that came while the end of the chat is open. The visible text stays in its place.</summary>
    async Task FollowAsync()
    {
        if (_chat is null) return;
        long id = _chat.Id;
        int have = _from + _msgs.Count, open = _opens;
        bool tools = _tools, atEnd = have >= _count;
        var index = Engine.Index;
        var (chat, count, more) = await Task.Run(() =>
        {
            int n = index.CountMessages(id, tools);
            return (index.GetConversation(id), n, atEnd && n >= have ? index.GetMessages(id, tools, Math.Max(0, have - 1), Page + 1).ToList() : []);
        });
        if (open != _opens || have != _from + _msgs.Count || chat is null) return;
        _chat = chat;
        ShowHead(chat);
        _count = count;
        if (_msgs.Count > 0 && more.Count > 0)
        {
            // The row at the place of the last message: its text can have grown, or the chat was read again and it has another id.
            int i = _msgs.Count - 1;
            var (old, now) = (_msgs[i].Row, more[0]);
            more.RemoveAt(0);
            if (old.Id != now.Id || old.Text != now.Text)
            {
                _msgs[i] = Load(now, _full.Contains(now.Id) || now.Id == _hit);
                if (i >= _top && i < _end && !_shown[i - _top].Take(LineOf(_msgs[i]))) _shown[i - _top] = LineOf(_msgs[i]);
            }
        }
        _msgs.AddRange(more.Select(m => Load(m, false)));
        ShowEnds();
        _ = FillAsync();
    }

    void OnEarlier(object? sender, EventArgs e) => _ = ReadMoreAsync(Math.Max(0, _from - Page), Math.Min(Page, _from), true);
    void OnLater(object? sender, EventArgs e) => _ = ReadMoreAsync(_from + _msgs.Count, Page, false);

    async Task ReadMoreAsync(int start, int n, bool earlier)
    {
        // Two quick clicks would add the same messages two times.
        if (_paging) return;
        _paging = true;
        try
        {
            int open = _opens, have = _msgs.Count;
            long id = _chat!.Id;
            bool tools = _tools;
            var l = await Task.Run(() => Engine.Index.GetMessages(id, tools, start, n).Select(m => Load(m, false)).ToList());
            if (open != _opens || have != _msgs.Count) return;
            _msgs.InsertRange(earlier ? 0 : have, l);
            if (earlier) { _from = start; _top += l.Count; _end += l.Count; _near += l.Count; }
            ShowEnds();
            await FillAsync();
        }
        finally { _paging = false; }
    }
}
