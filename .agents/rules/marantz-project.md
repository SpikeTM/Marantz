---
trigger: always_on
description: Project architecture, Marantz/Denon receiver protocol compatibility, and Microsoft Store MSIX publishing guide for Marantz Desktop Control.
---

# Marantz Desktop Control — Project Knowledge & Rules

## Overview

- **App:** Windows WPF desktop controller (`MarantzDesktopControl`, .NET 8 WPF) packaged for Microsoft Store via `MarantzDesktopControl.Package` (`.wapproj` / MSIX) and standalone Inno Setup (`build-installer.ps1`).
- **Store Display Name:** `Desktop Remote for Marantz AVR` (unofficial third-party controller; updated per Policy 10.1.1.1).
- **Store Identity:** `SpikeTM.MarantzDesktopControl` (Store Product ID `9PN49R9X5FM5`, v2.0.1.0 live in Store 2026-12-31 with Cinema 30 hero screenshot, in-app Store rating button & post-5-sessions review banner; Submission 7 Denon & HEOS search/description optimization submitted 2027-01-02; stays under Individual Partner Center account / Schedule C with finalized 2026 tax workbook in local gitignored `Tax/`).
- **Solution:** `Marantz.slnx`.

## Marantz / Denon Receiver Protocol Compatibility

Always preserve compatibility across **both** receiver generations:

1. **Pre-2016 models (e.g., SR5010):**
   - Plain HTTP on **port `80`** (`http://<ip>/goform/formMainZone_MainZoneXml.xml`, `MainZone/index.put.asp`, `goform/formNetAudio_StatusXml.xml`).
2. **2016+ HEOS-era models (e.g., NR1510, NR1710, SR5012+, Cinema series):**
   - Plain HTTP XML control API on **port `8080`** (`http://<ip>:8080/`).
   - Port `80` often redirects to **`https://<ip>:10443/`** using an embedded **self-signed TLS certificate**.
   - `SocketsHttpHandler` in `MarantzReceiverClient` and `SsdpDiscoveryService` **must** accept self-signed LAN certificates (`RemoteCertificateValidationCallback = static (_, _, _, _) => true`) and allow redirects, otherwise .NET throws `"The SSL connection could not be established"`.
   - `MarantzReceiverClient` probes `http://<ip>:8080/`, `http://<ip>/`, and `https://<ip>:10443/` in parallel and latches onto the first endpoint returning valid Marantz/Denon XML.
   - `GetZoneStatusAsync` falls back to `goform/formMainZone_MainZoneXmlStatusLite.xml` for Main Zone if `formMainZone_MainZoneXml.xml` returns an HTTP error.
3. **Single-Zone & HEOS Resilience:**
   - Models like the NR1510 (5.2ch) do not have Zone 2, and HEOS receivers often do not expose legacy `goform/formNetAudio_StatusXml.xml`.
   - In `MainWindow.xaml.cs`, **Zone 2** and **NetAudio** polling/discovery calls must remain wrapped in independent `try/catch` blocks so Main Zone status and controls never fail when optional endpoints return 403/404.
4. **Streaming, NetAudio & UPnP Rules:**
   - **Pre-2016 NetAudio (`NetAudio/index.put.asp`):** Must send **literal `/`** (NOT `%2F`), use `PooledConnectionLifetime = TimeSpan.Zero` to avoid stale keep-alive sockets, select services via `formiPhoneAppDirect.xml?SIPANDORA` + `PutZone_InputFunction/PANDORA`, batch cursor moves + `osThreadSleep/50` + `CurEnter` in one POST, and use direct transport commands `NS9A`–`NS9E`.
   - **2016+ HEOS CLI (`HeosClient`, TCP port `1255`):** Powers native TuneIn, Pandora, HEOS Favorites, transport, and `image_url` album art on HEOS models.
   - **Free Internet Radio (`RadioBrowserUpnpService`):** On pre-2016 models (where vTuner is retired), streams HTTP MP3/AAC stations from Radio Browser via UPnP `AVTransport` SOAP (`DLNA.ORG_PN=MP3;DLNA.ORG_OP=01;DLNA.ORG_CI=0`) and persists saved Favorites in `%LocalAppData%\MarantzDesktopControl\radio-favorites.json`.
   - **Album Art:** Uses receiver `NetAudio/art.asp-jpg` (Pandora) or HEOS `image_url`, falling back to iTunes Search 600×600 artwork (skipping `art.asp-jpg` for DLNA `Media Server` and ignoring generic source names like `AirPlay`).
   - **Dynamic Input Discovery:** Reads `<InputFuncList>`, `<RenameSource>`, and `<SourceDelete>` from `formMainZone_MainZoneXmlStatus.xml` so each user sees their receiver's exact enabled/renamed inputs.

## UI & Safety Architecture (v2.0.0.0)

