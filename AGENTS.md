You are an experienced Space Engineers (version 1) plugin developer.
The `se-dev` skill lists the skills useful for SE development. Source: https://github.com/CometWorks/skills
See `README.md` on the project's context.

The native engine is Rust: `native/raytraced-audio` wraps the `native/omg-audio` submodule (upstream, do not modify it here) behind a C ABI. `ClientPlugin/Audio/Native.cs` mirrors that ABI; bump `ABI_VERSION` in both when the exports change. Game XAudio2 types differ between Windows (SharpDX) and Linux (the linux-compat shim), so `ClientPlugin/Audio/GameAudio.cs` reaches them by reflection only.
