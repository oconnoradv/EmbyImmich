<p align="center">
  <img src="docs/images/EmbyImmichHeader.svg" alt="One-way Immich-to-Emby delivery: multicolor flower, photo transfer and green Emby receiver" width="190" height="72" />
</p>

# EmbyImmich

EmbyImmich is an Emby Server plugin for browsing Immich photo and video albums in Emby. The integration is **one-way and read-only**: it never changes Immich albums or originals.

## Choose how albums appear in Emby

| Mode | What it does |
| --- | --- |
| **Direct** | Streams originals from Immich and caches photo previews and video thumbnails in Emby. Original-media handoffs are administrator-only. |
| **Export** | Downloads managed copies to a dedicated folder for Emby to scan. Supports scheduled refresh and optional conversion of incompatible videos. |

Choose either or both modes per album. Normal refresh fills missing artwork for Direct photos and videos and Export videos without replacing custom artwork. Both libraries have distinct default covers.

**Authentication requirement:** Users sign in to Emby and must be authorized for the library. They do not need an Immich session or individual Immich credentials: only the Emby server uses the designated read-only API key. Direct is restricted to administrators; Export follows its configured Emby library permissions.

**Known Emby limitation (low concern on a trusted network):** Emby's native image API can serve cached artwork without sign-in to anyone who can reach the server. This also occurs with ordinary Emby libraries and is not specific to EmbyImmich or Immich authentication. Exposure of private artwork depends on server reachability; the same low concern should not be assumed on an untrusted or publicly accessible network.

## Install and set up

1. Stop Emby Server, copy `EmbyImmich.dll` into its `plugins` directory, then restart Emby.
2. In Immich, open **Account Settings > API Keys** and create a read-only key with `album.read`, `asset.read`, `asset.view` and `asset.download` permissions. Names may vary by Immich version; do not grant write permissions.
3. Unlock the plugin settings and save the Immich server URL (without `/api`) and API key. Use HTTPS where available.
4. Select albums and delivery modes. If using Export, choose a dedicated output directory writable by the Emby server and configure library access in Emby.
5. Follow the **Initial setup checklist**. Each section has embedded **Guidance** and field information notes; saving locks settings again.
6. Refresh each selected channel, or use **Refresh Both** to run Export and then Direct.

## Refresh, cleanup and support

- **Refresh:** Export and Direct report separate results. Cancelling keeps completed work; cancelling Export pauses its schedule until you resume. Manual Export asks before converting incompatible videos; scheduled Export skips them. Approved conversions run in the background using Emby's configured FFmpeg and replace only managed Export copies, never Immich originals.
- **Cleanup:** Disabling an album stops delivery and keeps its saved entry. Deleting an album removes its saved entry and managed Emby content after confirmation. **Reset Immich Libraries** preserves settings by default, with an explicit option to remove managed content and its saved selections. Modified and unmanaged files are protected.
- **Report an issue:** Choose **Report a problem** or **Request an enhancement** in Support and describe it. **Report this failure** beside a failed refresh includes sanitized failure context without requiring manual fields. Review the displayed issue, confirm the review, then choose **Open GitHub issue**. Additional details, copying and JSON downloads are optional. Long reports open a compact prefilled issue while preserving the full report locally. A reviewed direct link is available if a new tab does not appear or sign-in loses the draft. Keep the Emby page open: reviewed reports survive panel pauses, but not browser reloads. Sign in and submit on GitHub yourself; nothing uploads or submits automatically. Automatic diagnostics exclude keys, private URLs, local paths, album/asset names and raw logs. Review your own text for personal information before sharing.
- **About:** The link below the plugin version opens the [EmbyImmich GitHub repository](https://github.com/oconnoradv/EmbyImmich).

## Testing

### Live-server and accessibility checks

The following results are **user-reported** and do not establish complete scenario, browser or client coverage.

**Tested**

- Linux server with Windows 10 and 11 clients.
- Screen-reader testing completed.
- Thumbnails displayed correctly.

**Known testing caveat**

- **Firefox ([#1](https://github.com/oconnoradv/EmbyImmich/issues/1)):** One Export video stutters when Emby transcodes it below real time; the same video plays correctly in Edge. This does not establish a defect in the plugin-converted file.

### Automated checks

- **Release tests:** **372 passed**, covering real FFmpeg conversion, artwork membership, custom-artwork preservation, image persistence, Refresh Both, cancellation and conversion approval.
- **Browser harness:** Settings, failure-report privacy, keyboard focus, light/dark layouts, 320-CSS-pixel reflow, 200% text scaling, delivery branding and the About link passed. The original animations include reduced-motion support.

These checks are separate from the user-reported live and screen-reader testing. Image-persistence tests use Emby SDK stubs, not a live database round trip; the browser harness does not establish support for every browser or client.

Run the automated tests with the .NET 8 SDK:

```powershell
dotnet test tests\EmbyImmich.Tests\EmbyImmich.Tests.csproj -c Release
```

## Build

Build with the .NET 8 SDK:

```powershell
dotnet build src\EmbyImmich\EmbyImmich.csproj -c Release
```

The Release DLL is at `src\EmbyImmich\bin\Release\netstandard2.0\EmbyImmich.dll`.
