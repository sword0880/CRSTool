# Desktop Plugin Revocation

The Desktop plugin host reads `release/plugin-revocations.json` from the repository's `main` branch before loading plugin code and again before staging a plugin update.

## Schema

```json
{
  "schemaVersion": 1,
  "updatedAt": "2026-12-25T00:00:00Z",
  "revocations": [
    {
      "pluginId": "crs.xueqiu-watch",
      "version": "1.2.3",
      "tag": "plugin-xueqiu-watch-v1.2.3",
      "manifestSha256": "64-character SHA-256 hex digest of plugin.json",
      "reason": "Describe the security or integrity issue",
      "revokedAt": "2026-12-25T00:00:00Z"
    }
  ]
}
```

An empty `revocations` array is the normal state. Do not add a version-only entry. A revocation is bound to the exact plugin ID, semantic version, and SHA-256 of that release's `plugin.json`. The manifest's file map in turn binds the package contents.

## Emergency revocation procedure

1. Obtain the exact `plugin.json` from the affected published package.
2. Calculate its SHA-256 (for example, `Get-FileHash plugin.json -Algorithm SHA256`).
3. Add one entry with the registered plugin ID, exact X.Y.Z version, exact release tag, manifest SHA-256, reason, and UTC revocation time.
4. Update `updatedAt` and commit the feed to `main`.
5. Verify that the next Desktop startup downloads and validates the feed. The same feed is refreshed before any new plugin package is staged.

The Desktop caches the last validated feed under the user's shared plugin data directory, across Desktop host upgrades. When offline, it uses that last verified snapshot. If no verified snapshot has ever been obtained, plugin loading fails closed while the rest of Desktop remains available.

A revoked pending update is rejected at package verification. Startup and hot-swap verification check the same exact identity again; a revoked candidate cannot be committed as healthy. If a new revocation arrives while Desktop is running, the periodic update check and plugin catalog refresh also inspect the active package. The host removes its navigation pages, cancels plugin jobs, and attempts a bounded orderly stop and unload. If the plugin does not stop cleanly, Desktop marks restart-required and asks the user to restart WPF. Existing plugin data, logs, transaction journals, and recovery evidence are not deleted.

## Release verification

The plugin publish workflow independently reads the published GitHub Release, verifies the tag and release state, compares the expected asset inventory and GitHub SHA-256 digests, downloads every asset, and checks the downloaded bytes against both the local build output and `SHA256SUMS.txt`. Compatibility metadata is also validated after download.
