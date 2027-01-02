# Transactional edit examples (P0-B)

Argument files for the two-step transactional edit flow. Replace `projectPath`,
`planId` and `backupId` with your own paths/ids (placeholders below are anonymized).

```bash
# 1. Prepare a plan: operations are replayed on a private staging clone only.
#    Returns planId, baselineFingerprint, backupId/backupPath, expectedChangedFiles,
#    semanticChanges (model-level diff; available=false with reason for convert-only plans)
#    and compilation (when compile=true).
inovance-autoshop-mcp cli autoshop_prepare_edit @examples/transaction/prepare_edit.json

# 2. Apply the plan: lock -> baseline check -> replay -> compare with the plan ->
#    readback (+ native compile when compile=true) -> backup -> file-level commit.
#    Set "confirm": true when the plan reported requiresConfirm=true.
inovance-autoshop-mcp cli autoshop_apply_edit @examples/transaction/apply_edit.json

# 3. Optional rollback of an applied plan: restore every file from the pre-apply backup.
inovance-autoshop-mcp cli autoshop_restore_backup @examples/transaction/restore_backup.json

# 4. Discard an unapplied plan (backups are kept).
inovance-autoshop-mcp cli autoshop_cancel_edit @examples/transaction/apply_edit.json
```

Error codes to expect on failure: `CONFIRM_REQUIRED`, `PROJECT_LOCKED`, `PLAN_EXPIRED`,
`PLAN_STALE`, `PLAN_ALREADY_APPLIED`, `UNEXPECTED_SOURCE_MUTATION`, `VERIFICATION_FAILED`,
`APPLY_FAILED_ROLLED_BACK`, `APPLY_FAILED_ROLLBACK_FAILED`, `BACKUP_NOT_FOUND`, `BACKUP_MISMATCH`.

Declaration rules for project creation:

- `autoshop_create_project` (`writeMode=newProject`) only creates into a new or empty
  target; an existing project returns `OUTPUT_EXISTS` and writes nothing.
- `autoshop_build_project` (`writeMode=buildOutput`) rebuilding an existing target requires
  `confirm=true` by default (otherwise `CONFIRM_REQUIRED`; with worker env
  `AUTOSHOP_LEGACY_COMPAT=1` an omitted `confirm` is accepted for pre-PR #2 callers while an
  explicit `confirm=false` is still rejected); with `confirm=true` it backs up the existing
  project first and lists the replaced files under `overwrittenExistingProject`.
  For a `.hcpp` target the backup covers the archive file plus its `<stem>_project/` work
  directory, with the archive's directory recorded as the backup's `ProjectDir`, so
  `autoshop_restore_backup` called with the same `.hcpp` path restores the previous archive
  (the result also reports `overwrittenExistingProject.hcppArchive { path, beforeSha256,
  afterSha256, change }`).
