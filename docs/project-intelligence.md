# Per-project intelligence and evidence wikis

MultiTerminal has one application repository. Each registered project has its own explicit scope, provider bindings and wiki namespace. A mixed project can use several providers, for example code, database schema and maintained research. Provider results are combined fairly within a bounded result budget.

The existing Roslyn index and C# subsystem wiki remain available. The new bridge reuses configured local tools for other project types; it does not parse every language or turn measurements into code relationships.

## Agent tools

- `project_intelligence_status(projectId)` shows the configured provider capabilities without refreshing anything.
- `search_project_intelligence(projectId, query)` retrieves scoped evidence or indexed entities.
- `project_dependency_impact(projectId, symbol)` queries a provider's supported code/schema relationships.
- `generate_project_wiki(projectId, topic)` creates a short evidence wiki from scoped history and previous query receipts.
- `list_project_wiki(projectId)` and `get_project_wiki(projectId, artifactId)` retrieve that project's artifacts.

Use the registered MultiTerminal project ID, not a guessed project name. Leads should pass the useful retrieved context to helpers. Repeating the same preflight in every worker adds unnecessary work.

## Storage and authority

The bridge reads `project-intelligence.json` in the selected state directory. It writes generated wiki and query receipts only under the application local state directory, outside project source. Wiki namespaces bind project ID, canonical project root and configured scope; reassigning an ID cannot expose the previous project's wiki. The last five bounded query receipts retain their original evidence/freshness metadata. Wiki rendering is capped at 16,000 characters, with source pointers and a truncation notice where needed.

Historical notes and cached graph receipts remain references. They are not automatically verified project facts. Default code/schema adapter queries validate native indexed-source/artifact/inventory gates but return `indexed-reference`, with `currentTechnicalAuthority:false`. They never probe live SQL, refresh an index, build an application or issue vehicle commands. Stale or mismatched generations are withheld with the native rejection reason.

If a separately authorized installation explicitly supplies `--allow-schema-probe`, technical queries use the existing native full technical lease and exact post-query revalidation. That existing verification can read configured live SQL metadata. This flag is absent from the default setup. Status, history and wiki display do not use that path.

Clarion APP/generated-source semantics still require native verification. SQL snapshots do not prove an unapproved deployed database schema. Research/vehicle projects use their established evidence tools and retain their phase restrictions; a project without a dependency graph reports that capability as unsupported.

## Local provider configuration

The included `tools/project_intelligence_adapter.py` connects to an already installed Continuity tool directory. Configure interpreter/tool paths locally. The adapter verifies scope/root against the installed tool's registered project roots. Onboard a new project into its authoritative tools before binding it here; project keywords alone do not establish identity.

Example structure (replace every placeholder with reviewed local values):

```json
{
  "schemaVersion": 1,
  "providers": [
    {
      "id": "example-context",
      "command": "C:\\LocalTools\\python.exe",
      "args": [
        "-B", "C:\\Apps\\MultiTerminal\\tools\\project_intelligence_adapter.py",
        "--continuity-root", "C:\\LocalTools\\Continuity",
        "--project-root", "C:\\Work\\Example",
        "--scope", "registered-example-scope",
        "--provider-id", "example-context",
        "--mode", "context"
      ]
    }
  ],
  "projects": [
    {"projectId": "REGISTERED-PROJECT-ID", "scope": "registered-example-scope", "root": "C:\\Work\\Example", "providerId": "example-context"}
  ]
}
```

Adapter modes are `context`, `code` and `schema`. Add separate bindings/providers with the same registered project/root/scope to combine them. Context/wiki retrieval uses bounded local history without semantic inference. Code/schema modes query the existing graph registry and do not create another competing index. Provider executables must be explicitly configured absolute local .exe paths. Requests use argument arrays and JSON stdin, not shell strings. Process time, output and result counts are bounded.

The generic provider protocol also supports another local backend: schemaVersion 1 request/response envelopes carry exact scope/root, capabilities, evidence items, optional relationships and freshness labels. Missing configuration or unsupported capability is reported explicitly. Personal paths and bindings belong in local state, not in the public starter pack.
