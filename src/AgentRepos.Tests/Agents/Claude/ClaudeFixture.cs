using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AgentRepos.Core.Agents;
using AgentRepos.Core.Agents.Claude;
using AgentRepos.Core.Model;
using AgentRepos.Core.Storage;

namespace AgentRepos.Tests.Agents.Claude;

/// <summary>A synthetic home folder of Claude, and a new index.</summary>
public sealed class ClaudeFixture : IDisposable
{
    public const string S1 = "11111111-1111-4111-8111-111111111111", S2 = "22222222-2222-4222-8222-222222222222", S3 = "33333333-3333-4333-8333-333333333333";
    public const string Repo = @"D:\Src\App", Slug = "D--Src-App";
    public static readonly DateTimeOffset T = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public TestFolder Dir { get; } = new();
    public IndexStore Store { get; }
    public ClaudeSource Source { get; }
    public IAgentIndex Index { get; }

    public ClaudeFixture()
    {
        Store = new IndexStore(Dir["index.db"]);
        Index = Store.ForAgent(AgentIds.Claude);
        Source = new ClaudeSource(new(Dir["home"], Dir["roaming"], Dir["local"]));
    }

    public void Dispose() { Store.Dispose(); Dir.Dispose(); }

    public Task Sync(SyncRequest? request = null) => Source.SyncAsync(Index, request ?? SyncRequest.Everything, null, TestContext.Current.CancellationToken);
    public Task SyncFile(string path) => Sync(new(false, [], [path]));

    // ---------- files ----------

    public string Main(string session, params string[] lines) => Dir.Write($"home/.claude/projects/{Slug}/{session}.jsonl", Join(lines));
    public string Agent(string session, string agent, params string[] lines) => Dir.Write($"home/.claude/projects/{Slug}/{session}/subagents/agent-{agent}.jsonl", Join(lines));
    public static void Append(string path, params string[] lines) => File.AppendAllText(path, Join(lines));
    static string Join(string[] lines) => string.Concat(lines.Select(l => l + "\n"));

    public string App(string file, object content) => Dir.Write("roaming/Claude/" + file, Text(content));
    public string AppSession(string id, object content) => App($"claude-code-sessions/a/o/local_{id}.json", content);
    public static string Text(object o) => JsonSerializer.Serialize(o, Json);
    public static long Ms(DateTimeOffset t) => t.ToUnixTimeMilliseconds();

    // ---------- lines ----------

    static int _id;
    static string Id() => $"{Interlocked.Increment(ref _id):x8}-0000-4000-8000-000000000000";
    static string At(int second) => T.AddSeconds(second).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    public static string Prompt(int second, string text, string cwd = Repo, string branch = "main", string session = S1) =>
        Text(new { parentUuid = (string?)null, isSidechain = false, type = "user", message = new { role = "user", content = text }, uuid = Id(), timestamp = At(second), origin = new { kind = "human" }, cwd, sessionId = session, gitBranch = branch });

    /// <summary>A user line with free fields, for texts that no person wrote.</summary>
    public static string User(int second, object content, string? origin = null, bool meta = false, bool summary = false, string cwd = Repo, string session = S1) =>
        Text(new { type = "user", message = new { role = "user", content }, uuid = Id(), timestamp = At(second), origin = origin is null ? null : new { kind = origin }, isMeta = meta, isCompactSummary = summary, cwd, sessionId = session });

    public static string Answer(int second, string text, string message = "msg_1", long output = 10, string model = "claude-test", string cwd = Repo, string session = S1, object? usage = null) =>
        Text(new { message = new { model, id = message, role = "assistant", content = new[] { new { type = "text", text } }, usage = usage ?? Usage(output) }, type = "assistant", uuid = Id(), timestamp = At(second), cwd, sessionId = session });

    public static object Usage(long output) => new { input_tokens = 3, cache_creation_input_tokens = 20, cache_read_input_tokens = 100, output_tokens = output, service_tier = "standard" };

    public static string Call(int second, string id, string tool, object input, string cwd = Repo, string message = "msg_c", bool isVirtual = false, string? ranBy = null, string session = S1) =>
        Text(new
        {
            message = new { model = isVirtual ? "<synthetic>" : "claude-test", id = message, content = new[] { new { type = "tool_use", id, name = tool, input } }, usage = Usage(isVirtual ? 0 : 5) },
            type = "assistant", uuid = Id(), timestamp = At(second), cwd, sessionId = session, isVirtual, ranByToolUseId = ranBy
        });

    public static string Result(int second, string id, object? output = null, bool error = false, object? details = null, bool isVirtual = false, string cwd = Repo, string session = S1) =>
        Text(new
        {
            type = "user", message = new { role = "user", content = new[] { new { type = "tool_result", tool_use_id = id, content = output ?? "ok", is_error = error } } },
            uuid = Id(), timestamp = At(second), toolUseResult = details, isVirtual, cwd, sessionId = session
        });

    public static string HostRow(int second, object block, string ranBy) => Text(new { type = "host-row", block, ranByToolUseId = ranBy, rowUuid = Id(), sessionId = S1, timestamp = At(second) });

    // ---------- questions to the index ----------

    public ConversationRow Conversation(string session) => Store.GetConversation(Store.FindConversation(AgentIds.Claude, session)!.Value)!;
    public IReadOnlyList<MessageRow> Messages(string session, bool tools = false) => Store.GetMessages(Conversation(session).Id, tools, 0, 10_000);
    public int Edits(string folderKey) => Store.GetEdits(folderKey, []).Sum(e => e.Count);
    public int Uses(string folderKey) => Store.GetSessions(folderKey, []).Sum(e => e.Count);
}
