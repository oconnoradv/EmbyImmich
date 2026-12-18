# EmbyImmich

> **Planning stub:** This project is not implemented. Capabilities and
> compatibility described below are goals, not available features.

EmbyImmich is a proposed Emby Server plugin that lets Emby display photos and
videos organized in Immich. Immich remains the source of truth: the plugin
only reads from Immich and never creates, changes, or deletes Immich assets,
albums, metadata, or other resources. Synchronization is one-way:
**Immich -> Emby**.

The design uses [EmbyTuneIn](https://github.com/oconnoradv/EmbyTuneIn), and
especially its
[enhanced prerelease](https://github.com/oconnoradv/EmbyTuneIn/tree/v1.2.10-music-refresh-resilience-rc.5.13),
as a model for the Emby plugin structure, control panel, configurable
browsing, refresh controls, and operational diagnostics. It does not assume
that TuneIn's audio-channel or experimental import behavior works unchanged
for photos.

## Intended delivery modes

Administrators should be able to choose either or both modes:

1. **Serve through Emby:** Browse Immich albums in an Emby channel and display
   photos or play videos through Emby. The Emby server retrieves media from
   Immich; clients do not need Immich credentials. Persistent full-size media
   copies are not required, although bounded caches may be used.
2. **Generate Emby media folders:** Create a plugin-managed folder tree from
   selected Immich albums for Emby to scan as photo and video libraries. The
   initial proposed strategy is to download copies to a designated output
   location; this requires disk space but no shared access to Immich's
   filesystem. Shared-storage links are a possible later optimization and
   require separate platform, permissions, and container-path validation.

In both modes, Immich organization drives the Emby view. Emby-side changes do
not update Immich. Copies are derived output, not a backup or replacement for
Immich's originals and database.

## Scope and terminology

- Start with albums accessible to a dedicated Immich account, including
  albums shared with that account, with administrator-selected inclusion.
- Immich albums are curated collections. Immich external libraries are a
  different concept: the
  [external libraries API](https://api.immich.app/endpoints/libraries/getAllLibraries)
  is admin-only. Do not require admin access for the album-first release.
  Explore external libraries and timeline or folder views separately.
- Support photos and videos, album artwork, capture dates, and stable asset and
  album identifiers. An asset may appear in multiple albums.
- Do not promise that Immich edits, album sort order, favorites, people, tags,
  permissions, or other metadata will automatically map to Emby. Define and
  test the mapping explicitly. No Immich editing or two-way sync is planned.

## Implementation plan

### 1. Validate the Emby integration

- Build a minimal channel with an album, a photo, and a video. Verify image
  display, slideshow navigation, and video playback in the target Emby server
  and clients. Emby's
  [channel media types](https://dev.emby.media/reference/pluginapi/MediaBrowser.Model.Channels.ChannelMediaType.html)
  include Photo, but client behavior must be confirmed.
- Independently verify how Emby scans generated photo and video folders,
  including mixed-media albums, refresh behavior, and whether separate photo
  and video library roots are needed.
- If channel photos do not provide the desired experience, investigate a
  native photo-library integration before choosing a final architecture.
  Record supported server, SDK, and client versions from actual tests.

### 2. Establish read-only Immich access

- Add an Immich API client configured with a server URL and a dedicated
  read-only API key with the minimum permissions required for the selected
  features. Include a connection and permissions test.
- Use supported Immich APIs for albums, assets, thumbnails, and video; respect
  API version differences, pagination where supported, cancellation, bounded
  concurrency, and actionable error reporting. Never invoke write endpoints.
- Treat the account's accessible assets as the maximum visibility boundary.
  Administrators must explicitly decide which albums and Emby users may access
  them. A shared Immich account does not reproduce per-user Immich permissions.

### 3. Serve content through Emby

- Provide album and asset browsing using stable IDs, thumbnails, and useful
  metadata. Fetch image and video content server-side without exposing Immich
  credentials to clients or logs.
- Validate access on every media request. Test content types, large images,
  format compatibility, edited versus original assets, HTTP range requests,
  and video seeking. Keep proxy targets constrained to the configured server.
- Keep media caches bounded and define expiry and failure behavior. Surface
  authentication and server failures rather than reporting empty albums.

### 4. Generate and maintain media folders

- Let the administrator select albums, an output root, and the media types to
  publish. Produce an Emby-compatible layout after validating actual scanning
  behavior; use stable IDs or a manifest to handle duplicate names and assets
  in multiple albums. Sanitize names and confine all writes to the output root.
- Download to temporary files and publish completed files atomically where
  supported. Track managed files separately from user files. Plan for storage
  usage, interrupted transfers, renames, and media-format compatibility.
- Reconcile against a **complete successful** Immich inventory only. On
  partial results or errors, retain existing output and report the failure.
  Provide a preview and explicit administrator control before removing
  plugin-managed output; never remove unrelated files or Immich originals.
- Trigger or document an Emby library refresh after successful changes, once
  supported behavior is verified. Explain that generated output can lag Immich.

### 5. Administration and refresh

- Follow TuneIn's control-panel patterns for setup guidance, album selection,
  save and connection validation, manual refresh, status, and sanitized
  diagnostics. Opening settings or browsing the root must not start a full
  library crawl.
- Add scheduled refresh after manual refresh and recovery are reliable.
  Preserve the last successful state during interruptions, rate limits, and
  partial failures. Avoid copying TuneIn's experimental staged-import machinery
  without independently proving it is appropriate.
- Protect API credentials in configuration and diagnostic output; use HTTPS
  where appropriate. Document filesystem permissions and Emby access controls.

### 6. Testing and release

- Add mocked API tests covering read-only requests, permissions, large albums,
  duplicate names, assets in multiple albums, pagination, cancellation,
  failures, and interrupted refreshes.
- Test media proxy authorization, range requests, safe paths, manifest
  reconciliation, and protection of unrelated files. Test both delivery modes
  with a real Immich server and representative Emby clients, including
  slideshow and video playback.
- Document installation, configuration, output storage, limitations, supported
  versions, upgrade and rollback. Release only after the actual integration is
  verified; this README is not a claim of compatibility.

## References

- [EmbyTuneIn](https://github.com/oconnoradv/EmbyTuneIn)
- [Immich API documentation](https://api.immich.app/endpoints)
- [Immich album listing](https://api.immich.app/endpoints/albums/getAllAlbums)
- [Emby channel item API](https://dev.emby.media/reference/pluginapi/MediaBrowser.Controller.Channels.ChannelItemInfo.html)
