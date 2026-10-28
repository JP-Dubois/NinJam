# AGENTS.md

## Project context

This repository is a Unity project using Unity 6. The active editor version is recorded in [ProjectSettings/ProjectVersion.txt](ProjectSettings/ProjectVersion.txt), and package dependencies are defined in [Packages/manifest.json](Packages/manifest.json). The project uses URP and the Input System, with gameplay and runtime utility scripts living under [Assets/Scripts](Assets/Scripts).

## Working conventions

- Prefer Unity-native patterns over engine-agnostic abstractions.
- Keep scripts in the existing folders and naming conventions:
  - [Assets/Scripts](Assets/Scripts) for gameplay controllers
  - [Assets/Scripts/Runtime](Assets/Scripts/Runtime) for effect and runtime logic
  - [Assets/Scenes](Assets/Scenes) for scene content
  - [Assets/Settings](Assets/Settings) and [ProjectSettings](ProjectSettings) for project-wide configuration
- Follow the style already used in the codebase:
  - `MonoBehaviour` lifecycle methods (`Awake`, `Start`, `Update`)
  - `[SerializeField]` for tunable values
  - `public` fields for gameplay values when the project already exposes them directly
  - component lookups via `GetComponent<T>()` or `InputSystem.actions.FindAction(...)`
- Do not edit generated folders such as [Library](Library), [Logs](Logs), or [GeneratedAssets](GeneratedAssets). These are editor/package outputs and should be treated as read-only.
- Do not hand-edit `.meta` files or Unity-generated asset files unless the task explicitly requires it.

## Codebase-specific guidance

- Existing gameplay code includes movement and controller logic in [Assets/Scripts/RogueController.cs](Assets/Scripts/RogueController.cs), and runtime light/effect logic in [Assets/Scripts/Runtime/DynamicLightController.cs](Assets/Scripts/Runtime/DynamicLightController.cs), [Assets/Scripts/Runtime/LightFlicker.cs](Assets/Scripts/Runtime/LightFlicker.cs), and [Assets/Scripts/Runtime/WashiLightController.cs](Assets/Scripts/Runtime/WashiLightController.cs).
- Input-driven logic should respect the existing Input System setup rather than inventing a custom input layer.
- Visual/effect code often uses Unity rendering callbacks and `ExecuteAlways`; keep changes compatible with editor play mode and runtime mode.
- Respect Unity serialization and inspector-driven tuning: if a value should be adjustable in the editor, prefer a serialized field over a private constant.

## Validation

- There is no repo-local unit test suite or build script checked into this project.
- The primary validation path is opening the Unity project and compiling/running in the editor. During changes, verify that scripts still compile and gameplay logic remains stable in Play Mode.
- When a fix affects a scene object or prefab, confirm the relevant object still has the required components and references after the change.

## When making changes

- Keep the patch small and localized to the relevant Unity script or asset.
- Preserve object references and serialization assumptions in existing prefabs and components.
- If a change impacts an effect, movement, or camera-depth logic, check nearby scripts for matching conventions before introducing a new pattern.
- Prefer incremental fixes over broad refactors unless the task explicitly requires structural cleanup.

## Useful references

- [ProjectSettings](ProjectSettings)
- [Assets/Scripts](Assets/Scripts)
- [Packages/manifest.json](Packages/manifest.json)
- [ProjectSettings/ProjectVersion.txt](ProjectSettings/ProjectVersion.txt)
