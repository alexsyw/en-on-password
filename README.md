# EnOnPassword

macOS-style automatic English keyboard layout switching for password fields on Windows.

When keyboard focus enters any password field (in browsers, desktop apps, Electron apps, or Windows dialogs), **EnOnPassword** automatically switches your keyboard layout to English (`en-US`). When you leave the password field, it restores your previous layout.

## Features

- **macOS-style password field detection** — uses Windows UI Automation (`IsPassword`) to detect password inputs across Chrome, Edge, Firefox, Electron, WPF, Win32, and UWP apps.
- **Automatic layout restore** — remembers your previous layout (e.g., Russian) and restores it when focus leaves the password field, without fighting manual layout switches.
- **Zero dependencies** — single tiny native `.exe` (~12 KB) compiled against built-in Windows .NET Framework 4.x.
- **System tray controls** — right-click the **EN** tray icon to toggle:
  - Enabled / Disabled
  - Restore previous layout on exit
  - Run at Windows startup
  - Exit

## Download & Run

Download `EnOnPassword.exe` from the [Releases](../../releases) page and run it. No installation required.

## Build from Source

No Visual Studio or .NET SDK needed — Windows includes `csc.exe` out of the box:

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

The compiled executable will be placed at `dist\EnOnPassword.exe`.

## How It Works

1. Subscribes to `Automation.AddAutomationFocusChangedEventHandler` and `SetWinEventHook(EVENT_SYSTEM_FOREGROUND)` on a lightweight background worker thread.
2. Checks `AutomationElement.Current.IsPassword` on the focused element.
3. Sends `WM_INPUTLANGCHANGEREQUEST` (`0x0050`) with the installed English (`0x0409`) HKL when entering a password field, and restores the saved HKL when leaving.

## Contributing / Disclaimer

This is a **vibecoded** project. Issues are intentionally disabled.

If you want a bug fixed or a feature added:
- Bring your own PR.
- Review it yourself (and/or with your bots).
- Clearly explain the value of your change (feel free to have bots write it up).

## License

[MIT](LICENSE)
