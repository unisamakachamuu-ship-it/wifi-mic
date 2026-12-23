# WiFiMic — Lightweight Wireless Phone Microphone for Windows & Android

WiFiMic lets you use your Android phone's microphone live on your Windows PC over your local Wi-Fi network — with **one-time pairing & permissions** so it automatically connects whenever your phone and PC are on the same Wi-Fi without opening the mobile app again.

## Deliverables (`dist/`)
- `dist/WiFiMic.exe` — Ultra-lightweight native Windows tray app (~48 KB, no extra runtime needed).
- `dist/WiFiMic.apk` — Lightweight Android APK (Android 8.0+ / API 26–34).

## Quick Setup (One-Time)

### 1. Windows PC
1. Run `dist/WiFiMic.exe`.
2. Click **Allow Firewall** (if prompted or if your Wi-Fi profile is Public) so UDP `48520`, `48522` and TCP `48521` are reachable on your LAN.
3. Click **Install VB-CABLE** inside the app if you don't already have a virtual audio cable installed (once installed, click **Refresh**).
   - WiFiMic automatically routes your phone audio to **`CABLE Input (VB-Audio Virtual Cable)`**.
   - In Discord, Zoom, OBS, Chrome, or Windows Sound Settings, select **`CABLE Output (VB-Audio Virtual Cable)`** as your **Microphone**.
4. Check **Start with Windows** and **Start minimized** if you want WiFiMic waiting silently in your system tray.

### 2. Android Phone
1. Copy `dist/WiFiMic.apk` to your phone and install it (allow "Install unknown apps" when prompted).
2. Open **WiFiMic** **once** to complete setup:
   - Allow **Microphone Access**
   - Allow **Background Status Notification** (Android 13+)
   - Allow **Unrestricted Background Battery** (prevents Android from sleeping the auto-connect listener)
   - *(Optional, Android 14+)* Allow **Display Over Other Apps** so Android lets WiFiMic auto-start silently even after a phone reboot.
3. Tap **Scan Wi-Fi for PCs**, tap **Pair** next to your PC (or tap **Enter IP**), and click **Yes** on the confirmation popup on your Windows PC.
4. Done! You can close the app on your phone.

## How Auto-Connect Works
- When your phone is **off Wi-Fi** or your **paired PC is offline**, the phone microphone stays **OFF** (zero recording, minimal battery).
- The moment your phone connects to the same Wi-Fi network as your paired PC, the background service authenticates with your PC and begins streaming 48 kHz 16-bit PCM mono audio (~20 ms frame size) automatically.
- You can **Mute/Unmute** or **Pause/Resume** at any time from the silent persistent Android notification or the Windows tray icon.

## Building From Source
- **Windows:** `powershell -ExecutionPolicy Bypass -File windows\build.ps1`
- **Android:** `powershell -ExecutionPolicy Bypass -File android\build.ps1`