- **Cinema 30 Flagship Faceplate:** 3-panel top faceplate with sculpted diamond-textured side wings (Power & Mute), vertical warm-champagne ambient edge glow, `152×152` circular OLED porthole, and `164×164` Input & Volume knobs with illuminated gold LED perimeter arcs.
- **Speaker-Safe Knobs:** Volume knob uses debounced direct `PutMasterVolumeSet/<dB>` (1 dB/step, `+6.0 dB` upward gesture cap, `0.0 dB` hard max) instead of queued relative steps; clears WPF animation clocks (`BeginAnimation(..., null)`) during live drag/scroll.
- **Startup Sync:** Defer `_pollTimer.Start()` until after `LoadProfilesAsync()` finishes and use `_refreshGeneration` + `force: true` on explicit Connect/Refresh so background polls never drop initial status rendering.

## Microsoft Store MSIX Publishing Workflow

### Headless CLI Build & Store Bundle (Preferred — no VS GUI needed)

- **MSBuild path:** `C:\Program Files\Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\MSBuild.exe`
- **Build WPF app (Release x86):**
  ```powershell
  & "C:\Program Files\Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\MSBuild.exe" .\MarantzDesktopControl\MarantzDesktopControl.csproj /p:Configuration=Release /p:Platform=x86 /v:minimal
  ```
- **Build Store `.msixupload` bundle** (after bumping `Version` in both `MarantzDesktopControl.Package\Package.appxmanifest` and `MarantzDesktopControl\MarantzDesktopControl.csproj`; ensure `Package.StoreAssociation.xml` includes `<ReservedName>Desktop Remote for Marantz AVR</ReservedName>` to avoid `APPX1607`). **Always clean `MarantzDesktopControl.Package\bin`, `obj`, and `BundleArtifacts` and pass `/restore`** so stale inner `.msix` files from earlier builds never get swept into the bundle and trigger a Partner Center duplicate package full name error:
  ```powershell
  Remove-Item -Recurse -Force .\MarantzDesktopControl.Package\bin, .\MarantzDesktopControl.Package\obj, .\MarantzDesktopControl.Package\BundleArtifacts -ErrorAction SilentlyContinue
  & "C:\Program Files\Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\MSBuild.exe" .\MarantzDesktopControl.Package\MarantzDesktopControl.Package.wapproj /restore /p:Configuration=Release /p:Platform=x86 /p:AppxBundle=Always /p:AppxBundlePlatforms=x86 /p:UapAppxPackageBuildMode=StoreUpload /v:minimal
  ```
- Output bundle lands in `MarantzDesktopControl.Package\AppPackages\MarantzDesktopControl.Package_<version>_x86_bundle.msixupload`.
- **Launching WPF GUI from agent shell:** Use `Start-Process -FilePath "...\MarantzDesktopControl.exe" -Wait` with `IsDaemon: true` so the shell exit does not terminate the desktop window.

### Visual Studio GUI Fallback

1. In Visual Studio **Solution Explorer**, right-click **`MarantzDesktopControl.Package`** (NOT `MarantzDesktopControl`) → **Publish** → **Create App Packages…** → **Microsoft Store**.
2. Set **Generate app bundle** to **Always** (avoid non-bundle `.msixupload` files, which conflict with bundle uploads in Partner Center).
3. In **Partner Center** → **Application overview** → **Product release** → **Start update** → **Packages**:
   - Upload the new `..._bundle.msixupload`, wait for validation, remove older package versions if desired, **Save**, and click **Submit for certification**.
   - Store product display name is **`Desktop Remote for Marantz AVR`** (updated in Submission 3 on 2026-12-27 per Policy 10.1.1.1).

## Planned for Next Release (v2.1.0.0)

- **In-App Microsoft Store Update Notification:** Check `StoreContext.GetAppAndOptionalStorePackageUpdatesAsync()` on startup (initialized via `WinRT.Interop.InitializeWithWindow.Initialize`) and display a subtle champagne-gold **"Update available — Install now"** banner (using `RequestDownloadAndInstallStorePackageUpdatesAsync` with `ms-windows-store://pdp/?ProductId=9PN49R9X5FM5` fallback) for users who disabled automatic Store updates.

## Workspace Conventions & CLI Build Verification

- **"project ki" / "ki" shorthand:** When the user asks to read or update the project "ki", read or update this file (`.agents/rules/marantz-project.md`) rather than looking for a KiCad project.
- **Local `Tax/` & build artifacts:** `.gitignore` ignores `.vs/`, `bin/`, `obj/`, `AppPackages/`, `BundleArtifacts/`, `*.cache`, and `Tax/` — never stage or commit personal tax spreadsheets or build outputs to GitHub.
- **Offline CLI compile check (when NuGet online restore fails with `NU1301`):**
  ```powershell
  dotnet msbuild .\MarantzDesktopControl\MarantzDesktopControl.csproj /t:Restore /p:TargetFramework=net11.0-windows10.0.17763.0 /p:RuntimeIdentifiers= /p:WindowsSdkPackageVersion=10.0.17763.57 /p:RestoreSources="$env:USERPROFILE\.nuget\packages"
  dotnet build .\MarantzDesktopControl\MarantzDesktopControl.csproj -c Release --no-restore -p:TargetFramework=net11.0-windows10.0.17763.0 -p:RuntimeIdentifiers= -p:WindowsSdkPackageVersion=10.0.17763.57
  ```
  Remove the temporary `bin\Release\net11.0-windows10.0.17763.0` and `obj\Release\net11.0-windows10.0.17763.0` folders and restore `obj/` via `git checkout -- MarantzDesktopControl/obj` afterward.
