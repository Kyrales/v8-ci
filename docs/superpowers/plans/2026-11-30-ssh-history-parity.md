# SSH History Parity Implementation Plan

> Execute inline using superpowers:executing-plans.

**Goal:** Adapt direct SSH history to the existing local history presentation.
**Architecture:** Extend bounded server listing with optional state summary; replace direct history table with list/details; retain submission identity for result navigation. Bound history layout through the shell and router. Reuse the connected state for navigation dots.
**Tech Stack:** WPF, C#, embedded Python SSH reader.
**Spec:** docs/superpowers/specs/2026-11-30-ssh-history-parity.md

- [x] Test summary metadata, selection/navigation, bounded list layout and connection indicators.
- [x] Read optional run summary and persist chosen image identity on new submissions.
- [x] Adapt direct history UI, filters, details and copying, keep background refresh selection stable.
- [x] Run relevant tests and independent review; fix findings.
- [x] Commit owned files; build standard release and verify hashes/packaging when GUI is closed.


