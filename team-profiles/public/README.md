# Reusable starter profiles

A clean starter pack of 15 profiles: seven original identities plus eight reusable specialists. No personal project names, assignments, paths or account data. Skills and interests are technology/domain focused.

| Profile | Use for | Model | Effort |
|---|---|---|---|
| Alice | Backend Engineer | sonnet | Provider default |
| Bob | Frontend Engineer | sonnet | Provider default |
| Charlie | DevOps Engineer | sonnet | Provider default |
| Coder | Bounded Coding Specialist | gpt-6.1-terra | medium |
| Codex | General Software Assistant | gpt-6.1-sol | medium |
| Diana | Software Architect | sonnet | Provider default |
| Eve | QA Engineer | sonnet | Provider default |
| Frank | Technical Writer | sonnet | Provider default |
| Morgan | Clarion Architecture Lead | gpt-6.1-sol | high |
| Pascal | Clarion and ABC Developer | gpt-6.1-sol | medium |
| Quinn | Independent Verification and Regression Reviewer | gpt-6.1-sol | high |
| Rowan | SQL and Data Migration Developer | gpt-6.1-sol | medium |
| Scout | Read-only Source Scout | gpt-6-luna | low |
| Visual | UI and Screenshot Reviewer | gpt-6.1-terra | low |
| Writer | Documentation and Summary Writer | gpt-6.1-terra | low |

The original Claude profiles retain their provider preferences. Codex helpers use Scout Luna/Low, Visual Terra/Low, Writer Terra/Low and Coder Terra/Medium; stronger Clarion, SQL and independent-review roles retain their settings. Provider/model availability depends on the user installation.

Assign exact scope, source pointers, expected result and stopping condition. Reuse the lead preflight. Use local scripts for mechanical checks, continue independent work and review returned evidence. Existing project instructions and authorizations remain authoritative.

`profiles.json` uses the existing profile importer format. On an empty installation, import with:

```powershell
./MultiTerminal.Codex.exe --import-team-profiles ./team-profiles/public/profiles.json
```

Existing matching IDs are preserved by the importer; this is a starter pack, not an overwrite/migration command. Preferences-only mode does not replace complete profiles. The pack is not automatically imported at startup. Back up existing profiles before any intentional replacement.

Personal exports and earlier project-specific manifests are not part of this public pack. Publish only this subfolder from team-profiles; do not publish the personal export directory.
