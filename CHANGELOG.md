# Changelog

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
