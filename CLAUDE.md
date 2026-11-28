# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What this is

ActionTimelineReplacement (ATR) is a Dalamud plugin for FFXIV. It applies preset start, release, and hit timelines and cast VFX to actions cast by the local character. Open the configuration window with `/atr`.

## Build

```
dotnet build                          # debug build, outputs to bin/<Configuration>/
dotnet build -c Release               # release build; DalamudPackager produces the .zip
dotnet restore --force-evaluate       # if packages.lock.json gets out of sync
```

The repository has no test project or lint configuration. Use a Release build and verify native Hook changes in the supported game client.

`ActionTimelineReplacement.csproj` is platform-aware: on Windows it resolves Dalamud refs from `%APPDATA%\XIVLauncher\addon\Hooks\dev\`; on Linux from `/home/ted-jin/.xlcore/dalamud/Hooks/dev/` (hardcoded user path — change if developing as another user). `TargetFramework` is `net10.0-windows7.0`, `Platforms` is `x64`, `AllowUnsafeBlocks=true`. The Dalamud DLLs (`Dalamud`, `FFXIVClientStructs`, `InteropGenerator.Runtime`, `Iced`, `Lumina*`, `Newtonsoft.Json`, `Dalamud.Bindings.ImGui/ImPlot`) use `<Private>false</Private>` references and come from the host.

## Architecture

### Boot path

`Plugin.cs` initializes the Dalamud services, loads `MainModel`, and creates `WindowManager`. It installs `LocalActionVisualHooks` on the framework thread. Shutdown disposes the Hooks, window, and model in that order.

### Configuration tree (everything draws and persists itself)
```
MainModel  (IPluginConfiguration, [JsonConverter(MainModelJsonConverter)])
└── ActionTimelineReplacementSetModel   (= one preset: name, enabled, priority)
    └── ActionTimelineReplacementModel  (= one action being remapped)
        └── 4 × ActionOffsetModel       (AnimationStart, AnimationEnd, ActionTimelineHit, CastVfx)
```

Every leaf derives from `BaseModel<T>`, which saves settings after UI edits. `ActionOffsetModel` maintains subscriptions to its priority and enable switches. `ActionOffsetAction` publishes the highest-priority enabled value for each skill and field. `ActionOffsetDefinition` reads defaults and resource paths through Lumina.

### Native presentation

`LocalActionVisualHooks` matches the caster and skill before opening a thread-local replacement scope. It handles cast entry, release, action effects, and delayed hits. Delayed hits verify the client's source sequence and keep the existing target list.

`VisualSelectionHooks` validates the supported client instructions and installs Iced-encoded Dalamud Hooks at the resource selection sites. Each Hook changes only the resource selected by the current call. The shared `Action` table stays read-only. See [local character visual replacement](docs/character-scoped-visual-replacement.md) for field mappings, client compatibility, and verification.

### Persistence and import/export — two different formats
- **Plugin config** (`Service.PluginInterface.SavePluginConfig`): handled by `Serialization/MainModelJsonConverter.cs`. Top-level keys: `Version`, `EnableReplacement`, `AdvancedMode`, `ActionTimelineReplacements[]`. Each set has `Name`, `Enabled`, `Priority`, and `Replacements` as a `{ actionId: { Replacement: {...}, Enabled: bool } }` map.
- **Preset import/export** (the user-facing JSON files): defined inline in `ActionTimelineReplacementSetModel.Import`/`Export`. Format is a flat `{ actionId: { AnimationStart, AnimationEnd, ActionTimelineHit, CastVfx } }` dictionary — no name, no enabled, no priority. Imported sets default to `enabled=true, priority=0` and inherit the file basename as `Name`. **These are not interchangeable formats — do not unify them without thinking about preset files modders have already shipped.**

### UI
`Windows/ConfigWindow.cs` is a thin shell; everything is drawn by the model tree itself via `IDrawItem.Draw()`. `WindowManager` registers `/atr` and the Dalamud OpenConfigUi/OpenMainUi hooks. `Helpers/ActionLookup.cs` lazy-loads the Lumina `Action` sheet for the search popup (`ScoreString` is a Levenshtein-with-substring fast-path) and provides `GetOriginal(id)` which is what the "+" search uses to seed a new replacement with the action's stock values.

## Conventions worth knowing
- `Service` is the only static singleton — reach for it instead of plumbing `IDalamudPluginInterface` through constructors.
- `BaseModel.Draw()` saves on every change. Don't add a separate save call in your subclass.
- A model's `GetHashCode()` is used as the ImGui id (`ImRaii.PushId(GetHashCode())`) — don't override `Equals`/`GetHashCode` on model types.
- `MainModel.Version` exists in the schema but is currently always `0`; use it if you ship a breaking config change.
