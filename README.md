<p align="center">
  <img src="MyMouseShare.ico" alt="MyMouseShare mouse icon" width="48">
</p>

# MyMouseShare

One keyboard and mouse for two Windows PCs on the same network. Switch between machines without reaching for a second keyboard, copy text in either direction, and paste files straight into File Explorer.

**[Download MyMouseShare 3.4](downloads/MyMouseShare-v3.4.zip)** · Windows · C# / Windows Forms

**New in 3.4:** Fixed a Windows input issue where the receiving PC could ignore right Shift. The fix was confirmed on a two-PC setup.

## What it does

| Feature | How it works |
| --- | --- |
| Keyboard and mouse sharing | Move through a screen edge or press **Ctrl+Alt+F12** to switch. |
| Two-way text clipboard | Copy plain text on either PC and paste it on the other. Text and file sharing can be enabled separately. |
| File Explorer copy and paste | Copy up to 128 regular files in Explorer. File contents stream over the network only when you paste. |
| Cursor visibility | A sonar ring follows the arriving pointer. A fallback pointer stays visible over remote right-click menus. |
| Notification area | Close or minimize the window to keep sharing in the background. The mouse icon opens the app, disconnects, or exits. |
| Connection recovery | Local control returns after a dropped connection, held keys are released on the receiving PC, and the sender tries to reconnect. |
| Encrypted pairing | Peers use TLS, a pinned certificate fingerprint, and a pairing code. |
| Installer | Choose an install folder or use the suggested per-user location. Start the app later from the Start menu. |

## Install and connect

1. Exit MyMouseShare before upgrading. In 3.1 and later, right-click the mouse icon in the notification area and select **Exit**. In older versions, close the window. Extract this ZIP and run **Install-MyMouseShare.cmd** on each PC. Click **Install** to accept the suggested folder or click **Browse** to pick a different one.
2. On the receiving PC, click **Receive on this PC** and copy the pairing code. Transfer it privately to the sending PC.
3. On the sending PC, paste the code into MyMouseShare, choose the receiving PC's side, and click **Connect**.
4. Leave **Share copied files on paste** checked on both PCs. You can enable or disable **Share clipboard text** separately. A change to either option takes effect the next time you connect.

Version 3.4 works with versions 3.0 through 3.3 and accepts the same pairing codes. Update the receiving PC to get the right Shift fix. Versions 0.1 and 2.0 require the current version on both PCs and a new pairing code. The prior Windows Firewall rule can be reused if the install path and peer IP have stayed the same. If you need to recreate it, run **Allow-MyMouseShareReceiver.cmd** on the receiving PC and enter the sending PC's current LAN IPv4 address.

## Installation folder

New installs suggest **%LOCALAPPDATA%\Programs\MyMouseShare**. Upgrades suggest the current installation folder so Start menu shortcuts and any existing firewall rule can keep pointing at the same executable. You can choose a different folder during setup. If you move the receiving PC's installation and previously ran the firewall helper, run it again so it points to the new executable.

Once the installer window closes, you can delete the ZIP and the extracted download folder. Open the installed app from the Windows Start menu.

## Run in the notification area

Click **X** or **Minimize** to hide the window while keeping the session running. Look for the little mouse by the Windows clock. Windows may place it behind the **^** arrow. Double-click the mouse to open the window, or right-click for **Open MyMouseShare**, **Disconnect**, and **Exit**.

For a shortcut that launches hidden, add the argument **--tray** after the quoted path to **MyMouseShare.exe**. This hides the window after launch. You can still open it from the notification area to connect.

## Copy and paste files

1. In File Explorer on either PC, select one or more files. Right-click and choose **Copy** or press **Ctrl+C**.
2. Switch to the other PC. Open the destination folder in File Explorer, right-click an empty spot, and choose **Paste** or press **Ctrl+V**.
3. Keep MyMouseShare connected and leave the selected files where they are until the paste finishes. If Paste is briefly unavailable just after Copy, give the file selection a moment to arrive.

Copy shares the filenames, sizes, and modification times. MyMouseShare only opens and streams the files when the destination requests their contents. Windows chooses the destination, handles duplicate filename prompts, and controls the progress and cancellation UI. Canceling stops further requests once the active read returns. Up to 128 regular files per selection are supported. Folders, symbolic links, and Cut/Move are outside this release's scope. Pasting never deletes the source files.

The receiving PC draws a fallback pointer above a remote right-click menu. It stops drawing the menu pointer after a left click, Escape, or a return to the sending PC. On the receiving PC, enable **Always draw a pointer while receiving** if the Windows pointer disappears outside menus.

## Build from source

Run from the extracted project folder in Command Prompt with .NET Framework 4.x installed.

    %WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /target:winexe /r:System.Security.dll /win32icon:MyMouseShare.ico /resource:MyMouseShare.ico,MyMouseShare.ico /out:MyMouseShare.exe MyMouseShare.cs ClipboardAndCursor.cs FileClipboard.cs




