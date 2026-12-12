# RWND for XBOX (unofficial)

An unofficial, community-made UWP (.NET 9) port of the launcher's account and download features, packaged as an `.msix` for Xbox Dev Mode. It is not made or supported by RWND; see the disclaimers in the [main README](../README.md).
It has no in-game features yet.

| Desktop launcher | Xbox port |
|---|---|
| `account_client.cpp` Discord pickup sign-in | Same flow; the console browser opens and the app polls `auth/launcher/pickup` |
| `account_client.cpp` loopback sign-in (Steam, older Discord) | `WebAuthenticationBroker`, which catches the `127.0.0.1` redirect |
| `credential_store.cpp` | `PasswordVault` |
| `steam_download.cpp` running `DepotDownloader.exe` | `SteamGame.cs` on SteamKit2, in-process (UWP can't start other executables) |

## Build (Windows PC)

1. Install Visual Studio 2022 17.12 or later with the **Windows application development** workload and the **Universal Windows Platform tools** option, plus Windows SDK 10.0.26100.
2. Make a signing certificate. Its subject must match `Publisher` in `Package.appxmanifest`:
   ```powershell
   $c = New-SelfSignedCertificate -Type Custom -Subject "CN=stevennuggets" -KeyUsage DigitalSignature `
        -CertStoreLocation Cert:\CurrentUser\My -TextExtension @("2.5.29.37={text}1.3.6.1.5.5.7.3.3","2.5.29.19={text}")
   Export-PfxCertificate -Cert $c -FilePath RwndXbox.pfx -Password (Read-Host -AsSecureString)
   ```
3. Build the package:
   ```powershell
   dotnet publish xbox\RwndXbox.csproj -c Release -p:Platform=x64 -p:GenerateAppxPackageOnBuild=true `
     -p:PackageCertificateKeyFile=RwndXbox.pfx -p:PackageCertificatePassword=<password>
   ```
   The `.msix` ends up under `xbox\AppPackages\`. You can also right-click the project in Visual Studio and choose **Package and Publish > Create App Packages > Sideloading**.

## Install on the Xbox

1. Open Dev Home on the console and turn on **Remote Access**.
2. Go to `https://<xbox-ip>:11443` from your PC, choose **Add**, and upload the `.msix` along with its dependencies (`Microsoft.VCLibs.x64.14.00.Desktop` if Device Portal asks).
3. In Dev Home, select the app, choose **View details**, and set **App type** to **Game**. Apps get about 1 GB of memory, games get more.

## Notes

- The game is downloaded into the app's local folder (`LocalState\Game`) and needs about 64 GB free there. Keep the app open until the download finishes. If it stops, start again and it resumes; chunks already on disk are checked and kept.
- Only the full download is supported. The desktop launcher's smaller texture sizes are left out.
- RWND sign-in always uses `https://rwnd.gg/api/`. The desktop launcher's live settings file is not part of this repo.
