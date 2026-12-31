<p align="center">
  <img src="MyMouseShare.ico" alt="MyMouseShare mouse icon" width="48">
</p>

# MyMouseShare 4.0

Share one keyboard and mouse between two Windows PCs on the same local network. Move control across a screen edge, paste a screenshot on the other PC, or drag a file into a folder on the other desktop.

**[Download the 4.0 installer ZIP](https://github.com/Applejax1971/MyMouseShare/raw/main/downloads/MyMouseShare-v4.0.zip)**

[Quick Reference PDF](https://github.com/Applejax1971/MyMouseShare/raw/main/downloads/MyMouseShare-4.0-Quick-Reference.pdf) · [Changelog](https://github.com/Applejax1971/MyMouseShare/blob/main/CHANGELOG.md)

Developed by **Input Solutions**.

## Set up

1. Extract the ZIP on both PCs. If upgrading, exit the running app from the mouse tray icon. Run **Install-MyMouseShare.cmd**. Choose the suggested per-user folder or browse to an installation folder.
2. On the **receiving PC**, click **Receive on this PC**, then **Copy pairing code**. Keep the pairing code private.
3. On the **sending PC**, paste the code, indicate whether the receiving PC is to the left, then click **Connect**. Optionally enter an alias and click **Save PC** to keep the connection.
4. Move through the configured edge or press **Ctrl+Alt+F12**. The PCs can have separate monitors or share a monitor with picture-by-picture.

Update both PCs to 4.0 for the complete feature set. Earlier compatible versions can still pair and use the features they share. If the receiving PC cannot accept a connection, confirm both PCs are on the same LAN and the receiver is listening. The included **Allow-MyMouseShareReceiver.cmd** can create a firewall rule scoped to the sending PC's current LAN IPv4 address. Run it on the receiving PC if needed.

## What it can do

| Feature | How to use it |
| --- | --- |
| Keyboard and mouse | Cross the configured edge or press **Ctrl+Alt+F12**. The same shortcut returns control to the sending PC. |
| Text and screenshot clipboard | Enable clipboard sharing on both PCs. Copy on either PC and paste on the other. PNG images up to 8 MiB and 16 megapixels are supported. |
| Copy and paste files | Copy in Explorer and paste on the other PC. Up to 128 regular files are supported. File bytes transfer on demand when you paste. |
| Drag and drop files | Enable file sharing and drag and drop on both PCs and edge switching on the sender. Drag into the blue strip, wait for the file marker, then release on the desktop, a recognized folder icon, or the file list in a single-tab Explorer folder. **Esc** cancels. |
| Pointer and recovery | Use the arrival ping, optional ring, or backup pointer. **Ctrl+Alt+F11** refreshes Windows Mouse Keys on the PC you control. |
| Tray and sign-in | **X** hides the window in the tray. Start or the tray icon reopens it. **Exit** stops sharing. Sign-in startup can resume a saved connection or receiving role. |
| Wake-on-LAN | Save the receiving PC's wired Ethernet MAC address. Press **Ctrl+Alt+F12** while the sender waits to reconnect. The receiving PC's adapter and firmware must allow wake from sleep. |
| Odyssey audio | On a supported Samsung Odyssey G95C, audio can follow control in HDMI 1 left and HDMI 2 right PBP. Select the monitor as the Windows audio output on both PCs. |
| Help | The app includes an offline quick reference, an explanation of each setting, troubleshooting, and an About dialog. **F1** opens troubleshooting while the app is active. |

File transfers copy regular files and preserve the originals. A drop keeps existing files by numbering incoming duplicates. Folder transfers, Cut/Move, and arbitrary app drop targets are outside this release's scope.

## Troubleshooting

- **Pointer missing, outlined, or missing resize arrows.** Press **Ctrl+Alt+F11** while controlling the affected PC. You can also refresh Mouse Keys from that PC's tray menu. On some Windows PCs, toggling Windows Mouse Keys off and on restores the native pointer. This can recur after a reboot. Enable the optional refresh if it helps your setup.
- **Stuck at the Windows password prompt.** Use **Ctrl+Alt+F12** to return to the sending PC. Unlock the receiving PC with locally connected input, then switch again.
- **Screenshot does not paste.** Enable text and image clipboard sharing on both PCs, reconnect, take a new screenshot, and try Paint.
- **File drop did not finish.** Confirm the marker appears, hold the button until you reach the destination, and release over an eligible folder or desktop. Check the status line. If needed, refresh the destination view with **F5**.
- **Trouble after updating.** Both installers reuse the per-user saved setup and pairing where available. Open **Help → Troubleshooting** for checks by symptom. Include both app versions and any error in an issue report, with pairing codes and private information removed.

[Report an issue on GitHub](https://github.com/Applejax1971/MyMouseShare/issues)

## Build from source

From the repository root in PowerShell with Windows .NET Framework 4.x installed:

```powershell
$framework = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
$refs = @(
    "/r:$framework\WPF\UIAutomationClient.dll"
    "/r:$framework\WPF\UIAutomationTypes.dll"
    "/r:$framework\WPF\WindowsBase.dll"
)
$sources = (Get-ChildItem -Filter '*.cs').Name
& "$framework\csc.exe" /nologo /target:winexe /r:System.Security.dll @refs `
    /win32icon:MyMouseShare.ico /resource:MyMouseShare.ico,MyMouseShare.ico `
    /resource:Help/QuickReference.txt,Help.QuickReference `
    /resource:Help/Settings.txt,Help.Settings `
    /resource:Help/Troubleshooting.txt,Help.Troubleshooting `
    /out:MyMouseShare.exe @sources
```

The current ZIP includes the executable, source, help resources, and the install and firewall scripts. Saved pairings stay on the PCs that set them up.
