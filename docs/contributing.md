# Building from source

Each platform is its own native project and builds on its own:

| Folder | What it holds |
| --- | --- |
| [`windows/`](../windows) | The WinUI 3 app, the C# engine and `mason`, tests and installer |
| [`macos/`](../macos) | The Swift package: engine, `mason`, the SwiftUI app, tests and packaging |
| [`linux/`](../linux) | The Meson project: C++ engine, `mason`, the GTK 4 app, tests and packaging |
| [`site/`](../site) | The website |

## Windows

You need Windows 10 or 11 x64 and the [.NET 10 SDK](https://dotnet.microsoft.com/download). Release builds also need Python with pip and Node.js with npm, which fetch the language tools, and the installer needs [Inno Setup](https://jrsoftware.org/isinfo.php) 6.6 or later.

```powershell
cd windows
dotnet build src\MasonAgent\MasonAgent.csproj -c Debug -p:Platform=x64
dotnet run --project tests\Mason.CodeChecks -c Release
.\scripts\Publish.ps1 -Version X.Y.Z -Installer -InnoCompiler "C:\Program Files (x86)\Inno Setup 6\ISCC.exe"
```

Set `MASON_DATA_HOME` to a scratch folder while testing, so your real profile is left alone.

## macOS

On a Mac with Xcode's command line tools:

```sh
cd macos
swift test
Scripts/build-app.sh        # app, .zip and .pkg in macos/dist
```

## Linux

On Ubuntu 24.04:

```sh
sudo apt install build-essential meson ninja-build pkg-config libcurl4-openssl-dev nlohmann-json3-dev libgtkmm-4.0-dev libadwaita-1-dev libatspi2.0-dev libwebkitgtk-6.0-dev libwebp-dev bubblewrap dpkg-dev
cd linux
meson setup builddir && meson compile -C builddir && meson test -C builddir
```

`linux/packaging/build-packages.sh` builds the `.deb` and the archive into `linux/dist`.

## Releases

Every pull request merged into `main` is released. Its label sets the version: `release: patch` (the default), `release: minor`, `release: major`, or `release: skip` for changes that ship nothing.

Releases run one at a time; the others wait in line. Windows, macOS and Linux are built side by side, and the release stays a draft until all of its files are in it. GitHub sometimes has no Mac free and drops the job after 15 minutes; `try-again.yml` then starts the run again by itself, up to five times. A release that failed for another reason goes on when you re-run its failed jobs. GitHub gives a pull request from a fork no right to write the new version, so its changes go out with the next release.
