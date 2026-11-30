# Repeat SSH image storage estimate

- Keep cold-build estimate when installed components cannot be confirmed.
- For repeated build, inspect an existing image from the target repository; require Linux amd64, valid ID, size, matching platform/EDT labels, and saved server platform/EDT inputs. Estimate complete replacement output twice + whole context + changed seed twice + 2 GiB reserve. Do not subtract shared Docker cache totals, which overlap images.
- Budget offline system staging/build separately (5x bundle bytes); probe prepared system/base before final build preflight and exclude components genuinely skipped.
- Return estimate/mode for visible explanation, test cold/warm/mismatch/missing metadata/low disk and live read-only 192.168.1.43 check.
- Independent code review after implementation, fix findings, standard release/checksums. No automatic cleanup or full server build.
- Review corrections: use image-list full-ID size to cover containerd unpacked usage; seed reserve5x; preliminary system-bundle0 with definitive readiness gate; malformed hints use cold fallback. Verified real scenario30.11GiB fits31.1GiB;63 tests pass.
