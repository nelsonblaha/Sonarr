# Native offline disk controls

Maintained in `nelsonblaha/Sonarr`, branch `yandell/offline-library`.
The detail-page integration is deliberately small; the shared component uses the
existing React/FieldSet/Button implementation. The backend remains the backup
service at https://backups.blaha.io, title-scoped and authenticated with the
existing blaha.io administrator session. No Arr API key is sent to this service
or stored in this component.

Selection creates a data-only request. Only a verified readback and clean release
produce a disk-location receipt. Storage retains the online copy; restore never
overwrites conflicting files. The existing faults dashboard requests disk swaps.

Nelnet maintains upstream merges on the regular update schedule. Build the frozen
upstream lock with lifecycle scripts disabled, then build the frontend and overlay
`_output/UI` on the exact matching LSIO application image. Preserve the native
controls and test login, selection, stale revision, queued state and verified restore
before publishing a new image. GitOps records the fork commit and image digest.
