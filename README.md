<p align="center">
  <img src="MyMouseShare.ico" alt="MyMouseShare mouse icon" width="48">
</p>

# MyMouseShare

One keyboard and mouse for two Windows PCs on the same network. Switch between machines without reaching for a second keyboard, copy text in either direction, and paste files straight into File Explorer.

**[Download MyMouseShare 3.6.4](downloads/MyMouseShare-v3.6.4.zip)** · Windows · C# / Windows Forms

[What changed in 3.6.4 and earlier](CHANGELOG.md)

## What it does

| Feature | How it works |
| --- | --- |
| Keyboard and mouse sharing | Move through a screen edge or press **Ctrl+Alt+F12** to switch. |
| Two-way text clipboard | Copy plain text on either PC and paste it on the other. Text and file sharing can be enabled separately. |
| File Explorer copy and paste | Copy up to 128 regular files in Explorer. File contents stream over the network only when you paste. |
| Cursor visibility | A sonar ring follows the arriving pointer. The receiver uses the native pointer when available, with a backup for menus and resize edges. |
| Notification area | Close or minimize the window to keep sharing in the background. The mouse icon opens the app, disconnects, or exits. |
| Connection recovery | Local control returns after a dropped connection, held keys are released on the receiving PC, and the sender tries to reconnect. |
| Saved PCs and sign-in startup | Name your saved PCs and resume the last connection at Windows sign-in. |
| Encrypted pairing | Peers use TLS, a pinned certificate fingerprint, and a pairing code. |
| Installer | Choose an install folder or use the suggested per-user location. Start the app later from the Start menu. |

## Install and connect

1. Exit MyMouseShare before upgrading. In 3.1 and later, right-click the mouse icon in the notification area and select **Exit**. In older versions, close the window. Extract this ZIP and run **Install-MyMouseShare.cmd** on each PC. Click **Install** to accept the suggested folder or click **Browse** to pick a different one.
2. On the receiving PC, click **Receive on this PC** and copy the pairing code. Transfer it privately to the sending PC.
3. On the sending PC, paste the code into MyMouseShare, choose the receiving PC's side, and click **Connect**.
4. Leave **Share copied files on paste** checked on both PCs. You can enable or disable **Share clipboard text** separately. A change to either option takes effect the next time you connect.

Version 3.6.4 works with the stable 3.0 through 3.4 releases and accepts the same pairing codes. The right Shift fix from 3.4 is included. Versions 0.1 and 2.0 require the current version on both PCs and a new pairing code. The prior Windows Firewall rule can be reused if the install path and peer IP have stayed the same. If you need to recreate it, run **Allow-MyMouseShareReceiver.cmd** on the receiving PC and enter the sending PC's current LAN IPv4 address.

## Installation folder

New installs suggest **%LOCALAPPDATA%\Programs\MyMouseShare**. Upgrades suggest the current installation folder so Start menu shortcuts and any existing firewall rule can keep pointing at the same executable. You can choose a different folder during setup. If you move the receiving PC's installation and previously ran the firewall helper, run it again so it points to the new executable.

Once the installer window closes, you can delete the ZIP and the extracted download folder. Open the installed app from the Windows Start menu.

## Saved PCs and sign-in startup

Copy a receiving PC's pairing code once. On the sending PC, paste it, enter an alias, and click **Save PC**. Select it under **Saved receiving PCs**, then click **Connect to [alias]**. To rename a saved PC, select it, edit its alias with the pairing-code field empty, and click **Save PC**. The saved codes are encrypted for the current Windows user and stay on that PC.

The installer adds a Windows Startup shortcut. MyMouseShare starts in the tray after signing into Windows and resumes the last receiving session or the last connection to a saved PC. The keyboard and mouse stay local until you switch control. **Disconnect** ends the connection for the current Windows session. At the next sign-in, MyMouseShare reconnects to the last PC it successfully connected to, or resumes Receive mode if that was its last role. Clear **Resume last session at Windows sign-in** to launch without reconnecting. To stop automatic launch entirely, disable **MyMouseShare** under **Settings → Apps → Startup**.

## Run in the notification area

Click **X** or **Minimize** to hide the window while keeping the session running. Look for the little mouse by the Windows clock. Windows may place it behind the **^** arrow. Double-click the mouse to open the window, or right-click for **Open MyMouseShare**, **Disconnect**, and **Exit**.

For a shortcut that launches hidden, add the argument **--tray** after the quoted path to **MyMouseShare.exe**. This hides the window after launch. You can still open it from the notification area to connect.

## Copy and paste files

1. In File Explorer on either PC, select one or more files. Right-click and choose **Copy** or press **Ctrl+C**.
2. Switch to the other PC. Open the destination folder in File Explorer, right-click an empty spot, and choose **Paste** or press **Ctrl+V**.
3. Keep MyMouseShare connected and leave the selected files where they are until the paste finishes. If Paste is briefly unavailable just after Copy, give the file selection a moment to arrive.

Copy shares the filenames, sizes, and modification times. MyMouseShare only opens and streams the files when the destination requests their contents. Windows chooses the destination, handles duplicate filename prompts, and controls the progress and cancellation UI. Canceling stops further requests once the active read returns. Up to 128 regular files per selection are supported. Folders, symbolic links, and Cut/Move are outside this release's scope. Pasting never deletes the source files.

The receiving PC prefers its native Windows pointer. It draws a click-through backup when Windows reports the pointer hidden when a menu is open, or when resize arrows are missing at a window edge. If the pointer disappears on a particular PC, enable **Always draw backup pointer while receiving**. Enable **Add a ring around the pointer while receiving** for an additional visual cue.

## Windows cursor visibility and Mouse Keys

Windows can hide its native pointer on a receiving PC that has no physical mouse attached, even while hover, clicks, and scrolling still work. Microsoft documents the same Windows behavior for mouse sharing. A reddish outline can appear when MyMouseShare draws its backup pointer while the native cursor is unavailable or hidden.

1. On the **receiving PC**, open **Settings → Accessibility → Mouse** and turn on **Mouse Keys**.
2. Leave **Always draw backup pointer while receiving** unchecked in MyMouseShare. Open the Windows Start menu or an options menu and move the pointer across it.
3. If the reddish outline or hidden pointer returns after a reboot, turn **Mouse Keys off and back on**. This restored the native pointer in testing even though the setting still appeared enabled.

A spare mouse plugged into the receiving PC is another Windows workaround. [Microsoft’s mouse-sharing troubleshooting guide](https://learn.microsoft.com/windows/powertoys/mouse-without-borders#troubleshooting)

## Build from source

Run from the extracted project folder in Command Prompt with .NET Framework 4.x installed.

    %WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /target:winexe /r:System.Security.dll /win32icon:MyMouseShare.ico /resource:MyMouseShare.ico,MyMouseShare.ico /out:MyMouseShare.exe MyMouseShare.cs ClipboardAndCursor.cs FileClipboard.cs SavedConnections.cs
