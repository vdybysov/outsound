# Outsound

A fast Windows panel for Bluetooth headphones and sound output. It replaces two slow system menus with one that opens instantly.

<img src="docs/panel.png" width="400" alt="Outsound panel: a list of audio devices with batteries, connect buttons and a volume slider">

Press ``Alt+` `` or click the tray icon, then pick a device. That's it.

## What it does

- **Switches output.** Click a device or press its number, `1`–`9`.
- **Connects Bluetooth audio.** The round button connects and disconnects. If you pick headphones that are off, Outsound connects them and moves the sound there.
- **Shows battery.** AirPods show the case, left and right buds separately. Hover for exact numbers.
- **Controls volume.** Drag the slider or turn the mouse wheel anywhere on the panel. A short sound lets you hear the new level.

| Connecting, errors, low battery | Reorder and hide | Rename |
|:---:|:---:|:---:|
| <img src="docs/states.png" width="270" alt="A device connecting, a device not responding, and low batteries"> | <img src="docs/edit.png" width="270" alt="Dragging a device to a new place, with a hidden device below"> | <img src="docs/rename.png" width="270" alt="Typing a new device name"> |

The gear opens edit mode:

- **Drag** a row to reorder it. The numbers follow the order.
- **The eye** hides a device or brings it back.
- **The pencil** renames a device in Windows itself. Clear the name to restore the old one.

Right-click the tray icon to change the hotkey or start Outsound with Windows.

## Install

1. Install the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) (x64).
2. Download the zip from [Releases](https://github.com/vdybysov/outsound/releases) and unpack `Outsound.exe` into a folder of its own. Settings are saved next to it.
3. Run `Outsound.exe`. The icon appears in the tray.

The program is not signed, so Windows may warn you on the first start.

Made for and tested on 64-bit Windows 11.

## Good to know

- Only audio devices are listed. Microphones, mice and gamepads are not.
- AirPods battery is read from their Bluetooth signal, in steps of 10%. AirPods of the same model nearby can confuse it. Tested only with AirPods 3.
- When you close the AirPods case, Outsound disconnects them right away instead of waiting for Windows to notice.
- Switching output and the glass effect rely on undocumented Windows features, so a big Windows update could break them.
- Outsound does not use the internet.

## Build

You need the .NET 10 SDK.

```powershell
dotnet publish src -c Release -o app -p:PublishSingleFile=true -p:DebugType=none
```

Close Outsound before building. To write a log to `outsound.log` next to the program, start it with the environment variable `OUTSOUND_LOG=1`.

## License

[MIT](LICENSE)
