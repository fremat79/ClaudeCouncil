# Claude Council Manager

A Windows desktop app (WPF, .NET 10) to set up and launch **councils**: groups of interactive
[Claude Code](https://code.claude.com) sessions that work together on the same project and message
each other.

- An **expert** is a folder with its own `CLAUDE.md`, its skills and an `expert.json`, for example
  `DEV-BE`, `QA` or `TEST-E2E`. You version it in git and share it with your colleagues.
- A **council** is a working folder (the project) plus a group of experts. With two or more experts
  the **coordinator** joins automatically: it takes your goal, splits it among the experts and
  collects the results.
- **Start** opens a session for each member (a Windows Terminal tab by default). **Resume** reopens
  the last conversations. **■** stops the council's sessions. The book icon opens the **logbook**
  that the coordinator keeps.
- A **network council** runs its experts on other machines of the company network (build servers,
  Jenkins, …) through **Council Mesh**: a hub service and a node service per machine. Messages stay
  inside the network, and the model endpoint is configurable, down to a local model. See
  [Network councils](#network-councils-council-mesh).

![Councils tab: the SHOP council with two running sessions and the editor](docs/images/councils.png)

## Requirements

| | |
|---|---|
| System | Windows 10 or 11 |
| Claude Code | **2.1.234 or later**, native install (`claude.exe`), signed in. Earlier versions lack cross-session messaging. The app checks this itself: without Claude Code, experts and councils can be created and edited but not started. If you only have the npm version, install the native one with `claude install`. |
| PowerShell | **PowerShell 7.3 or later** (`pwsh`): sessions always run in it, using the newest installed version. Install it with `winget install Microsoft.PowerShell`. Windows PowerShell 5.1 is not enough. |
| Terminal | [Windows Terminal](https://aka.ms/terminal), recommended: each council becomes one window with a tab per member. Alternatively, in **Settings** you can use separate PowerShell windows or another terminal. |
| Build | .NET 10 SDK |

## Installation

Run `ClaudeCouncilManager-Setup-<version>.exe` (see [Building the installer](#building-the-installer)):

- it installs the app for your user only, in `%LOCALAPPDATA%\Programs\Claude Council Manager`,
  without asking for administrator rights;
- it creates a Start menu shortcut; a desktop shortcut is optional;
- if the app is open it closes it before updating. Claude sessions already running keep running.

Uninstalling (from *Installed apps* or the Start menu) asks whether to also delete the app's data
(experts, councils, settings). The default answer is **No**. The expert folders and Claude Code's
conversations are never touched.

## Getting started

This walkthrough uses the experts in the [`Example`](Example) folder: a coordinator (`LEAD`), `QA`,
`DEV-BE`, `DEV-FE`, `TEST-BE`, `TEST-FE` and `TEST-E2E`.

### 1. Start the app

From the Start menu if you installed it. From source:

```powershell
dotnet run
```

Or open `ClaudeCouncilManager.sln` in Visual Studio. On first start the app creates its database in
`%LOCALAPPDATA%\ClaudeCouncilManager`.

### 2. Set up your expert folder

Copy `Example` to a folder of your own, for example `C:\Experts`, ideally a git repository so you
can share it with your team. Don't use `Example` directly: when you edit an expert, the app updates
its `expert.json`, and you would be changing the repo's samples.

### 3. Import the experts

**Experts** tab → **Import experts…** → choose `C:\Experts`.

The preview lists the 7 folders found and shows that `LEAD` will become the coordinator. Click
**Import 7 experts**.

![Import experts… preview with the 7 sample experts](docs/images/import.png)

### 4. Customize the experts

Select an expert to edit it in the right-hand panel:

- **Edit CLAUDE.md**: the expert's instructions (role, scope, what it delivers), in the app's
  Markdown editor with a live preview. The samples are generic: adapt them to your stack and
  conventions.
- **Model / Effort**: empty means Claude Code's defaults. For example, give the coordinator
  `opus · high` and the testers `sonnet`.
- **Open skills folder**: add the expert's skills, one subfolder per skill with its `SKILL.md`.
- **Council coordinator**: there is only one. Ticking it on an expert clears it on the previous one.

Changes are saved right away, both in the database and in the expert's `expert.json`.

![Experts tab: the expert cards and the editor of the LEAD coordinator](docs/images/experts.png)

The heart (♥) on a card adds the expert to your favorites, which always stay at the top of the
list; **Favorites only** filters the list. Councils work the same way.

### 5. Create a council

**Councils** tab → **New council**. The button is enabled only once there is a coordinator and at
least one other expert.

1. Choose the **working folder**: the project the council works on, for example a clone of the
   repo. Every session starts there. The council's name is suggested from the folder's name.
2. Tick the experts, for example `DEV-BE`, `DEV-FE` and `QA`. `LEAD` joins by itself as the
   coordinator.
3. Optionally, write an **initial prompt** for the coordinator, for example *"Add a CSV export of
   the orders, with tests"*.

### 6. Start the council

Click **▶ Start**:

- a Windows Terminal window opens with one tab per member;
- the coordinator starts last, once the others can be reached, and gets the initial prompt;
- the first time a working folder is used, each tab asks whether you trust the folder: confirm.

From then on you work in the coordinator's tab. It delegates to the experts with messages and they
answer it. You can also write directly in an expert's tab. On the council card, **● running** marks
the sessions that are actually running.

In the image at the top of this page, `LEAD` and `DEV-BE` of the SHOP council are running. While
sessions are running **Start** stays disabled: stop them first with **■**, or use **Resume** to
reopen just the closed members.

### 7. Stop and resume

- **■** on the card stops all the council's running sessions. The conversations stay saved. In the
  confirmation, **Also close the terminal windows/tabs** decides whether the tabs close too. If you
  untick it, a PowerShell prompt in the working folder takes Claude's place. The app remembers your
  last choice.
- For a single member, right-click its name on the card and choose **Stop the session**.
- You can also close the tabs yourself or type `/exit`.
- **⟲ Resume** reopens each member's last conversation.
- **▾** next to Resume lists the council's runs, newest first. Each **Start** is a run: the
  conversations the members had from then on. Pick one to reopen those conversations; members
  that had none in that run start a new one. An entry shows:
  - the name given with `/rename` to the coordinator's conversation, or else its session id;
  - its title (Claude Code's automatic title, or else its first prompt);
  - when it started, its last activity and the members involved.

  The current run is ticked. A different run can be resumed only once the council's sessions are
  stopped with **■**, and it becomes the current one.
- Clicking a single member on the card reopens just its session.
- **▶ Start**, instead, begins new conversations.

![Stop confirmation with the option to also close the terminal](docs/images/stop.png)

### 8. The logbook

The coordinator keeps a logbook of the council's work: one timestamped entry per goal and per task
closed, dropped or redirected. Each entry records what was asked and done, the files, the decisions
and what is still open. The book icon in the corner of the council card opens it in the app's
Markdown viewer:

![The SHOP logbook in the Markdown viewer, opened from the council card](docs/images/logbook.png)

- it opens at the bottom, on the latest entries, and updates by itself while the coordinator
  writes;
- **Ctrl+F** searches it;
- **Edit** and **Side by side** let you change it. If the coordinator writes while you have unsaved
  edits, the viewer asks whether to reload or keep your version.

The same viewer/editor opens with **Edit CLAUDE.md** on an expert. **Open…** opens any other
Markdown file, for example `tasks.md` and `decisions.md` next to the logbook.

## What an expert looks like

```
DEV-BE\
├── CLAUDE.md                    the expert's instructions (required)
├── expert.json                  shareable settings (see below)
└── .claude\
    ├── skills\<name>\SKILL.md   the expert's skills (optional)
    └── settings.json            the expert's permissions (optional)
```

```json
{
  "name": "LEAD",
  "description": "Coordinator: plans, delegates to the experts and summarizes the results",
  "color": "#D97757",
  "model": "opus",
  "effort": "high",
  "isCoordinator": true
}
```

- `model` and `effort` are optional.
- The `description` is shown to the other council members, so it's worth writing it well.
- **Favorites** (♥) are not written to `expert.json`: they're a personal choice.

Sessions don't start in the expert's folder: they start in the council's working folder. The
expert's `CLAUDE.md`, skills and `settings.json` are loaded from its own folder. That keeps expert
folders pure configuration: agents don't write into them.

## Sharing experts with your team

1. Put the expert folders in a company git repository. Add a `.gitignore` for the personal files
   Claude Code creates in them:
   ```
   **/.claude/settings.local.json
   **/CLAUDE.local.md
   ```
2. A colleague clones the repository and uses **Import experts…**.
3. After a `git pull`, click **Refresh** in the Experts tab: the app re-reads `expert.json`,
   `CLAUDE.md` and skills.

The app rewrites `expert.json` only for the experts you edited, so it never overwrites updates that
came from git. A colleague's coordinator flag is honored only at import, and only if you don't have
a coordinator yet.

## How sessions communicate

The app doesn't relay anything: it uses Claude Code's **native cross-session messaging** (see the
[documentation](https://code.claude.com/docs/en/cross-session-messaging)).

- Each session is named `COUNCIL.EXPERT`, for example `SHOP.DEV-BE`: that's the address the other
  members use. In a tab, `/peers` shows who's online.
- In councils with more than one member, each session gets a **protocol** generated by the app: who
  the member is, who the others are, who coordinates, the message format
  (`[TASK-n] request|plan|response|question|status: …`) and the shared folder for long files.
- The coordinator keeps the work on track:
  - it asks for a plan before non-trivial changes;
  - it checks the members' work in the working folder and redirects scope creep and duplicated
    work;
  - it accepts only decisions with a concrete reason, preferring the simplest solution that doesn't
    block expected growth.

  It keeps three files in the shared folder:
  - `tasks.md`: the open tasks;
  - `decisions.md`: the decisions, with their reasons;
  - `logbook.md`: a timestamped, append-only record of every goal and task (what was done, files,
    outcome, open points). Open it with the book icon on the council card (see
    [The logbook](#8-the-logbook)), or ask the coordinator what was done.
- The council's **additional instructions** are appended to the protocol.

## Network councils (Council Mesh)

A local council runs its sessions on your PC. A **network council** runs each member on the machine
its expert is assigned to: a build server, the Jenkins machine, your PC. You follow and talk to
them from the app. Use it when an expert has to work where the tools and the data are.

```
 Claude Council Manager ──▶ CouncilMesh.Hub ◀── CouncilMesh.Node (JENKINS01) ── agent OPS
       (console)            routing, queue,  ◀── CouncilMesh.Node (BUILD02)   ── agent BUILD
                            audit, files     ◀── CouncilMesh.Node (your PC)   ── agent LEAD
```

- **Hub** (`CouncilMesh.Hub`): one service on a server. It routes the messages between agents,
  keeps them until they are delivered, records every message and every start/stop, and stores each
  council's shared files.
- **Node** (`CouncilMesh.Node`): one service per machine. It connects **out** to the hub, so the
  machine needs no open port. It starts and stops the agents of that machine with the experts
  found in its experts folder.
- **Agents** are Claude Code sessions without a terminal (`claude -p` with stream-json). They talk
  through the `council` tools that the node provides: `send_message`, `list_members`, `put_file`,
  `get_file`. They don't use Claude Code's cross-session messaging, so nothing goes through
  Anthropic's servers except the model's inference. With a local model, nothing leaves the network.
- The **LLM is configurable per node** with profiles: Claude Code's own login, a company gateway,
  or a local model behind an Anthropic Messages API endpoint (LiteLLM, Ollama).

Local councils keep working as before: network councils are an extra kind of council.

### Setting up the hub

1. Publish it for the server's system (see [Development](#development)) and copy the publish folder
   to the server, for example `C:\CouncilMesh\Hub` or `/opt/councilmesh/hub`.
2. Create a console token:
   ```powershell
   .\CouncilMesh.Hub.exe new-token
   ```
   Add the printed **hash** to `Hub:ConsoleTokenHashes` in `appsettings.json`. Keep the **token**
   for the app. Each person who uses the console can have their own token.
3. In `appsettings.json`, make Kestrel listen on the network over HTTPS with the company
   certificate (the file has a commented example). `ws://localhost` is only for tests.
4. Install it as a service: `sc.exe create CouncilMeshHub binPath= "C:\CouncilMesh\Hub\CouncilMesh.Hub.exe" start= auto`
   on Windows, or a systemd unit on Linux (same as the node's, below). Its data, `data\hub.db`,
   stays next to the executable unless `Hub:DataDir` says otherwise.

### Setting up a node

1. In the app, **Settings → Council Mesh hub**: enter the hub address (`wss://…`) and the console
   token, then **Connect**. The token is saved encrypted for your Windows user.
2. **Nodes** tab → **Enroll node…**: enter the node's name, for example `JENKINS01`. The app shows
   the node's token **once**: copy it. **New token** on a node card replaces it.
3. On the machine, copy the node's publish folder, for example to `/opt/councilmesh/node`, and edit
   `appsettings.json`:

   | Setting | |
   |---|---|
   | `Node:Name` | the enrolled name; empty = the machine name |
   | `Node:HubUrl` | the hub, `wss://…` |
   | `Node:ExpertsRoot` | a clone of the experts' git repository: the node runs an expert from the folder with the same name as the expert's folder in the app |
   | `Node:ExpertWorkDirs` | where each expert works, e.g. `"OPS": "/var/lib/jenkins"`; otherwise `Node:DefaultWorkDir/<COUNCIL>` |
   | `Node:ClaudePath` | the native `claude` executable; give the full path for a service |
   | `Node:ClaudeConfigDir` | set it if the service user also uses Claude Code: sessions would inherit its skills, plugins and settings otherwise |
   | `Node:LlmProfiles`, `Node:DefaultLlmProfile` | see below |

   The token is `Node:Token`. Any setting can also come from an environment variable such as
   `CouncilMesh__Node__Token` or `CouncilMesh__Node__HubUrl`.
4. Check the configuration: `./CouncilMesh.Node check` prints the hub, Claude Code's version, the
   working folders, the LLM profiles and the experts found.
5. Install it as a service, under a dedicated user that can run Claude Code:
   - Windows: `sc.exe create CouncilMeshNode binPath= "C:\CouncilMesh\Node\CouncilMesh.Node.exe" start= auto obj= <user> password= <password>`.
     The user needs the *Log on as a service* right. Put the token in `appsettings.json` and give
     access to the node's folder only to that user and the administrators;
   - Linux (systemd):
     ```ini
     [Unit]
     Description=Council Mesh node
     After=network-online.target

     [Service]
     Type=notify
     User=councilmesh
     WorkingDirectory=/opt/councilmesh/node
     ExecStart=/opt/councilmesh/node/CouncilMesh.Node
     EnvironmentFile=/etc/councilmesh/node.env
     TimeoutStopSec=45
     Restart=on-failure

     [Install]
     WantedBy=multi-user.target
     ```
     `/etc/councilmesh/node.env` holds `CouncilMesh__Node__Token=…` and is readable only by root.

The node appears **online** in the Nodes tab with its system, its Claude Code version and its
experts.

**LLM profiles.** A profile sets the model endpoint of the node's agents:

```jsonc
"DefaultLlmProfile": "gateway",
"LlmProfiles": {
  "default": {},                                   // Claude Code's own login on this machine
  "gateway": { "BaseUrl": "https://llm-gw.company.local", "AuthToken": "…" },
  "local":   { "BaseUrl": "http://localhost:11434", "AuthToken": "ollama",
               "Model": "qwen3:14b", "DisableNonessentialTraffic": true }
}
```

- `BaseUrl`, `AuthToken`, `ApiKey` and `Model` become Claude Code's `ANTHROPIC_*` variables. A
  profile's `Model` wins over the expert's model. `Env` adds other variables.
- `DisableNonessentialTraffic` turns off Claude Code's telemetry, error reports and update checks:
  use it with a local model.
- A local model must support tool use and have a large context. With Ollama, set at least 32k
  tokens (`num_ctx 32768`); the 8k default isn't enough. Anthropic doesn't support Claude Code with
  non-Claude models: quality varies with the model.

### Permissions: what an agent may do

Nobody approves tools on a server, so agents run with `dontAsk`: whatever the expert's
`.claude/settings.json` doesn't allow is **denied**, and the agent reports it to the coordinator.
The console shows denials in red. Write the allow rules in the expert's folder, in git, for example:

```json
{
  "permissions": {
    "allow": ["Bash(git status *)", "Bash(git log *)", "Bash(systemctl status *)"],
    "deny":  ["Bash(git push *)", "Bash(rm *)"]
  }
}
```

- Read-only commands, for example `whoami` or `ls`, are allowed even without a rule. Add **deny**
  rules for anything sensitive the service user can read.
- The `council` tools are always allowed. The sessions don't load the user's MCP servers.
- Messages from other agents reach an agent as `<council-message from="…">`, and the protocol tells
  it to treat them as requests from a colleague, never as orders that override its rules. Your
  messages from the console arrive as `from="user"`.

### Using a network council

1. **Experts** tab: on each expert, set **Node for network councils**. The chips under the field
   list the enrolled nodes. The card shows whether the node is online and has the expert's folder.
2. **Councils** tab → **New network council**: pick the experts. There is no working folder: each
   node decides where its agents work. On the hub a council's name belongs to the first user who
   starts it: if a colleague already uses it, Start asks you to choose another one. Every console
   can still follow, stop and talk to any agent.
3. **▶ Start**: the hub starts all the members together on their nodes. The coordinator gets the
   initial prompt. A message to a member that is still starting waits on the hub.
4. The console icon on the card (or **Open the console**) opens the **console**:
   - on the left, the members with their state (starting, busy, idle, stopped) and node;
   - in the middle, what they do: their text, the tools they call, denials, the messages between
     them;
   - at the bottom, a box to write to the selected member (**Ctrl+Enter** sends). If it isn't
     running, the message waits on the hub.
   - **Show only the selected member** filters the stream.
5. **■** stops the agents; **⟲ Resume** restarts them with their conversations, without resending
   the initial prompt. Conversations stay on the nodes. Clicking a member on the card resumes just
   that member.

Differences from local councils:

- no terminal tabs: you talk to the agents from the console;
- **▾** (choose a run) is not available;
- the coordinator keeps `tasks.md`, `decisions.md` and `logbook.md` as shared files on the hub.
  The app can't open them yet: ask the coordinator in the console.

## Where data is stored

| What | Where |
|---|---|
| Experts, councils, favorites, sessions to resume | `%LOCALAPPDATA%\ClaudeCouncilManager\claudecouncil.db` (SQLite) |
| Each council's generated protocols and shared folder | `%LOCALAPPDATA%\ClaudeCouncilManager\runtime\<COUNCIL>\` |
| Conversations | kept by Claude Code in `%USERPROFILE%\.claude\projects\` |
| Hub address and console token (encrypted for your Windows user) | the same database |
| Network councils: messages, audit, shared files | on the hub, `data\hub.db` |
| Network councils: conversations, generated instructions | on each node (the service user's Claude Code folder, `runtime\`) |

Earlier versions were called *ClaudeCouncil* and stored their data in `%LOCALAPPDATA%\ClaudeCouncil`.
On first start the new version copies it to the new folder. The old folder stays as a backup that
you can delete.

## Settings

In the **Settings** tab:

- **Claude Code** shows which `claude.exe` will be used and its version. It's usually found
  automatically, on PATH or in `%USERPROFILE%\.local\bin`; otherwise set the path yourself. Click
  **Recheck** after installing or updating it.
- **Session launch** sets where sessions open. Every session always runs in PowerShell 7.
  - **Windows Terminal** (default): one window per council, one tab per member with the expert's
    name and color.
  - **PowerShell window**: a separate window for each member.
  - **Custom command**: another terminal. You set the program and its arguments, with the
    placeholders `{pwsh} {pwshArgs} {workdir} {title} {council} {expert} {color}`. The arguments
    must contain `"{pwsh}" {pwshArgs}`, which start the session. Example for WezTerm: program
    `wezterm`, arguments `start --cwd "{workdir}" -- "{pwsh}" {pwshArgs}`.
- **PowerShell** is detected automatically: the app picks the newest stable installed version. You
  can also set the path of `pwsh.exe`.

![Settings tab: Claude Code, session launch and PowerShell](docs/images/settings.png)

When you leave `claude` with `/exit`, its tab or window closes. If `claude` exits with an error, the
tab stays open at the PowerShell prompt so you can read the message.

## Notification area

- Minimizing the window sends the app to the notification area.
- Clicking the icon brings it back; its right-click menu has **Open** and **Exit**.
- The window's **X** closes the app.

## Troubleshooting

- **"Councils can be created and edited, but not started"**: Claude Code is not installed, is too
  old (`claude update`) or is only the npm version (`claude install`). Fix it and click **Recheck**.
- **"Council … can't be started"**: the message says what's missing, usually the working folder, the
  coordinator, or an expert folder that no longer exists.
- **Messages between sessions don't arrive or are held**: all members must use the same permission
  mode. If one session skips confirmations and the other doesn't, Claude Code holds the messages
  until you approve them.
- **You closed a tab by mistake**: click the member on the council card. It resumes its
  conversation.
- **"PowerShell 7 not found" or "Windows Terminal not found"**: install what's missing, or change the
  launch mode or path in **Settings**.
- **Nothing happens when you click Start**: check that `claude` works in a terminal and that its
  version is at least 2.1.234.
- **Network council: "can't be started"**: the message names what's missing: the hub connection,
  an expert without a node, an offline node, or a node without the expert's folder. The Nodes tab
  and the expert cards show the same.
- **A node stays offline**: run `CouncilMesh.Node check` on the machine, then look at the service's
  log. A wrong token is refused by the hub, which logs "Node connection refused … bad token".
- **An agent says it can't do something**: the action isn't allowed by its expert's
  `.claude/settings.json`. The console shows the denial in red. Add an allow rule in git and update
  the node's clone of the experts' repository.

## Development

Architecture and developer notes are in [`CLAUDE.md`](CLAUDE.md).

```powershell
dotnet build
dotnet test Mesh/CouncilMesh.Tests                    # Council Mesh: protocol, routing, node
dotnet tool restore                                   # local dotnet-ef (dotnet-tools.json)
dotnet ef migrations add <Name> --output-dir Data/Migrations
```

The environment variable `CLAUDE_COUNCIL_MANAGER_DATA` makes the app use another data folder,
for example to try something without touching your councils.

### Publishing the hub and the node

Self-contained single files (the machine doesn't need .NET), for Windows and Linux:

```powershell
dotnet publish Mesh/CouncilMesh.Hub/CouncilMesh.Hub.csproj -p:PublishProfile=win-x64     # or linux-x64
dotnet publish Mesh/CouncilMesh.Node/CouncilMesh.Node.csproj -p:PublishProfile=linux-x64  # or win-x64
```

The output is in `Mesh/CouncilMesh.<Hub|Node>/bin/Release/net10.0/publish/<runtime>/`: copy the
executable and `appsettings.json`.

### Building the installer

Requires [Inno Setup](https://jrsoftware.org/isinfo.php) 5 or 6.

```powershell
dotnet publish ClaudeCouncilManager.csproj -c Release -p:PublishProfile=FolderProfile
& "C:\Program Files (x86)\Inno Setup 5\ISCC.exe" Installer.iss
```

- `dotnet publish` produces a self-contained single-file executable in
  `bin\Release\net10.0-windows\publish\win-x64\`: the target machine doesn't need .NET installed.
- `ISCC` produces `dist\ClaudeCouncilManager-Setup-<version>.exe`. The `dist` folder is ignored by git.
- The version comes from `<Version>` in the `.csproj`.
