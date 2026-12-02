# Sift 2 - C#/Avalonia frontend

Cross-platform GUI for the `sift-engine` search engine (see `docs/DESIGN.md`).

## Build and run

1. Build the engine: `cargo build --release` in `rust/`.
2. Run the app: `dotnet run --project app/src/Sift.App` (optionally followed by a folder to search).

The app finds the engine via the "Engine path" setting, `SIFT_ENGINE`, next to the executable,
`rust/target/{release,debug}` above it, then `PATH`.

## Tests and release build

    dotnet test app/Sift.sln
    dotnet build app/Sift.sln -c Release

Settings live in `%APPDATA%\Sift2\settings.json` (`$XDG_CONFIG_HOME/Sift2/` on Linux).
