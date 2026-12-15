# VoiceBridge Sync (Android)

A small Android companion that syncs visible WeChat/QQ messages for explicitly selected contacts to a VoiceBridge server.

## Build

Requires JDK 17 and Android SDK Platform 34. The Gradle wrapper is included.

```powershell
.\gradlew.bat test assembleDebug
```

APK output: `app/build/outputs/apk/debug/app-debug.apk`.

## Setup

1. Install and open VoiceBridge Sync.
2. Paste a `vb1://` connection code or enter the HTTP(S) server URL and token, then save.
3. Load contacts from the server or enter contact names/aliases separated by commas.
4. Enable only the applications you want to monitor and grant the VoiceBridge Sync accessibility service in Android Accessibility Settings.

The service reads visible message text only while WeChat or QQ is foregrounded, only when a visible header matches one of the configured contact names/aliases, and skips likely group titles. New messages are deduplicated in memory before upload.
