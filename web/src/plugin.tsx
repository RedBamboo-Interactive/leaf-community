import type { LeafAppPlugin } from "@redbamboo/utility"
import { BugReportNotices } from "./BugReportCards"
import { PublicNovaSettingsPanel } from "./PublicNovaSettingsPanel"

export const frontendExtensions = { "bug-reports": BugReportNotices }

export const plugin: LeafAppPlugin = {
  id: "leaf-commons",
  settingsPanel: { Component: PublicNovaSettingsPanel },
  extensions: frontendExtensions,
}
