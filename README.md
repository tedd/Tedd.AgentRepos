# AgentRepos

AgentRepos is a Windows app that shows what AI agents left in your git repositories.
It answers these questions:

- Which branches and worktrees exist, and when were they made?
- Which agent made them: Claude, Codex, Antigravity or Cursor?
- Is there work that is not committed, not pushed or not merged into your own branch?

The app only reads. It never changes a repository or a file of an agent, and it sends nothing to a server.

![Overview](docs/overview.png)

## Functions

| Page | What it shows |
|---|---|
| **Overview** | All repositories with the number of branches, worktrees, changed files, open and not pushed branches. All agents with chats, tokens, the remaining quota and the time of the reset, if the agent stores them on this computer. |
| **Repository** | A tree of branches and worktrees. Each one has the icon of the agent and the date, and shows work that is not committed, not merged or not pushed. Put the mouse on it for more information, or click it for a window with commits, files, chats and commands to copy. |
| **To-do** | Everything that is not in your local branches: branches, uncommitted files, stashes, commits without a branch and commits that a reset or a rebase removed. "At risk" is work that exists only on this computer and that nobody uses now. You can snooze an item or mark it as done. It comes back when it changes. |
| **Chats** | The chats of all agents, for one repository or for all, with a full-text search. |
| **Activity** | New and changed branches and worktrees, in the order of time. |
| **Settings** | Add and remove repositories, monitor them or not, set your local branches (default: `main`), select the agents and the pop-ups. |

A pop-up tells you when a branch or worktree is new or changed. Changes of one repository come together in one pop-up.

![Branches and worktrees of a repository](docs/repository.png)

![To-do list](docs/todo.png)

![Chats of all agents](docs/chats.png)

## Build and start

You need Windows 10 (version 2004) or later, the .NET SDK 11.0.101 or later, the MAUI workload and git. The app also needs the Windows App Runtime. When it is missing, Windows asks at the first start if you want to install it.

```powershell
dotnet workload install maui-windows
```

```powershell
dotnet run --project src/AgentRepos.App -c Release
```

To look at the app with invented data, without your own repositories:

```powershell
$env:AGENTREPOS_DEMO = '1'; dotnet run --project src/AgentRepos.App -c Release
```

Run the tests:

```powershell
dotnet run --project src/AgentRepos.Tests
```

## First steps

1. Open **Settings** and select **Find in a folder**. Select the folder that contains your repositories.
2. Set your **local branches** if you do not use `main`. A branch counts as merged when its work is in one of them. Without a setting the app uses `main`, then the default branch of the server, then `master`. When it finds none of them, it guesses, and shows a note until you select yours.
3. Open **To-do**.

The first start reads all chats. This takes some minutes when there are thousands of them. The app can be used during this time. Later starts read only what is new.

## How it works

- **Changes on the disk:** the app reads the change journal (USN) of NTFS and ReFS drives. It needs no administrator rights and no open handles in your folders. Other drives use a normal file watcher. After a change the app reads only the part that changed: the branches, or the status of one worktree.
- **Agent data:** the app reads the files and databases that the agents write on this computer. It needs no hooks in the agents.
- **Who made it:** the app compares the git commands, edits, commits and folders in the chats with the history of the branch. The text tells how safe the answer is: "Created by", "Probably" or "Possibly". Without a record it says "No agent record found".
- **Merged:** a branch is merged when all of its commits are in a local branch, or when a squash or rebase brought the same changes there. When only the reflog has the commits of a branch, the to-do list tells you.
- **Pushed:** the app uses the remote branches as your last `git fetch` or `git push` left them. It never contacts the server, so a branch that was deleted there is "pushed" until your next fetch.
- **Not known:** when the app cannot read a repository or a folder, it says so. It does not call it clean or merged. A folder of an agent that git does not list any more is also in the list.
- **Repositories of another Windows account:** git refuses to read them, and so does the app. The page of the repository shows the git command that trusts the folder. The app does not run it.

### What each agent stores

| | Claude | Codex | Antigravity | Cursor |
|---|---|---|---|---|
| Chats | yes | yes | yes, some only as short text | yes |
| Tokens | yes | yes | yes | only for a few chats |
| Remaining quota | from the desktop app | yes | only when the limit is reached | no |

The app shows "not recorded" or "not available" when an agent does not store a value.

## Data and privacy

- The app stores its settings and its search index in `%LOCALAPPDATA%\AgentRepos`. The index contains the text of your chats. Delete the folder to remove everything.
- `settings.json.bak` in that folder is the version before the last change. When `settings.json` is damaged, the app uses this copy, keeps the damaged file as `settings.json.damaged-<time>` and tells you.
- The app does not open files with passwords or keys of the agents. Before it stores a text, it hides what looks like a key, a password or an e-mail address. This works with patterns, so it cannot find all of them.

| Environment variable | Effect |
|---|---|
| `AGENTREPOS_DATA` | Another folder for settings and index |
| `AGENTREPOS_DEMO=1` | Invented data |
| `AGENTREPOS_NO_TOAST=1` | No Windows pop-ups. The messages in the window stay. |

The app ends when you close its window. To keep it in the notification area, select "Keep watching in the notification area when the window is closed" in the settings.

The program has two options for a running app: `--hide` moves it to the notification area, and `--exit` closes it. With `--tray` the app starts in the notification area.

## Projects

| Folder | Content |
|---|---|
| `src/AgentRepos.Core` | Git reader, change monitor, agent readers, index, attribution, to-do list. No user interface. |
| `src/AgentRepos.App` | The app: .NET MAUI with native controls (XAML) |
| `src/AgentRepos.Tests` | Tests with invented repositories and chats |
| `tools/ui` | Scripts that start the app on a hidden desktop, click in it and take pictures |

## License

See [LICENSE](LICENSE).
