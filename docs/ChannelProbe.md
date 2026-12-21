# Synthetic channel probe

This separate, opt-in test plugin investigates Emby channel behavior. It does
not connect to Immich, read real libraries or replace EmbyImmich. Do not copy
it into a production server.

Build `tests\EmbyImmich.ChannelProbe\EmbyImmich.ChannelProbe.csproj` in Release
mode. Installing only its `EmbyImmich.ChannelProbe.dll` on a disposable test
server adds a channel called **Immich synthetic probe**. Existing Direct and
Export libraries are not changed. Installation and removal require restarting
Emby. Emby may retain synthetic channel entries and cached images after removal;
do not reset existing libraries to remove them.

The channel has two synthetic folders. Its callback returns **Synthetic Direct**
for an identified, enabled user and **Synthetic Export - administrators only**
for an identified, enabled administrator. Unidentified or disabled users receive
no callback items, except that an identity-less callback inside the explicit
probe refresh receives both **synthetic** folders. This exception is solely to
test Emby's importer and its cache; it must never be used for real media or an
administrator credential. Each folder contains two copies of the bundled Immich logo as
synthetic photos. The probe-only image endpoint allows local server requests and
serves only that bundled logo, never user content. The probe does not alter any
user or channel permissions; a test user must already be allowed to see the
channel. It contains no video. Its separate, administrator-only
`POST /EmbyImmichChannelProbe/Refresh` triggers an import of this synthetic
channel only; Emby's generic refresh-metadata action is not the same operation.
The server log records only the synthetic folder and callback role.

In the same Emby server and client, record results after an administrator opens
the probe and after a non-administrator opens it, then repeat in the opposite
order. Record whether each sees the expected folder labels, whether photos open
and a slideshow advances, and whether a second client behaves the same. If a
viewer sees the administrator-only synthetic folder, stop: the channel callback
is not an adequate isolation boundary. If the channel remains empty, record
that too; the synthetic refresh scope may not reach background callbacks.

These are synthetic callback rules, not existing library permissions. A passing
probe alone cannot establish authorization of real library items, media,
search, direct URLs, cached artwork, disabled accounts, or permission changes.
Do not enable real content until those independently pass on the target server.

## Test-Emby observations

On Emby Server 4.11.0.27, a targeted probe refresh called the root and both
folder callbacks without a user identity. The explicitly scoped synthetic import
populated both folders. A non-administrator with channel access then opened the
synthetic administrator-only folder and saw both photos. The callback's
per-user filtering therefore did not protect the imported channel items.

In Emby Web, selecting a synthetic photo opened a media details screen rather
than a photo viewer. After the local probe image endpoint was made available to
Emby's own media probe, playback returned `NoCompatibleStream`. This particular
probe did not establish working photo viewing or slideshows; it does not prove
that every possible channel implementation has the same limitation.

Keep real Direct and Export content in their existing libraries. Emby's native
cached-image exposure is a separate, unresolved issue.

## Native multi-root library probe

On Test-Emby 4.11.0.27, a temporary mixed-content library with two synthetic
locations both named `albums` appeared as one library with two indistinguishable
`albums` folders. Setting the indexed folder names to distinct Direct and
Export labels made them distinguishable and the labels survived an item
metadata refresh. Persistence across a full library scan or restart was not
verified.

The test library's synthetic JPEG and PNG files did not appear in the indexed
album folders after targeted item refreshes and media-update notifications.
Photo viewing, video playback, and non-administrator authorization were not
verified at that stage. A single native library also has one library-level
permission policy; independent Direct and Export permissions are not required.

The synthetic library, its indexed test folders, and its test files were
removed. Existing Direct and Export libraries were not removed or modified.
Do not migrate real content on the basis of this probe.

Version 0.2.0 of the separate test plugin added the administrator-only
`POST /EmbyImmichChannelProbe/ScanSyntheticGallery` endpoint. It runs Emby's
native child validation only when the specifically named disposable test
library is registered with the exact two synthetic paths under
`plugins/EmbyImmichGalleryProbe-b049ab7e`. It rejects missing or different
locations and symbolic links. The endpoint does not refresh the existing
Direct or Export libraries. Installing this separate test DLL and restarting
Emby is required before using it.

On Test-Emby the native child scan completed but still did not index the
synthetic photos. The production plugin's resolver intentionally recognizes
only configured delivery roots, not the probe's synthetic paths. Version 0.3.0
adds a test-only resolver limited to the exact synthetic library, directories,
and named synthetic photo and video files. It does not change the production
resolver or scan unrelated libraries.

With version 0.3.0, the targeted scan indexed both synthetic photos and both
synthetic videos under one library. Authenticated requests returned both
photos and videos; the browser decoded the photos and played the returned
videos. This checks media delivery, not the Emby Web player or production
Direct streaming. The two indexed root labels remained distinct after another
targeted child scan. A full library scan and restart were not tested.

The synthetic library and files were removed after the test, including two
orphaned album index entries. Both existing libraries remained present.
Restricted-user access to both branches, production migration, and
cached-image protection remain unverified. Gallery access is intended to
grant access to both Direct and Export, subject to Emby's library permissions;
this probe is not sufficient justification to migrate real content.

A subsequent synthetic test locked the two location names as `Direct` and
`Export`; they remained distinct after a recursive full metadata refresh of
the test library. A separate test added an Export path and removed an empty
placeholder path without changing the library identity; the targeted child
scan then indexed both synthetic photos. The temporary library, files and
orphaned album entries were removed. Persistence across an Emby restart,
production Direct playback and restricted-user access remain unverified.
