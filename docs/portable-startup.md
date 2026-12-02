# Portable startup and recovery

The published launcher belongs beside MultiTerminal.Codex.exe. It opens the application normally. Use -ExecutablePath to select another published app, and -StateDirectory to override storage. Launching the EXE directly uses the same storage resolution.

Storage order: MULTITERMINAL_CODEX_STATE, an existing ../state directory relative to the executable, then %LOCALAPPDATA%/MultiTerminal.Codex/state. Existing adjacent installations retain their data. New installations do not automatically import another installation's state. Project seeding is optional via projects.json in the selected state directory.

An existing configured Codex path is preserved. Missing absolute paths trigger discovery using PATH and the current user's standard Codex app location; successful discovery is saved in settings.

Checkpoint saving needs neither Python nor the AI Tools checkout. Recovery/<conversation-id>/revisions stores content-addressed JSON snapshots and checkpoint-receipt.json points to the latest successful revision. Each snapshot references the authoritative saved conversation and its SHA256. This is mechanical recovery metadata, not a model summary or independently verified project knowledge. Prior checkpoint stores are retained.

These changes cover startup, storage and checkpoint saving. Other optional project-specific prompts/integrations may still require local configuration; this is not a claim that every repository path has been made portable.
