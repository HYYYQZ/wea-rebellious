# WEA 0.1.0-alpha.2

Windows-only maintenance release. Android companion remains exactly 0.1.0-alpha.1 (versionCode 4), signed with the existing release key. The Android version is now recorded separately in android/VERSION. Existing companion users do not need to reinstall.

- Reuse one desktop mirror per authenticated device within the running WEA console.
- Restore desktop-mirror audio forwarding in the right-click menu.
- Virtual app and desktop-mirror audio are disabled by default, with explicit per-device/per-app opt-in. Changes apply on reopening the window.
- Enabled audio and adaptive layout badges share an upper-right vertical stack, with automatic compaction.
- No changes to ADB, scrcpy, Android runtime behavior, pairing or notification protocol.

The installer retains the previous clean-directory policy: exit WEA and uninstall the old application before installing over the same directory, without clearing pairing data. The existing Alpha.1 Android APK and original source/third-party source archives retain their original names and hashes.