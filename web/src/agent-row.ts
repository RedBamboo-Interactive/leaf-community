export type AgentConnectionLabel =
  | "Connected"
  | "Off"
  | "Needs sign-in"
  | "Error"
  | "Waiting for the server host"
  | "Suspended by the server host"
  | "Suspended by the server's safety filter"
  | "Suspended: Leaf Discord membership required"

const suspensionLabels: Record<string, AgentConnectionLabel> = {
  host: "Suspended by the server host",
  filter: "Suspended by the server's safety filter",
  membership: "Suspended: Leaf Discord membership required",
}

export function agentConnectionLabel(enabled: boolean, credentialConfigured: boolean, status: string, suspendedBy?: string | null): AgentConnectionLabel {
  const normalized = status.trim().toLowerCase()
  // A suspension only the server host can lift keeps the Agent off; say who holds it.
  if (normalized === "suspended" && suspendedBy && suspensionLabels[suspendedBy]) return suspensionLabels[suspendedBy]
  if (!enabled) return "Off"
  if (normalized.includes("error") || normalized.includes("fail")) return "Error"
  if (!credentialConfigured) return "Needs sign-in"
  if (normalized === "active" || normalized === "connected") return "Connected"
  if (normalized === "pending approval" || normalized === "pending") return "Waiting for the server host"
  return "Off"
}

export function isRelaySuspension(label: AgentConnectionLabel): boolean {
  return label.startsWith("Suspended")
}

export type AvatarNotice = { tone: "notice" | "error"; text: string }

/** What the Agent row says about its public avatar, if anything. */
export function avatarNotice(status: string, reason?: string | null): AvatarNotice | null {
  if (reason === "outfit_nsfw_custom" && status !== "failed")
    return { tone: "notice", text: "The current outfit is marked nsfw, so it is not shared. Discord shows your custom image instead." }
  if (status === "failed" && reason?.startsWith("custom_avatar"))
    return { tone: "error", text: `The custom image could not be published (${reason}). Discord keeps the previous avatar.` }
  if (reason === "outfit_nsfw") return status === "failed"
    ? { tone: "error", text: "The current outfit is marked nsfw, so it is not shared, and there is no Agent avatar to show instead. Discord keeps the previous avatar." }
    : { tone: "notice", text: "The current outfit is marked nsfw, so it is not shared. Discord shows the Agent avatar instead." }
  if (status === "failed") return { tone: "error", text: `Avatar sync failed: ${reason ?? "unexpected_error"}.` }
  return null
}

export function customRelayBadge(overrideActive: boolean): string | null {
  return overrideActive ? "Custom relay" : null
}

/**
 * Removes the custom image. Under the Custom image source there would be nothing left to publish and the
 * save would be refused, so the source goes back to the Agent avatar; under Current outfit only the
 * optional nsfw stand-in is cleared.
 */
export function removeCustomAvatar<T extends { avatarSource: string; customAvatarAsset?: string | null }>(agent: T): T {
  return { ...agent, customAvatarAsset: "", avatarSource: agent.avatarSource === "custom" ? "agent-avatar" : agent.avatarSource }
}

/** The preview URL of a custom image saved as an Asset id or chosen as a /api/assets/… URL. */
export function customAvatarPreview(value?: string | null): string | null {
  const trimmed = value?.trim()
  if (!trimmed) return null
  let id = trimmed
  if (trimmed.startsWith("/api/assets/")) {
    try { id = decodeURIComponent(trimmed.slice("/api/assets/".length)) } catch { return null }
  }
  // As the server reads it: one decoded name, without separator, drive or parent segment.
  return !id || /[\/\\:]/.test(id) || id.includes("..") ? null : `/api/assets/${encodeURIComponent(id)}`
}
