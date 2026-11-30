# Repeat image storage review

Scope: replace fixed cold40GiB requirement only when server confirms installed Linux amd64 CI image with matching platform/EDT and saved platform/EDT inputs. Full fallback preserved for new/mismatching inputs or missing/malformed metadata.

Estimate: complete context + 2x existing image usage + 5x selected seed + 5x required offline system bundle +2GiB reserve. Includes full replacement even when cache is reused, and extra seed copy-up/validation costs. Does not count reclaimable shared cache as free disk.

Code review by Sol High repeat_storage_review found and fixed:
- GUI preliminary gate must not assume absent offline-system cache: lower-bound bundle0, definitive gate in BuildAsync after readiness probes.
- Docker containerd inspect.Size may be compressed-only: use matching full-ID image-list size and round up printed precision, maximum with inspect.Size; otherwise cold fallback. Primary evidence: https://github.com/moby/moby/commit/4f7f31e7b7c5296a066aae7d78b8aba4527361e0
- Seed reserve includes COPY/chmod copy-up plus validation rather than only twice seed.
- Invalid optional saved image references ignored, not fatal.

Tests: red build/repeat-storage-red.log; final63 tests build/repeat-storage-final-verified.log. Covers warm/cold, malformed metadata, missing image-list data, wrong architecture/runtime/EDT, low disk, system ready/missing gate before uploads. Earlier MB/GB display change included.

Live read-only192.168.1.43: selected base267591680bytes; required32331346692bytes (30.11GiB) versus31.1GiB free: passes. Log build/repeat-storage-live-reviewed.log. No server build or cleanup launched.

Release pending build/repeat-storage-release.log. These are conservative estimates, not a guarantee against concurrent disk consumption or unexpectedly different installer expansion.
- Final reviewer spot check2741f52: no new blocking findings; source review confirms Docker27/28 image-list metric includes packed+unpacked storage. Reviewer inspected logs but did not independently rerun live/tests.
- Standard release completed build/repeat-storage-release.log; all4 SHA256 match; packaging4/4 passed build/repeat-storage-packaging.log. No push.
