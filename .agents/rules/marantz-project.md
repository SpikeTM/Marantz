---
trigger: always_on
description: Project architecture, Marantz/Denon receiver protocol compatibility, and Microsoft Store MSIX publishing guide for Marantz Desktop Control.
---

# Marantz Desktop Control — Project Knowledge & Rules

## Overview

- **App:** Windows WPF desktop controller (`MarantzDesktopControl`, .NET 8 WPF) packaged for Microsoft Store via `MarantzDesktopControl.Package` (`.wapproj` / MSIX) and standalone Inno Setup (`build-installer.ps1`).
- **Store Identity:** `SpikeTM.MarantzDesktopControl` (Store Product ID `9PN49R9X5FM5`).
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

## Microsoft Store MSIX Publishing Workflow

### Headless CLI Build & Store Bundle (Preferred — no VS GUI needed)

- **MSBuild path:** `C:\Program Files\Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\MSBuild.exe`
- **Build WPF app (Release x86):**
  ```powershell
  & "C:\Program Files\Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\MSBuild.exe" .\MarantzDesktopControl\MarantzDesktopControl.csproj /p:Configuration=Release /p:Platform=x86 /v:minimal
  ```
- **Build Store `.msixupload` bundle** (after bumping `Version` in `MarantzDesktopControl.Package\Package.appxmanifest`):
  ```powershell
  & "C:\Program Files\Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\MSBuild.exe" .\MarantzDesktopControl.Package\MarantzDesktopControl.Package.wapproj /p:Configuration=Release /p:Platform=x86 /p:AppxBundle=Always /p:AppxBundlePlatforms=x86 /p:UapAppxPackageBuildMode=StoreUpload /v:minimal
  ```
- Output bundle lands in `MarantzDesktopControl.Package\AppPackages\MarantzDesktopControl.Package_<version>_x86_bundle.msixupload`.

### Visual Studio GUI Fallback

1. In Visual Studio **Solution Explorer**, right-click **`MarantzDesktopControl.Package`** (NOT `MarantzDesktopControl`) → **Publish** → **Create App Packages…** → **Microsoft Store**.
2. Set **Generate app bundle** to **Always** (avoid non-bundle `.msixupload` files, which conflict with bundle uploads in Partner Center).
3. In **Partner Center** → **Application overview** → **Product release** → **Start update** → **Packages**:
   - Upload the new `..._bundle.msixupload`, wait for validation, remove older package versions if desired, **Save**, and click **Submit for certification**.
   - Store product display name is **`Desktop Remote for Marantz AVR`** (updated in Submission 3 on 2026-12-27 per Policy 10.1.1.1).

## Workspace Conventions & CLI Build Verification

- **"project ki" / "ki" shorthand:** When the user asks to read or update the project "ki", read or update this file (`.agents/rules/marantz-project.md`) rather than looking for a KiCad project.
- **Tracked `obj/` directory:** `MarantzDesktopControl/obj/` is tracked in git. After any CLI `dotnet restore`/`dotnet build`, clean up temporary output folders and restore tracked `obj/` files (`git checkout -- MarantzDesktopControl/obj`) before reporting completion.
- **Offline CLI compile check (when NuGet online restore fails with `NU1301`):**
  ```powershell
  dotnet msbuild .\MarantzDesktopControl\MarantzDesktopControl.csproj /t:Restore /p:TargetFramework=net11.0-windows10.0.17763.0 /p:RuntimeIdentifiers= /p:WindowsSdkPackageVersion=10.0.17763.57 /p:RestoreSources="$env:USERPROFILE\.nuget\packages"
  dotnet build .\MarantzDesktopControl\MarantzDesktopControl.csproj -c Release --no-restore -p:TargetFramework=net11.0-windows10.0.17763.0 -p:RuntimeIdentifiers= -p:WindowsSdkPackageVersion=10.0.17763.57
  ```
  Remove the temporary `bin\Release\net11.0-windows10.0.17763.0` and `obj\Release\net11.0-windows10.0.17763.0` folders and restore `obj/` via `git checkout -- MarantzDesktopControl/obj` afterward.
