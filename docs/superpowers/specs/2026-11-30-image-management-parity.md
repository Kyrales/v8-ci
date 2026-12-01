# Server image management parity — design

- Reuse SSH image cards for Current PC: same active badge, border/background, full ID, dates/size, action position. Keep the agreed local omissions: SSH, GitLab, Docker upgrade and server paths.
- Current PC stores one WorkingImage and PreviousImage per project/configuration in ~/.v8-ci/local-images.json. Profiles choose database/tests/licensing, not the selected image. YAML is not silently rewritten. Existing single unambiguous profile binding migrates to WorkingImage; divergent bindings require explicit selection.
- Existing images have “Использовать для CI”; selection verifies current Docker Engine, tag and ID and reserves resources. Reject selection/removal while the project or image is busy. Rollback verifies previous image still exists; when a tag was replaced, use its immutable ID.
- Build success selects the verified image as WorkingImage using the existing durable application checkpoint. Old profile-based pending checkpoints retain their existing recovery behavior. Native profiles and Sonar are never redirected.
- CLI --execution-image applies only to Docker executors for fresh run/validate/plan; initial staged runs freeze it in their snapshot. Continue/cleanup reject the override. Existing host policy and expected Engine/image identity checks remain effective.
- Current PC and SSH lists both have case-insensitive search by reference/ID, refresh, empty-filter feedback; filtering does not change selection and does not fetch Docker again. Current PC exposes registry editor, default local, using the same ImageRegistryEditor. Secondary images remain collapsed by default.
- No push; preserve unrelated changes. No Computer Use. Rebuild with ./build-release.ps1; do not stop an open GUI.
