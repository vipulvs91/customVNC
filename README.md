# customVNC

You don't need to pay for any VNC viewer anymore!

A small app for Windows and macOS that shows and controls another computer's screen. It connects over SSH, so the screen, keys and passwords are encrypted, and nothing except SSH has to be reachable from outside.

It works with the Screen Sharing built into macOS and with standard VNC servers on port 5900.

## Install

Download the file for your computer from the [latest release](../../releases/latest).

**Windows 10 or 11**

1. Open `customVNC-…-windows-x64-setup.exe`. It needs no administrator rights.
2. If Windows shows "Windows protected your PC", choose **More info > Run anyway**. The warning appears because the app isn't signed with a paid certificate.
3. Open customVNC from the Start menu.

**macOS 14 or later**

1. Open the `.dmg` file: `arm64` for Apple silicon, `x64` for an Intel Mac.
2. Drag customVNC to Applications and open it.
3. The first time, macOS blocks it because it isn't notarized by Apple. Go to **System Settings > Privacy & Security**, scroll down, and choose **Open Anyway**.

## Prepare the computer you want to see

On a Mac, in **System Settings > General > Sharing**:

1. Turn on **Remote Login**. This is SSH.
2. Turn on **Screen Sharing**. If it is greyed out, turn off Remote Management first.
3. Keep macOS up to date, because Screen Sharing is a service that other computers can reach.

On Linux, run an SSH server and a VNC server on port 5900 that accepts a VNC password.

## Connect

1. **SSH login**: the same `user@address` you would use with `ssh` in a terminal.
2. **Screen sharing user name and password**: for a Mac, the Mac account's name and password. To use a separate VNC password, leave the user name empty.
3. Press **Connect**. If SSH needs a password, Windows asks in a console window, which must stay open. macOS asks in a small window. With an SSH key, neither appears.

Settings are remembered. Passwords are not.

### From another network, with Tailscale

Install [Tailscale](https://tailscale.com/download) on both computers and sign in to the same account. Then use the other computer's Tailscale name or its `100.x.y.z` address in the SSH login, for example `user@my-computer`. Nothing else changes, and no router ports need opening. `tailscale ping my-computer` shows whether the connection is direct. A connection "via DERP" goes through a relay and is slower.

## Use

| To do this | On Windows | On a Mac |
| --- | --- | --- |
| Command | Ctrl | Command |
| Control | Windows key | Control |
| Option | Alt | Option |
| Full screen | F11 | F11 or Ctrl+Command+F |

- To make Ctrl be Control and the Windows key be Command, turn off **Ctrl works as Command**.
- **Showing** switches between both displays, the first and the second. It appears when the remote computer has two.
- **Type clipboard** types the text you copied on this computer into the remote one.
- A few shortcuts always stay on your own computer, such as Windows+L and Alt+Tab, or Command+Tab and Command+Space.

There is no sound and no file transfer.

## If it feels slow

The toolbar shows pictures per second, the data rate, and how many milliseconds the app needs per picture. If the app time is small, the delay comes from the network or the remote computer. These help, most effective first:

1. Show one display instead of both. The hidden one is then not sent.
2. Tick **Fewer colours** before connecting.
3. Lower the remote computer's screen resolution.

## If something goes wrong

- **"No screen sharing answered"**: turn on Screen Sharing on the remote computer.
- **"SSH closed before it connected"**: run `ssh user@address` in a terminal to see why.
- **The sign-in is rejected**: check the account name, or use a VNC password instead.
- **The picture looks broken**: tick **Compatibility mode**. It is slower but uses the simplest picture format.
- **ssh.exe was not found**: in Windows, add **OpenSSH Client** under Settings > System > Optional features.

## How it works

![Architecture: customVNC on your computer talks through ssh and an encrypted tunnel to the SSH server, VNC server and desktop of the remote computer](docs/architecture.svg)

1. customVNC starts the `ssh` program your computer already has. It signs in and opens an encrypted tunnel to the VNC server on the remote computer.
2. `RfbClient` signs in to the VNC server through that tunnel and asks for pictures of the screen.
3. The server sends only the parts that changed, compressed. `RfbClient` unpacks them and `ScreenView` paints them.
4. Your mouse and keys take the same way back.

A new picture is requested before the last one has fully arrived whenever the connection has room for it. Waiting for each one would limit a 50 ms connection to about 18 pictures a second. When the connection is full, requests slow down, so that old pictures don't queue up and make the screen lag.

## Build it yourself

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```
dotnet run --project src           # run it
dotnet test tests                  # test it
packaging/windows/build.sh         # Windows installer; runs on Linux with NSIS
packaging/macos/build.sh arm64     # Mac disk image; runs on a Mac (or x64)
```

GitHub Actions does the same on every push. To publish a new version, change `<Version>` in `src/customVNC.csproj`, then publish a release with a new tag such as `v1.0.1` on GitHub's release page. The installers are added to it when the build has passed.

| File in `src` | What it does |
| --- | --- |
| `SshTunnel.cs`, `AskPass.cs` | Run `ssh` and ask its questions |
| `RfbClient.cs`, `InflateReader.cs` | The VNC protocol: signing in, decoding pictures, deciding when to ask for the next one |
| `ScreenView.cs`, `Keys.cs`, `WindowsKeyHook.cs` | Painting, mouse and keyboard |
| `MainWindow.cs` | The window that ties them together |

The interface uses [Avalonia](https://avaloniaui.net), which is open source under the MIT license.
