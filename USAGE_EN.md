# Remote 1.0.2 User Guide

View and control your home Windows PC from a web browser.

[한국어 설명서](사용방법.txt)

> **Read this first**
> - **Language**: the web page follows your browser's language. Switch between English and Korean with the button on the login screen, in the PC list or at the bottom of the menu. The Remote window, tray menu, chat window, logs and emails follow the Windows display language. To choose one yourself, set `"Language": "en"` or `"ko"` in `config.json` and restart.
> - **By default, only Korean IP addresses can connect.** Outside Korea, open `config.json`, set `"AllowedCountry": ""`, and restart Remote. Your own PC and your home network can always connect.

## Contents

1. [Requirements](#1-requirements)
2. [First setup](#2-first-setup)
3. [Domain, router and firewall](#3-domain-router-and-firewall)
4. [HTTPS certificate (required for internet access)](#4-https-certificate-required-for-internet-access)
5. [Connecting](#5-connecting)
6. [Using the remote screen](#6-using-the-remote-screen)
7. [System and account menus](#7-system-and-account-menus)
8. [Two-factor authentication](#8-two-factor-authentication)
9. [Security](#9-security)
10. [CPU temperature (PawnIO driver)](#10-cpu-temperature-pawnio-driver)
11. [Starting automatically after a reboot](#11-starting-automatically-after-a-reboot)
12. [Turning the PC on remotely](#12-turning-the-pc-on-remotely)
13. [Updates](#13-updates)
14. [config.json settings](#14-configjson-settings)
15. [Commands](#15-commands)
16. [Files](#16-files)
17. [Limitations](#17-limitations)
18. [Troubleshooting](#18-troubleshooting)
19. [Controlling other PCs](#19-controlling-other-pcs)

## 1. Requirements

- Windows 10 (1703 or later) or Windows 11, 64-bit
- No .NET installation needed (everything is inside `Remote.exe`)
- Access to your router's admin page, for port forwarding
- An authenticator app on your phone, such as Authy or Google Authenticator, for two-factor authentication

## 2. First setup

1. Put `Remote.exe` in a folder of its own, for example `C:\Remote`. Settings and database files are created in the same folder.
2. Right-click `Remote.exe` and choose **Run as administrator**. Administrator rights are needed for accurate CPU temperatures and for controlling administrator windows.
3. The first run asks two things in the console window:
   - **Connection key**: just press Enter to use this PC as the main PC. (To add this PC to another main PC, see [section 19](#19-controlling-other-pcs).)
   - **Account**: enter an email, a password of at least 10 characters, and the password again. If you have set up email in `config.json` ([section 14](#14-configjson-settings)), also enter the 6-digit code sent to that address. Without email settings, the account is created right away.
4. When the console shows `Remote started: ... :8443`, Remote is running. The window then hides itself and Remote keeps running as a tray icon at the bottom right of the taskbar. If you can't see the icon, click the `^` arrow.
   - **Double-click the icon**: show or hide the Remote window (logs and commands)
   - **Right-click the icon**: show/hide window, chat, open in browser, view-only mode, disconnect remote, restart, exit
     - **Allow viewing only**: connected users can only watch and chat. Control, files, terminal and power are blocked. This stays on after Remote restarts. Click it again to turn it off.
     - **End remote access**: ends the current connection and blocks new ones for 10 minutes. **Allow remote access again** lifts the block immediately.
     - These two items and Exit work only for someone sitting at the PC. They are greyed out for remote users, and the `stop` command is blocked too.

Remote connections keep working while the window is hidden.

## 3. Domain, router and firewall

**Domain**

`remote.example.com` is only an example. Replace it with your own domain.

1. In your domain provider's DNS settings, add an A record for `remote` that points to your home's public IP. (Search the web for "my IP" to find it.)
2. Put the domain in `config.json`: `"PublicDomain": "remote.example.com"`

If your public IP changes, update the DNS record.

**Fixed internal IP**

In your router's admin page (for example `http://192.168.0.1`), use the DHCP or static IP settings to give this PC's MAC address a fixed internal IP. The MAC address is also shown at the bottom of Remote's system menu.

**Port forwarding**

External 443 (TCP) → this PC's internal IP, port 8443

**Windows Firewall**

Control Panel → Windows Defender Firewall → Advanced settings → Inbound Rules → New Rule → Port → TCP 8443 → Allow the connection → name it "Remote"

> If your ISP's modem and your own router both act as routers (double NAT), you may need port forwarding on both.

## 4. HTTPS certificate (required for internet access)

Without a certificate, your password and screen travel over the internet unencrypted.

1. Download win-acme: https://www.win-acme.com
2. While the certificate is being issued, forward external port 80 to port 80 on this PC. You need the same rule again at each renewal if you keep using HTTP validation, so leave it in place or re-enable it then.
3. Run `wacs.exe` and choose **M: Create certificate (full options)** → Manual input → enter `remote.example.com`
   - Validation: HTTP validation (self-hosting)
   - Store: PFX archive, then choose a folder and a PFX password
4. Add it to `config.json` (write each `\` as `\\`, or use `/`):
   ```json
   "CertificatePath": "C:/Remote/remote.example.com.pfx",
   "CertificatePassword": "your PFX password",
   ```
5. Restart Remote and open `https://remote.example.com`

win-acme creates a scheduled task that renews the certificate. Remote picks up the new file within a minute, with no restart. Use folder names with English letters only, and don't move or delete the win-acme folder.

## 5. Connecting

- From outside: `https://remote.example.com`
- On the same PC: `http://localhost:8443` (`https://localhost:8443` once a certificate is set)

1. Enter your email and password, then log in.
2. If two-factor authentication is on, enter the 6-digit code from your app.
3. Your PC's screen appears.

Mouse movement, left/right/middle clicks, dragging, and vertical and horizontal scrolling all work, as do normal typing and shortcuts.

## 6. Using the remote screen

### Status line

`20 fps · 1600×900 · CPU 23% 45°C · 12.3/32GB · ↓ 12.4 Mbps ↑ 3.1 Mbps`

- **fps**: how many times per second the picture changed and was sent. Near 0 on a still screen is normal.
- **1600×900**: resolution you are receiving
- **CPU**: usage and temperature of the remote PC. "(board)" means the value comes from a motherboard sensor ([section 10](#10-cpu-temperature-pawnio-driver)).
- **↓ ↑**: the remote PC's internet download and upload speed, including the remote screen

### Monitor

Shown only when the PC has two or more monitors: main monitor, monitor 2, and so on, or all monitors.

### Picture quality

| Setting | Max width | fps | Use it for |
|---|---|---|---|
| Game | 1920 | 60 | Games and anything that needs a fast response |
| Smooth | 1920 | 60 | Everyday use (default) |
| Sharp | original | 30 | Blurry text |
| Slow connection | 960 | 15 | Mobile data and slow lines |

Changes apply at once and are saved in the browser.

### Game mode

- The screen is compressed directly on the graphics card and sent the moment a new frame is drawn. Quality adjusts to your connection automatically.
- **Menu → Display settings · status → Max bitrate**: automatic, 25, 40 or 60 Mbps. Shown only in game mode.
- The mouse cursor is drawn on your side, so it doesn't lag.
- If the game has hidden the cursor, clicking the screen locks the mouse to the game for first-person camera control. Press Esc to release it, or wait until the game shows the cursor again. To send Esc to the game itself, use full screen (Chrome or Edge).
- It needs a single selected monitor. Phones, view-only access, recording and the JPEG mode use the normal method instead.
- If the graphics card isn't supported, Remote falls back automatically and shows the reason in the status section.
- Game controllers are not supported.
- If moving windows is smooth but scrolling is choppy, turn on "Show animations in Windows" on the remote PC and restart the affected program.

### Resolution

Follow the quality setting (default), original, or a width of 2560, 1920, 1600, 1280, 960 or 640. The picture is never enlarged beyond the original.

### Sound

Press **Turn on sound** in the menu. Sound arrives about 0.1–0.2 seconds late and uses roughly 50 KB per second. On phones, turn off silent mode. If you hear nothing, check that the remote PC has a default output device.

### Full screen

- In full screen, keys such as Win, Alt+Tab, Ctrl+W and Esc go to the remote PC. This needs Chrome, Edge or Whale over HTTPS, and full screen must be started with the **Full screen** button. F11 doesn't work for this.
- Win+L and Ctrl+Alt+Del are always handled by your own PC.
- The top bar is replaced by a round floating button. It opens shortcuts, monitor selection, menu, chat and disconnect. You can drag it anywhere. It turns red and shows the reason if the connection drops. If you hide it, press Ctrl+Alt+Shift+M to open the menu.

### Keyboard

Choose how keys are sent in **Menu → Keyboard → Input mode**.

- **Finished text (default)**: characters are sent as typed, including text from your own input method once each character is complete.
- **Direct**: every key is sent like a real keyboard. Use it when a game ignores your keys. Korean appears as you type, using the Korean input method on the remote PC. This is the default when your browser language is Korean, except on a Mac. If the two PCs use different keyboard layouts, use **Finished text**.

| Shortcut | Action |
|---|---|
| Ctrl+Alt+Shift+F | Full screen on/off (holding Esc also exits) |
| Ctrl+Alt+Shift+K | Use the keyboard on your own PC / send it to the remote again |
| Ctrl+Alt+Shift+M | Open/close the menu |

- **Menu → Keyboard → Send shortcut** sends Win, Alt+Tab, Alt+F4, Win+Tab, Win+D/E/R/I/V, screen capture, volume and media keys.
- Ctrl+Alt+Del can't be sent. Use the **Task Manager** button instead.
- **"Don't send my keyboard to the remote PC"** stops your keyboard and pasting from reaching the remote PC. Useful when you only want to watch.
- On a Mac, Cmd+C, X, A, Z, S and F work as Ctrl shortcuts on the remote PC.

### Clipboard

- Text or images copied on the remote PC are placed on your clipboard automatically over HTTPS or localhost. If the browser blocks this, use the copy button in the clipboard window.
- To paste something from your PC, press Ctrl+V on the remote screen.
- Limits: 200,000 characters of text, 12 MB per image
- Copying files through the clipboard isn't supported. Drag them onto the screen or use the file window.

### Chat

The remote user and the person at the PC can exchange messages. In the browser, use the **Chat** button. On the PC, a chat window pops up at the bottom right. To start from the PC, right-click the tray icon and choose Chat. Messages are not saved.

### Files

- **Drag and drop**: drop files from your PC onto the remote screen to upload them to the Downloads folder, or to the folder you set.
- **File window**: browse Desktop, Downloads, Documents and drives. Click a file to download it, or use **Upload here**. Up to 8 GB per file.
- If the name already exists, the file is saved as `name (1).ext`.
- You are asked for your password the first time. Transfers are written to the log.

### PC management (Menu → PC management)

- **Programs**: running programs sorted by CPU usage, with search and force quit. Core Windows processes are protected.
- **Task Manager**: opens Task Manager on the remote screen.
- **Terminal**: run commands in cmd or PowerShell without the screen.
  - Enter runs the command, Shift+Enter adds a line, and ↑↓ recall earlier commands.
  - It runs with the same rights as Remote, usually administrator, so be careful.
  - Full-screen console programs and Ctrl+C don't work. Reopen the terminal to stop a stuck command.
  - It closes after 3 minutes if the window isn't being viewed.
- **Services**: start, stop or restart Windows services. Core services are protected.
- **System**: see [section 7](#7-system-and-account-menus).
- **History**: the last 100 logins and remote sessions, plus blocked connections. Records are kept for 90 days. If you see an unknown IP, change your password at once and log out other devices.

### Log files

Logs are saved by date in the `logs` folder next to `Remote.exe` and deleted after 30 days.

- `error-<date>.log`: errors, failures and disconnects only. Check this first when something goes wrong.
- `remote-<date>.log`: everything shown in the console
- To change the folder, use the field at the bottom of the History window, or type `log D:\RemoteLogs` in the Remote window. Network folders can't be used.
- Logs contain email and IP addresses. Remove them before sharing.

### Screenshot, recording and screen sharing

- **Screenshot**: saves the current picture as a PNG.
- **Record**: saves the screen as a video. Turn on sound first if you want it included. The file is split at 1 GB or when the screen size changes. Don't close or hide the tab while recording.
- **Share screen**: creates a time-limited link that lets someone watch without logging in, up to 3 viewers per PC. **End** ends it immediately. The country and VPN restrictions also apply to viewers.

### Several devices

The device that connected last gets control, and the older one is disconnected. Press the reconnect button on the older device to take control back.

### Phones and tablets

- **Menu** opens all functions. **Keyboard** opens a bar with special keys. Ctrl, Alt, Shift and Win stay pressed until the next key.
- To add Remote as an app: on iPhone, use Safari → Share → Add to Home Screen. On Android, use Chrome → ⋮ → Add to Home screen.

| Gesture (direct touch, default) | Action |
|---|---|
| Tap | Left click |
| Double tap | Double click |
| Long press, or two-finger tap | Right click |
| One-finger drag | Drag |
| Pinch | Zoom up to 5× |
| Two-finger drag | Scroll, or move the view when zoomed in |

In **touchpad mode**, dragging moves the cursor like a laptop touchpad, tapping clicks, and tapping then quickly dragging drags.

### Transfer method (Menu → Display settings · status)

- **H.264 video (default)**: large movements are sent as video and small changes as sharp images. When the screen stops, a high-quality picture replaces it so text is crisp.
- **HEVC (H.265) video**: about 30% less data for the same quality. Works in most Safari browsers. Greyed out if your browser doesn't support it.
- **JPEG images**: sends only the parts that changed, without video. Try this if the video shows wrong colors or looks broken.

If a method fails, Remote switches automatically: HEVC → H.264 → JPEG.

## 7. System and account menus

### System menu (Menu → PC management → System)

- **Power**: lock, sleep, restart or shut down
- **Scheduled power**: restart, shut down or sleep after some minutes or at a set time, from 1 minute to 7 days ahead. Schedules survive a Remote restart and can be cancelled.
- **Start Remote when Windows logs in**: starts Remote with administrator rights after login ([section 11](#11-starting-automatically-after-a-reboot))
- **Screen resolution**: change the PC's own resolution
- **Virtual monitor**: a PC without a monitor may be limited to about 30 fps. This adds a 60 Hz virtual monitor while you are connected.
  - Press **Install driver** once. The driver is downloaded from Parsec's official site and verified before installation. Remote must run as administrator.
  - Modes: only when there is no monitor (default), always while connected, or off
  - It turns off one minute after the last connection ends, or when you plug in a real monitor.
  - To remove it, uninstall "Parsec Virtual Display Driver" in Windows Settings → Apps.
- **Also control the lock screen and administrator prompts**: see and use the lock screen and administrator prompts ([section 17](#17-limitations))
- **Update**: check for updates or upload an exe yourself ([section 13](#13-updates))
- **Wake-on-LAN info**: this PC's MAC addresses and internal IPs

### Account menu (Menu → Account)

- Turn two-factor authentication on or off
- Change your password. All your other devices are logged out.
- Change your email. If email is set up, a code is sent to the new address.
- Add or delete accounts
- See logged-in devices and log them out
- See recent remote sessions and logins

### Account roles

| Role | What it allows |
|---|---|
| Administrator | Everything, including accounts, updates, power, terminal and screen sharing |
| Control | Mouse, keyboard, files, clipboard and programs on the PCs you choose |
| View only | Watching the PCs you choose, with sound, chat and recording |

Giving someone Control is like handing them the whole PC. On the main PC it is practically the same as Administrator, because they can operate Remote itself. Changing a role logs that account out.

Sensitive actions such as power, updates from a file and account changes ask for your password again ([section 9](#9-security)).

## 8. Two-factor authentication

Strongly recommended.

**Turn it on**

1. Install Authy or Google Authenticator on your phone.
2. Account menu → **Two-factor authentication** → **Turn on 2FA**
3. In the authenticator app, add an account and scan the QR code. Use the app itself, not the phone's camera. If scanning fails, type in the key shown.
4. Enter the 6-digit code to confirm. Finish within 10 minutes.

**Turn it off**: account menu → enter your password and a code → **Turn off 2FA**

**If you lose your phone**, run this on the PC: `Remote.exe --reset-2fa <email>`

## 9. Security

- Passwords are stored only as hashes (PBKDF2, 600,000 rounds). Two-factor secrets are encrypted with Windows DPAPI.
- 5 failed logins from one IP block that IP for 15 minutes. 10 failures on one account lock it for 15 minutes.
- If email is set up, you are notified about locked accounts, logins from a new IP, password changes, two-factor changes and new accounts.
- Sensitive actions ask for your password again, plus a code if two-factor is on. After that, you aren't asked for 10 minutes.
- You are logged out after 60 minutes of inactivity, and after 12 hours at most.
- Updates from GitHub are installed only if the developer's signature is valid.
- Login cookies use HttpOnly and SameSite=Strict. Requests from other sites are rejected, and the page can't be embedded elsewhere.

### Emergency control

Use `https://remote.example.com/emergency` when you can't log in. With the emergency key you can restart Remote, or reboot or shut down the PC.

- The key is created on the first run. Type `emergency` in the Remote window to see it.
- 5 wrong keys block that IP for an hour.
- If the key leaks, type `emergency new` to make a new one.

### Country restriction

By default, connections from outside Korea can't even open the login page. This stops most random password attacks from abroad.

- To allow every country, set `"AllowedCountry": ""` and restart. `"KR"` is the only country with a built-in IP list.
- Your home network and the PC itself are always allowed.
- The Korean IP list is refreshed weekly.
- The restriction also applies to `/emergency`.

If you turn it off, we strongly recommend two-factor authentication.

### VPN and proxy blocking

This works only if you add a [proxycheck.io](https://proxycheck.io) key as `ProxyCheckKey` in `config.json`. Visitor IP addresses are then sent to proxycheck.io, and results are kept for 24 hours. If the service doesn't respond, the connection is allowed.

If someone is blocked by mistake, type `vpn allow <IP>` in the Remote window. `vpn off` turns the feature off and `vpn` shows its status.

### Public IP alerts

Remote checks your public IP every 10 minutes using public services such as api.ipify.org. If it changes and email is set up, you are told the new IP and whether your domain still points to it.

## 10. CPU temperature (PawnIO driver)

To see accurate CPU temperatures:

1. In an administrator command prompt, run `winget install namazso.PawnIO` (or download it from https://pawnio.eu).
2. Run Remote as administrator.
3. Turn automatic start on again as described in [section 11](#11-starting-automatically-after-a-reboot), so that it starts with administrator rights.

Without the driver or administrator rights, a motherboard sensor value marked "(board)" is shown, or no temperature at all.

## 11. Starting automatically after a reboot

You need both of these.

1. **Windows automatic login**: press Win+R, run `netplwiz`, clear "Users must enter a user name and password to use this computer", and enter your password. If the option is missing, turn off "For improved security, only allow Windows Hello sign-in" in Settings → Accounts → Sign-in options.
   Anyone who can turn on the PC can then use it, so consider where the PC is kept.
2. **Remote automatic start**: put `autostart.bat` next to `Remote.exe`, double-click it and choose Yes.
   - Remote starts with administrator rights 20 seconds after login. If it closes, it is started again within 5 minutes.
   - To turn it off, run `autostart.bat off`.
   - Run `autostart.bat` again if you move the folder.
   - You can also run `Remote.exe --autostart` or `Remote.exe --autostart off`, or use the checkbox in the system menu.

## 12. Turning the PC on remotely

Remote is off when the PC is off, so something else has to turn the PC on.

**Method 1: smart plug (recommended)**

1. In the BIOS, set "Restore on AC/Power Loss" to Power On. The name and location depend on the motherboard.
2. Connect the PC to a Wi-Fi smart plug.
3. To start the PC, switch the plug off, wait 5 seconds and switch it on.

Only switch the plug off after shutting the PC down properly from Remote.

**Method 2: Wake-on-LAN**

A PC added in [section 19](#19-controlling-other-pcs) can be started with **Turn on** in the PC list. The main PC must be on and connected to the same router. The main PC can't start itself this way.

On the PC you want to wake:

1. BIOS: enable waking by PCI-E devices and disable Deep Sleep
2. Device Manager → your network adapter → Properties: allow the device to wake the computer, only by magic packet, and enable Wake on Magic Packet
3. Control Panel → Power Options: turn off fast startup

Only wired connections work.

## 13. Updates

**Automatic updates (off by default)**

Set `GitHubRepo` to `"account/repository"` and `AutoUpdate` to `true` in `config.json`. Remote then checks that repository's latest release 20 seconds after starting and every hour. A new version is installed only after its signature and SHA-256 hash are verified. If someone is connected, Remote waits until they finish. If the new version doesn't start, the previous one is restored within about two and a half minutes.

Your `config.json` and `remote.db` are kept.

**Manual updates**

- PC list → **Update all PCs**: updates every PC that is on, with the main PC last
- System menu → **Check for updates**. This needs `GitHubRepo`.
- System menu → **Upload exe**
- Or stop Remote and replace `Remote.exe` yourself

## 14. config.json settings

`config.json` is created next to `Remote.exe` on the first run. Restart Remote after changing it.

| Setting | Default | Meaning |
|---|---|---|
| `Port` | `8443` | Port Remote listens on |
| `CertificatePath` | `""` | Path to the HTTPS certificate (PFX) |
| `CertificatePassword` | `""` | PFX password |
| `VirtualDisplay` | `"auto"` | Virtual monitor: `auto` (only without a monitor), `always` or `off` |
| `MaxFps` | `15` | Default fps. The browser's quality menu takes priority. |
| `JpegQuality` | `60` | Default image quality (10–95) |
| `MaxWidth` | `1920` | Default maximum width |
| `SessionHours` | `12` | Longest time you stay logged in |
| `SessionIdleMinutes` | `60` | Log out after this many idle minutes (0 = never) |
| `AllowedCountry` | `"KR"` | `"KR"` allows only Korean IPs, `""` allows all countries |
| `BlockVpn` | `true` | Block VPNs and proxies (needs `ProxyCheckKey`) |
| `ProxyCheckKey` | `""` | proxycheck.io key |
| `VpnAllowedIps` | `[]` | IPs that are allowed even if they are VPNs |
| `SingleViewer` | `true` | A new connection replaces the old one |
| `MaxStreams` | `2` | Simultaneous connections when `SingleViewer` is `false` |
| `LoginAlertEmail` | `true` | Email about logins from a new IP |
| `PublicIpAlert` | `true` | Email when the public IP changes |
| `PublicIpCheckMinutes` | `10` | Minutes between public IP checks |
| `PublicDomain` | `""` | Your domain, for example `"remote.example.com"` |
| `Language` | `"auto"` | Language of the Remote window, tray, chat window, logs and emails: `"auto"` (Windows display language), `"en"` or `"ko"` |
| `LogFolder` | `""` | Log folder (empty = `logs` next to `Remote.exe`) |
| `FileFolder` | `""` | Upload folder (empty = Downloads) |
| `PreventSleep` | `true` | Keep the PC awake while Remote is running |
| `EmergencyKey` | created | Emergency key. Delete it to create a new one. |
| `Watchdog` | `true` | If Remote hangs for over a minute, it closes itself so automatic start can restart it |
| `GitHubRepo` | `""` | Repository to get updates from |
| `GitHubToken` | `""` | Only needed for a private repository |
| `AutoUpdate` | `false` | Automatic updates |
| `UpdateCheckHours` | `1` | Hours between update checks |
| `Smtp` | empty | Email account used for alerts and codes. Empty means no email is sent. |

**Email example (Gmail)**: turn on 2-Step Verification for your Google account, create an app password, and use it as `Password`.

```json
"Smtp": {
  "Host": "smtp.gmail.com",
  "Port": 587,
  "User": "your-account@gmail.com",
  "Password": "app password",
  "From": "your-account@gmail.com",
  "FromName": "Remote"
}
```

> `config.json`, `remote.db` and `.pfx` files contain passwords and account data. Never share them.

## 15. Commands

**In the Remote window** (double-click the tray icon, type a command, press Enter)

| Command | Action |
|---|---|
| `help` | List commands |
| `status` | Version, connected users, public IP, certificate expiry |
| `users` | List accounts |
| `adduser` | Add an account or change a password |
| `deluser <email>` | Delete an account |
| `admin <email>` | Make an account an administrator |
| `reset2fa <email>` | Turn off two-factor authentication |
| `sessions` | List logged-in devices |
| `kick <email>` / `kick all` | Log out one account / all accounts |
| `logins [count]` | Recent logins |
| `conns [count]` | Recent remote sessions |
| `update` | Check for and install an update |
| `ip` | Check the public IP again |
| `vpn` | VPN blocking status (`vpn off`, `vpn allow <IP>`) |
| `emergency` | Show the emergency key (`emergency new` creates a new one) |
| `log` | Show the log folder (`log <path>`, `log reset`) |
| `clear` | Clear the screen |
| `stop` | Exit Remote |

The window can't be closed with X or Ctrl+C, to avoid accidents. Use `stop` or the tray menu.

**In a command prompt**

| Command | Action |
|---|---|
| `Remote.exe` | Start normally |
| `Remote.exe --add-user` | Add an account or change a password |
| `Remote.exe --reset-2fa <email>` | Turn off two-factor authentication |
| `Remote.exe --delete-user <email>` | Delete an account |
| `Remote.exe --agent <key> <main PC address>` | Connect this PC to a main PC |
| `Remote.exe --autostart` / `--autostart off` | Automatic start on / off |

The account commands also work while Remote is running.

## 16. Files

| File | Contents |
|---|---|
| `Remote.exe` | The program |
| `config.json` | Settings |
| `remote.db` | Accounts, logins and history. Deleting it returns Remote to its first-run state. |
| `remote.db-wal`, `remote.db-shm` | Database working files. Don't delete them. |
| `Remote.exe.old` | Previous version, kept briefly after an update |
| `logs` | Log files |

You can move `remote.db` to another PC, but two-factor authentication must be reset with `--reset-2fa` and set up again.

## 17. Limitations

- **Administrator prompts and the lock screen** can be used only after turning on **Also control the lock screen and administrator prompts** in the system menu. Remote must be running as administrator. This installs a Windows service in `C:\Program Files\RemoteSecure`, and turning it off removes the service.
- After a reboot, Remote doesn't run until someone logs in to Windows. Use automatic login ([section 11](#11-starting-automatically-after-a-reboot)).
- Ctrl+Alt+Del can't be sent.
- Files can't be copied and pasted through the clipboard.
- A PC that is off can't be started without the methods in [section 12](#12-turning-the-pc-on-remotely).
- **With Windows Remote Desktop (mstsc)**: closing its window leaves the session disconnected, and nothing is drawn. If Remote runs as administrator, it moves the session back to the PC's own screen after about 20 seconds.
- **Without a monitor**, Windows may allow only 1024×768. Use the virtual monitor or an HDMI dummy plug.

## 18. Troubleshooting

**Can't connect from outside**

1. Check that `http://localhost:8443` works on the PC itself. If not, Remote isn't running.
2. If you see `This remote program can only be used from Korea.`, you are blocked by the country restriction. Set `"AllowedCountry": ""` and restart Remote.
3. Check port forwarding (443 → 8443) and the firewall.
4. Check whether the PC's internal IP or your public IP has changed.
5. Check for double NAT.

**Can't log in**

- Too many attempts: wait 15 minutes.
- Two-factor codes are always wrong: set your phone's clock to automatic.
- Forgot your password: run `Remote.exe --add-user` on the PC with the same email to set a new one.

**The picture is slow or choppy**: choose Smooth or Slow connection, select one monitor instead of all, and check whether your upload speed is at its limit.

**No email arrives**: check the `Smtp` settings and your spam folder. Codes can be sent once a minute.

**No CPU temperature**: see [section 10](#10-cpu-temperature-pawnio-driver).

**Updates don't work**: check `GitHubRepo` and `AutoUpdate`, and look for `Update check failed` in the Remote window.

## 19. Controlling other PCs

You can control other PCs, such as a laptop or a PC in another home, through your main PC. The other PC connects out to the main PC, so it needs no port forwarding, domain or certificate.

**Add a PC**

1. Log in and open **PC list** from the top bar.
2. Enter a name under **Add and manage PCs** and add it.
3. Copy the connection key. It is shown only once. Download `Remote.exe` and `autostart.bat` there.
4. On the other PC, put both files in the same folder and run `Remote.exe`, preferably as administrator.
   - Paste the key at **`Connection key:`**
   - Enter the main PC's address at **`Main PC address:`**, for example `https://remote.example.com`
   - If that PC has already been using Remote, run `Remote.exe --agent <key> https://remote.example.com` instead.
5. Run `autostart.bat` there to start Remote at every login.
6. When the PC shows as on in the list, press **Connect**.

**Good to know**

- Nearly everything works as on the main PC, including sound, files, terminal and power. Menus act on the PC you are currently viewing.
- Accounts, two-factor authentication and login history are managed on the main PC only.
- **Turn on** sends a Wake-on-LAN signal ([section 12](#12-turning-the-pc-on-remotely)). Deleting a PC makes its key invalid.
- The screen and files pass through the main PC, so its internet speed matters.
- Commands on the other PC: `status`, `update`, `unlink` (remove the key), `stop`
- If the main PC is off, the other PC keeps trying to reconnect.
- The main PC's country restriction also applies to other PCs.
- If both PCs are behind the same router, the router must support hairpin NAT (reaching your own public IP from inside). Otherwise the connection fails.
