# Project image filtering and pre-selection checks

Agreed scope: current PC and SSH image lists; preserve the service-image group. Avoid any container/network probes while listing or typing a search query.

1. Default to a project-only filter with a checkbox to show all images. Use a portable project label for new builds; for old images use saved current/previous/repository references and bounded repository-name matching. The current image is always visible. Service images keep their existing collapsed group.
2. Add the same project label to local and remote generated recipes and load it using existing image metadata requests.
3. Before assigning an image, inspect its immutable ID, require Linux amd64, and run a bounded temporary container without network, host mounts or project credentials. Verify v8-runner starts, platform executables exist, and EDT is installed when source configuration requires it. Seed, profile, licenses and actual database preparation remain launch checks.
4. Show progress only during selection. On incompatibility display the missing component and leave the previous image unchanged. Distinguish an unavailable Docker/SSH check from incompatibility. Remove the temporary container on success, rejection and cancellation.
5. Verify filtering, service grouping, metadata parsing, error semantics, remote command construction and a real local image. Run relevant server/build/GUI regressions. Rebuild using build-release.ps1 and verify packaging/checksums. Do not stop an open GUI automatically or push.
