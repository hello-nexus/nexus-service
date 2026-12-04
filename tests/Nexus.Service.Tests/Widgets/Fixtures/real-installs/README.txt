Real prior install state used by the app source migration tests.

mac-2026-10/apps: copy of a real macOS "Application Support/Nexus/apps" tree (backup dated 2026-10), manifests verbatim,
widget bundles and assets replaced by stubs. aquarium 1.0.0 is a pre-standalone copy (preinstalled flag), avatar is a
developer copy (index.tsx, source map, key sidecar present), hyte.account and ibuypower.control are unlisted first-party
apps (listed:false) with a hand-copied store/ folder.

store-current: manifests verbatim from the app repos (nexus-app-aquarium, nexus-app-hyte, nexus-app-ibuypower) as the
Marketplace ships them today, widget stubbed.

T1 (C:\ProgramData\Nexus, read 2026-12-02): apps/ is empty; apps-wingman/ holds local.wingman.cpu-load,
local.wingman.sensor-monitor, local.wingman.serie-a-scores (a branch build, never on main). The development Mac has no
apps/ folder.
