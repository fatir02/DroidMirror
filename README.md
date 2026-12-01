# DroidMirror for Windows

DroidMirror adalah aplikasi Windows berbasis C#/.NET dan WPF untuk menampilkan serta mengendalikan layar Android. Proyek ini memakai ADB dan LibVLCSharp, tanpa Rust atau scrcpy.

## Mulai cepat

1. Siapkan Windows x64, .NET 9 Desktop Runtime, dan Android SDK Platform Tools (`adb.exe`). Untuk menjalankan dari source, instal .NET 9 SDK.
2. Aktifkan **USB debugging** di HP, sambungkan dengan kabel data, lalu setujui izin debugging yang muncul di HP.
3. Jalankan aplikasi, pilih HP di daftar kiri, dan klik **Start Mirror**. Jika perangkat tidak muncul, cek `adb devices`; status `unauthorized` berarti izin di HP belum disetujui.

Untuk membangun dan menjalankan dari source:

```powershell
git clone https://github.com/fatir02/DroidMirror.git
cd DroidMirror
dotnet restore
dotnet run -c Release
```

**Wi-Fi:** Pada Android 11+, gunakan **Connect Wi-Fi Device → Pair** dengan alamat, port pairing, dan kode dari menu *Wireless debugging* di HP. Sesudah pairing, gunakan **Connect** dengan alamat dan port koneksi perangkat. Kedua port itu dapat berbeda. Jika HP sudah tersambung melalui USB, **Switch to Wi-Fi** memakai `adb tcpip 5555`.

**Kontrol dan transfer:** Klik atau geser tampilan untuk tap atau swipe. Tarik file ke area video atau gunakan **Send files** untuk menyalinnya ke `Download/DroidMirror` di HP. **Clipboard On** menyinkronkan teks clipboard kedua perangkat. Panel kanan menampilkan notifikasi Android.

**Status saat ini:** Delay video dan respons sentuhan yang dilaporkan pengguna belum sepenuhnya terselesaikan. Drag and drop menyalin file ke folder Downloads di HP, bukan langsung ke aplikasi Android yang sedang dibuka. Audio dan pengetikan keyboard langsung belum tersedia.

---

## English documentation

A native C#/.NET WPF app for mirroring an Android phone inside a Windows window. It does not use Rust or scrcpy. ADB supplies the screen's H.264 stream and phone input; LibVLCSharp decodes the stream in the app.

## Requirements

- Windows x64 with the .NET 9 desktop runtime. The .NET 9 SDK is needed to build from source.
- Android SDK Platform Tools (`adb.exe`). DroidMirror checks the local Android SDK directory, `ANDROID_HOME`, `ANDROID_SDK_ROOT`, `PATH`, and the application folder. A custom path can be set in Settings.
- USB debugging enabled on the phone and the computer authorized. Wi-Fi debugging also works via the Connect dialog.

## Build and run

```powershell
dotnet restore
dotnet build -c Release
dotnet run -c Release
```

The executable is at `bin/Release/net9.0-windows/DroidMirror.exe`. To publish a Windows x64 folder, run:

```powershell
dotnet publish -c Release -r win-x64 --self-contained false -o publish
```

## Use

Select a device and click **Start Mirror**. Click or drag on the video to tap or swipe. The controls below the screen provide Back, Home, Recent Apps, and Power. The right panel shows the phone's current notifications and refreshes every four seconds; new entries also appear briefly inside the application.

Drag files or folders from Windows Explorer onto the mirrored phone, or click **Send files**. They are copied to `Download/DroidMirror` on Android. **Clipboard On** synchronizes text copied on either device while mirroring is active; click it to pause synchronization. With the mirrored phone focused, Ctrl+C and Ctrl+V send Android copy and paste key events. DroidMirror sends a small bundled Android bridge through ADB to handle text clipboard access; it does not install an APK.

The Connect Wi-Fi Device dialog supports manual ADB connection and Android 11+ pairing. For a USB phone, **Switch to Wi-Fi** runs `adb tcpip 5555` and connects to the phone's local IP.

## Limits

- The app streams video using Android's `screenrecord --output-format=h264` at up to 1200 pixels on the long edge over USB and 800 pixels over Wi-Fi, at 2 Mbps. Playback is set to 120 fps for high-refresh screens. The Windows renderer keeps the newest decoded frame and limits image copies to 60 fps. Codec support and remaining latency depend on the phone and network. Audio and typed keyboard input are not implemented.
- Clipboard synchronization handles text only. File drops copy into Android Downloads; they do not inject files into whichever phone app is open.
- Notification text comes from `adb shell dumpsys notification --noredact`. Availability and formatting vary between Android versions and manufacturers. Notifications are not stored by DroidMirror.
- LibVLCSharp and its native LibVLC runtime are included through NuGet; see their [VideoLAN source and license](https://github.com/videolan/libvlcsharp).
