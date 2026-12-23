using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentRepos.Core.Agents.Cursor;

internal enum ToolKind { Other, Shell, Edit, Read, Folder }

/// <summary>
/// The arguments of one tool call that this app uses. The names changed several times and differ between the database and
/// the transcripts. File contents, prompts and patches are not kept.
/// </summary>
internal struct ToolArgs
{
    public string? Command, Folder, Path, Main;
    /// <summary>Files named in a patch.</summary>
    public List<string>? PatchFiles;
    /// <summary>Reads the file names from "patch" too. Only for edit tools, because the text can be large.</summary>
    public bool WantPatch;

    enum Slot { None, Command, Folder, Path, Main, Patch, Paths }

    static Slot SlotOf(ref Utf8JsonReader r)
    {
        // The names are short. The length test avoids most comparisons.
        switch (r.ValueSpan.Length)
        {
            case 3: return r.ValueTextEquals("cwd"u8) ? Slot.Folder : r.ValueTextEquals("url"u8) ? Slot.Main : Slot.None;
            case 4: return r.ValueTextEquals("path"u8) ? Slot.Path : r.ValueTextEquals("name"u8) ? Slot.Main : Slot.None;
            case 5: return r.ValueTextEquals("query"u8) || r.ValueTextEquals("title"u8) ? Slot.Main : r.ValueTextEquals("patch"u8) ? Slot.Patch : r.ValueTextEquals("paths"u8) ? Slot.Paths : Slot.None;
            case 7: return r.ValueTextEquals("command"u8) ? Slot.Command : r.ValueTextEquals("pattern"u8) ? Slot.Main : Slot.None;
            case 8: return r.ValueTextEquals("filePath"u8) ? Slot.Path : r.ValueTextEquals("toolName"u8) ? Slot.Main : Slot.None;
            case 9: return r.ValueTextEquals("file_path"u8) ? Slot.Path : Slot.None;
            case 10: return r.ValueTextEquals("targetFile"u8) ? Slot.Path : r.ValueTextEquals("searchTerm"u8) ? Slot.Main : Slot.None;
            case 11: return r.ValueTextEquals("target_file"u8) ? Slot.Path : r.ValueTextEquals("globPattern"u8) || r.ValueTextEquals("search_term"u8) || r.ValueTextEquals("description"u8) || r.ValueTextEquals("currentStep"u8) ? Slot.Main : Slot.None;
            case 12: return r.ValueTextEquals("glob_pattern"u8) ? Slot.Main : r.ValueTextEquals("effectiveUri"u8) ? Slot.Path : Slot.None;
            case 15: return r.ValueTextEquals("targetDirectory"u8) ? Slot.Path : Slot.None;
            case 16: return r.ValueTextEquals("target_directory"u8) ? Slot.Path : r.ValueTextEquals("workingDirectory"u8) ? Slot.Folder : Slot.None;
            case 17: return r.ValueTextEquals("working_directory"u8) ? Slot.Folder : Slot.None;
            case 21: return r.ValueTextEquals("relativeWorkspacePath"u8) ? Slot.Path : Slot.None;
            default: return Slot.None;
        }
    }

    /// <summary>Reads one argument object. The first value of each kind stays, but an absolute path replaces a relative one.</summary>
    public void Read(ReadOnlySpan<byte> json)
    {
        try
        {
            var r = new Utf8JsonReader(json);
            if (!r.Read() || r.TokenType != JsonTokenType.StartObject) return;
            while (CursorJson.NextProperty(ref r))
            {
                var slot = SlotOf(ref r);
                if (slot == Slot.None || slot == Slot.Patch && !WantPatch) { r.Skip(); continue; }
                r.Read();
                if (slot == Slot.Paths && r.TokenType == JsonTokenType.StartArray)
                {
                    while (r.Read() && r.TokenType != JsonTokenType.EndArray) { if (Path is null) Path = NullIfEmpty(CursorJson.Text(ref r)); r.Skip(); }
                    continue;
                }
                if (r.TokenType != JsonTokenType.String) { r.Skip(); continue; }
                var s = NullIfEmpty(CursorJson.Text(ref r));
                if (s is null) continue;
                switch (slot)
                {
                    case Slot.Command: Command ??= s; break;
                    case Slot.Folder: Folder ??= s; break;
                    case Slot.Path: if (Path is null || PathNorm.Key(Path).Length == 0 && PathNorm.Key(s).Length > 0) Path = s; break;
                    case Slot.Main: Main ??= s.Length > 400 ? s[..400] : s; break;
                    case Slot.Patch: foreach (Match m in CursorTool.PatchFile().Matches(s)) (PatchFiles ??= []).Add(m.Groups["p"].Value.Trim()); break;
                }
            }
        }
        catch (Exception e) when (CursorJson.IsDamage(e)) { } // a call that was cut while it was written
    }

