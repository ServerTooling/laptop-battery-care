# Battery Care for Windows

**Status: not yet run on a real computer.** Written for a Surface Pro 9 on Windows 11.

- **Now:** charge, power, time left, health and cycles
- **History:** charge and power graphs, from readings the app takes once a minute while it runs
- **Low battery:** choose the level (5 to 40%) at which Windows hibernates or shuts down
- **Unplug reminder:** a notification at a level you choose

It **can't limit charging**. There is no standard way to do that on Windows, so look for a setting from the maker, such as **Battery & charging** in the Surface app.

## What it changes

Only Windows' own low-battery settings, only for running on battery, and only when you press **Apply**. **Undo** puts back the values from before your first change. Press it before you delete the app. **Start with Windows** adds one entry for your user account; turn it off before deleting the app.

It doesn't ask for administrator rights and never uses the internet. Its files are in `%LOCALAPPDATA%\BatteryCare`.

## Download

Each change is built on GitHub. Open the latest **Windows app** run under **Actions** and download **BatteryCare-windows** (you must be signed in to GitHub). The app isn't signed, so Windows may warn you about it.

## Build it yourself

With the .NET 10 SDK, on Linux or Windows, from the top folder:

    dotnet build windows/BatteryCare.csproj -c Release
    dotnet run --project windows/tests

`BatteryCare.exe` appears in `windows/bin/Release/net48`. It needs only the .NET Framework 4.8 that comes with Windows 11.

- `src/Core.cs`: calculations and checks, covered by the tests
- `src/Machine.cs`: everything that reads or changes Windows
- `src/MainForm.cs`, `src/Graph.cs`: the window
