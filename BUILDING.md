# Building MultiTerminal AI Workspace Edition

Use Windows with the .NET 10 SDK and Microsoft Edge WebView2 Runtime. Install Node.js for the local MCP adapter and install or sign in to the AI client you plan to use.

From the repository root:

```powershell
dotnet restore MultiTerminal.csproj
dotnet build MultiTerminal.csproj -c Release --no-restore
dotnet test MultiTerminal.Tests/MultiTerminal.Tests.csproj -c Release
npm ci --prefix mcp
node --test "mcp/test/*.test.mjs"
```

For a Windows x64 application folder:

```powershell
dotnet publish MultiTerminal.csproj -c Release -r win-x64 --self-contained false
```

Open the published executable or use the adjacent `Start-MultiTerminal-Codex.ps1` launcher. See [portable startup and recovery](docs/portable-startup.md) for local state and CLI discovery. The [starter profile pack](team-profiles/public/README.md) is optional. The [project intelligence adapter](docs/project-intelligence.md) uses locally configured providers.

## Optional integrations

Set `MULTITERMINAL_AI_TOOLS_ROOT` to your configured local companion tools directory before launching if you use project memory, learning, local Qwen, or the local evidence dashboard. The companion services are separate. Provider-backed features require their corresponding account and runtime.