    static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;
}

internal static partial class CursorTool
{
    [GeneratedRegex(@"^\*\*\* (?:Add|Update|Delete) File: (?<p>[^\r\n]+)", RegexOptions.Multiline)] internal static partial Regex PatchFile();
    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();
    [GeneratedRegex(@"(?<=://)[^/\s:@]+:[^/\s@]+(?=@)|(?<=\b(?:Bearer|Basic)\s+)[\w.~+/=-]{8,}|(?<=\b\w*(?:token|password|passwd|pwd|secret|api[_-]?key)[""']?\s*[=:]\s*[""']?)[^\s""';&]{4,}", RegexOptions.IgnoreCase)]
    private static partial Regex Secret();
    [GeneratedRegex(@"https://github\.com/(?<r>[\w.-]+/[\w.-]+)/pull/(?<n>\d{1,9})")] internal static partial Regex PullRequestUrl();

    /// <summary>One name for all versions of a tool, the same as in Cursor's transcripts.</summary>
    public static (string Name, ToolKind Kind) Describe(string? name) => name switch
    {
        null or "" => ("Tool", ToolKind.Other),
        "run_terminal_command_v2" or "run_terminal_command" or "run_terminal_cmd" or "Shell" => ("Shell", ToolKind.Shell),
        "edit_file_v2" or "edit_file" or "search_replace" or "apply_patch" or "multi_edit" or "MultiEdit" or "StrReplace" or "ApplyPatch" or "EditFile" => ("Edit", ToolKind.Edit),
        "edit_notebook" or "EditNotebook" => ("Edit", ToolKind.Edit),
        "write" or "Write" => ("Write", ToolKind.Edit),
        "delete_file" or "Delete" => ("Delete", ToolKind.Edit),
        "read_file_v2" or "read_file" or "Read" => ("Read", ToolKind.Read),
        "ripgrep_raw_search" or "ripgrep" or "grep" or "grep_search" or "Grep" => ("Grep", ToolKind.Folder),
        "glob_file_search" or "file_search" or "Glob" => ("Glob", ToolKind.Folder),
        "list_dir_v2" or "list_dir" or "LS" => ("List", ToolKind.Folder),
        "codebase_search" or "semantic_search_full" or "SemanticSearch" => ("Search", ToolKind.Other),
        "web_search" => ("WebSearch", ToolKind.Other),
        "web_fetch" => ("WebFetch", ToolKind.Other),
        "todo_write" => ("TodoWrite", ToolKind.Other),
        "task_v2" or "task" => ("Task", ToolKind.Other),
        "read_lints" => ("ReadLints", ToolKind.Other),
        _ => (name, ToolKind.Other)
    };

    /// <summary>"Shell: git status". One line, and without passwords in urls and options.</summary>
    public static string Line(string name, ToolKind kind, in ToolArgs a)
    {
        var arg = kind switch
        {
            ToolKind.Shell => a.Command ?? a.Main,
            ToolKind.Edit => a.Path ?? a.PatchFiles?.FirstOrDefault(),
            ToolKind.Read => a.Path ?? a.Main,
            _ => a.Main ?? a.Path
        };
        if (string.IsNullOrWhiteSpace(arg)) return name;
        if (arg.Length > 1000) arg = arg[..1000];
        arg = Spaces().Replace(arg, " ").Trim();
        if (kind is ToolKind.Shell or ToolKind.Other) arg = Secret().Replace(arg, "***");
        var line = name + ": " + arg;
        return line.Length <= 200 ? line : line[..199] + "…";
    }
}
