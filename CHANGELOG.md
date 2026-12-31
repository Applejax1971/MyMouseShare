# Changelog

## 4.0

- Added a Help menu with offline quick reference, a guide to each setting, troubleshooting, GitHub and issue links, and an About dialog crediting Input Solutions. Published a one-page Quick Reference PDF.
- Added two-way clipboard images for screenshots and other copied pictures, alongside text and on-demand file paste.
- Added two-way Explorer file dragging, including drops onto the desktop, into open folders, and onto recognized folder icons. The destination shows a file-count marker, copies without overwriting existing names, and notifies Explorer when a copy is ready.
- Added an optional Wake-on-LAN request when the sending PC is waiting to reconnect.
- Added optional audio switching for the Samsung Odyssey G95C with HDMI 1 left and HDMI 2 right PBP.
- Added optional Windows Mouse Keys refresh on startup, wake, unlock, and tray reopen. The tray and main window show the result. **Ctrl+Alt+F11** refreshes the PC you control.
- Fixed tray and Start-menu reopening so an existing window is restored and brought onscreen after display changes.

Upgrade both PCs for the complete feature set. File drag and drop handles regular files and preserves the originals. Windows may require its Mouse Keys workaround again after a reboot.

## 3.6.4
- Restored the backup pointer over menus and supported popups while using the native Windows pointer elsewhere when available.
- Reduced cursor hit-test polling and bounded waits for slow windows to reduce overhead during movement.
- Retained resize arrows on hover and click-through window resizing.

## 3.6.3
- Added **Resume last session at Windows sign-in**. The sender reconnects to its last successfully connected PC, or the receiving PC resumes Receive mode.
- **Disconnect** ends the current session and keeps the saved sign-in choice.
- Preferred the native pointer to avoid overlapping cursors. Added an optional always-visible backup pointer.

## 3.6.2
- Added resize arrows on hover, before pressing a mouse button, by checking the window edge or corner.

## 3.6.1
- Kept a click-through backup pointer visible during remote control and used the native cursor shape and hotspot when available.

## 3.6
- Added the Windows Startup shortcut and tray launch.
- Added a saved receiving PC list with editable aliases and pairing codes protected for the current Windows user.

The right Shift fix from 3.4, text clipboard sharing, and on-demand file paste are included. See [Windows cursor visibility and Mouse Keys](README.md#windows-cursor-visibility-and-mouse-keys) for the Windows workaround and the post-reboot toggle.
