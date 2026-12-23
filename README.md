<p align="center">
  <img src="docs/images/EmbyImmichHeader.svg" alt="One-way Immich-to-Emby delivery: multicolor flower, photo transfer and green Emby receiver" width="60%" />
</p>

# EmbyImmich

EmbyImmich lets you browse Immich photo and video albums in Emby. It is **one-way and read-only**: Immich albums and originals are never changed.

## Choose how albums appear in Emby

| Mode | What it does |
| --- | --- |
| **Direct** | Streams Immich originals; Emby caches photo previews and video thumbnails. |
| **Export** | Downloads managed copies to a dedicated folder for Emby to scan. Supports scheduled refresh and optional conversion of incompatible videos. |

Choose either or both modes per album under **Immich Gallery**. Refresh repairs missing previews and artwork without replacing custom artwork.

**Access:** Users need Emby access to Immich Gallery, covering both modes. Only the server uses the Immich key; configuration and refresh initiation are administrator-only. Direct original-media handoffs are server-loopback-only and revalidate administrator authorization and album/asset membership. The plugin does not change Emby user permissions. Cached images are an exception, described below.

> [!WARNING]
> **Emby cached-image exposure:** Emby's native image API can serve cached photos and artwork without sign-in to anyone who can reach the server. This also affects ordinary Emby libraries. An administrator must acknowledge this risk in Immich Albums before selecting albums or starting manual or scheduled refresh. Acknowledgment does not protect images or remove existing cached artwork.
>
> See the Emby discussions [Images don't require an API key](https://emby.media/community/topic/84893-images-dont-require-api_key/) and [Authentication for item images](https://emby.media/community/topic/120959-authentication-for-item-images/).

This exposure was confirmed on a test server. HTTPS or a standard reverse proxy does not fix it. A protective gateway would need verified authentication and item authorization, blocked direct server access, and client compatibility testing; simply requiring a token is insufficient. No verified gateway protection is supplied here. See [Emby's reverse-proxy guidance](https://emby.media/learn/articles/networking/routers/proxy/Network-Reverse-Proxy.html) and the backlog below.

## Install and set up

1. Stop Emby Server, copy `EmbyImmich.dll` into its `plugins` directory, then restart Emby.
2. In Immich, open **Account Settings > API Keys** and create a read-only key with `album.read`, `asset.read`, `asset.view` and `asset.download` permissions. Names may vary by Immich version; do not grant write permissions.
3. Unlock the plugin settings and save the Immich server URL (without `/api`) and API key. Use HTTPS where available.
4. Acknowledge the cached-image warning, then select albums and modes. For Export, choose a dedicated directory writable by Emby. Configure Immich Gallery access in Emby.
5. Save and follow the **Setup Checklist**. Use section **Guidance** and field help as needed; saving locks settings again.
6. Refresh each selected channel, or use **Refresh Both** to run Export and then Direct.

Export and Refresh Both are hidden until an Export output directory is saved;
the panel shows a setup notice. Direct refresh does not need this directory.

If prompted about legacy Direct/Export libraries, remove only their entries in **Emby Dashboard > Library** before refreshing. Do not delete their folders or media.

Personal accounts, browsing and Export remain disabled. Earlier preparation and credentials are retained unless reset; see [personal accounts](docs/PersonalAccounts.md).

## Refresh, cleanup and support

- **Refresh:** Each mode reports separately. Cancellation retains completed work; cancelling Export pauses its schedule until resumed. Manual conversion skips show green **Partial** unless other warnings occur; scheduled skips remain warnings. Approved conversions use Emby's FFmpeg and replace only managed Export copies. Playback, including Direct AVI, depends on Emby and client codec support.
- **Cleanup:** Disable keeps an album entry; Delete removes it and its managed content after confirmation. **Reset Immich Libraries** removes plugin-created library entries, clears paths/selections and disables scheduling while retaining connection settings and keys. **Factory Reset** also clears plugin settings and keys. Reset deletes local media only when separately selected; modified, unmanaged and shared content is protected. Check partial failures before retrying.
- **Support:** Choose **Report a problem**, **Request an enhancement**, or **Report this failure**. Review the draft, confirm, then **Open GitHub issue** and submit on GitHub. Nothing uploads or submits automatically. Automatic diagnostics omit secrets, private paths/names and raw logs; check your own text too. Optional downloads retain full reports. Use the draft link if a popup fails, and avoid reloading the Emby page until finished.

Reusing an Export directory after reset can make retained albums appear again
when Emby scans it. Select managed-content deletion during reset for a clean
rebuild; Immich originals are never deleted.

### Export manifest access failures

Export records managed files in `.embyimmich-manifest.json` in its output directory. **Do not delete the manifest to bypass an error:** it protects ownership tracking, including retained files after reset. Unreadable or invalid manifests are not treated as missing.

For an access-denied error:

1. Confirm the path is a dedicated Export directory, not Immich's originals.
2. Check read/write and parent-directory access for the actual Emby service account.
3. For containers, check the container-side path, mount writability and host permissions/ACLs.
4. Inspect the server exception and correct only the verified cause. Reset does not repair filesystem permissions.

Reconfigure paths and album selections after reset, and the server/key after Factory Reset. Missing storage is reported as skipped, not erased; ownership records and backups can remain. Never broadly change permissions on Immich originals.

## Uninstalling

> [!IMPORTANT]
> **Uninstalling does not remove libraries.** If you want them removed, run
> **Reset Immich Libraries** before uninstalling.

1. Finish or cancel active refresh and conversion work.
2. **Optional library removal:** In the plugin's **Immich Library Cleanup** section, run **Reset Immich Libraries** and check that cleanup succeeded. Leave **Also delete managed local export copies and Direct catalog metadata** unchecked to keep Export files.
3. In Emby **Dashboard > Advanced > Plugins > My Plugins**, open the Immich card's menu and choose **Uninstall**.
4. Restart Emby.

Already uninstalled? Remove **Immich Gallery** through Emby's Library settings;
do not choose media deletion if you want to keep Export files.

Settings and cached artwork may remain. Direct originals stop working after
uninstall and restart, but cached photos and thumbnails may still display.
Uninstalling or removing libraries is not secure image erasure.

## Enhancement backlog

Deferred work, not available features or release commitments. Personal content stays disabled until image protection and per-user isolation are verified.

| Enhancement | Tracking issue | Scope and prerequisite |
| --- | --- | --- |
| Authenticated cached-image access | [#4](https://github.com/oconnoradv/EmbyImmich/issues/4) | Native Emby improvements or the proposed [EmbyTransparentGateway](https://github.com/oconnoradv/EmbyTransparentGateway), using existing Emby authentication. Neither is verified today. |
| Personal accounts, views and libraries | [#5](https://github.com/oconnoradv/EmbyImmich/issues/5) | My Immich Photos, Albums/Timeline/Favorites, owner-only Direct/Export and sharing. Requires #4 and verified account isolation; never substitute another account's key. |
| Additional Export conversion inputs | [#3](https://github.com/oconnoradv/EmbyImmich/issues/3) | Validate WMV, FLV, TS and M2T with representative files, FFmpeg and client playback. |

## Testing

### Live-server and accessibility checks

**User-reported:** Linux server with Windows 10/11 clients, screen-reader testing and working thumbnails. This is not complete client or scenario coverage.

The v1.2.24 local preview was also verified for library cleanup and the missing
Export-directory notice.

### Known issues

| Issue | Tracking issue | Details |
| --- | --- | --- |
| Emby cached-image exposure without sign-in | [#4](https://github.com/oconnoradv/EmbyImmich/issues/4) | Cached Direct/Export images can remain accessible after uninstall. Library permissions and acknowledgment do not secure image endpoints; see the warning above. |
| Firefox Export video stutter | [#1](https://github.com/oconnoradv/EmbyImmich/issues/1) | One reported video stutters during below-real-time Emby transcoding but plays in Edge. A plugin-conversion defect is not established. |
| Emby home-page "non-concurrent collections" error | [#7 (closed reference)](https://github.com/oconnoradv/EmbyImmich/issues/7) | Observed in Emby's user-settings code on the 4.11.0.27 test server. A full container restart cleared it; an in-app restart did not. Trigger unknown; do not reset libraries to address it. |

### Automated checks

- **.NET tests:** FFmpeg conversion, artwork authorization/persistence, custom-artwork preservation, refresh, cancellation and conversion approval.
- **Browser harness:** Settings, report privacy, keyboard focus, light/dark themes, 320px reflow, 200% text scaling and reduced-motion behavior.

SDK stubs and browser harnesses do not replace live Emby database, client or screen-reader checks.

See [Pre-release checks](docs/ReleaseChecks.md) for CI coverage and required
manual host, accessibility, artifact, and release-evidence checks.

Run the automated tests with a supported .NET SDK (currently .NET 10):

```powershell
dotnet test tests\EmbyImmich.Tests\EmbyImmich.Tests.csproj -c Release
```

## Build

Build with a supported .NET SDK:

```powershell
dotnet build src\EmbyImmich\EmbyImmich.csproj -c Release
```

The Release DLL is at `src\EmbyImmich\bin\Release\netstandard2.0\EmbyImmich.dll`.
