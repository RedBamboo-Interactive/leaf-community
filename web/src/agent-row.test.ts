import assert from "node:assert/strict"
import test from "node:test"
import { agentConnectionLabel, avatarNotice, customAvatarPreview, customRelayBadge, isRelaySuspension, removeCustomAvatar } from "./agent-row.ts"

test("projects connector state into person-facing labels", () => {
  assert.equal(agentConnectionLabel(true, true, "active"), "Connected")
  assert.equal(agentConnectionLabel(false, true, "active"), "Off")
  assert.equal(agentConnectionLabel(true, false, "disconnected"), "Needs sign-in")
  assert.equal(agentConnectionLabel(true, false, "avatar_sync_failed"), "Error")
})

test("a pending Envoy waits for the server host", () => {
  assert.equal(agentConnectionLabel(true, true, "pending approval"), "Waiting for the server host")
  assert.equal(agentConnectionLabel(false, true, "pending approval"), "Off")
})

test("a suspension the owner cannot lift names who holds it, even while switched off", () => {
  assert.equal(agentConnectionLabel(false, true, "suspended", "host"), "Suspended by the server host")
  assert.equal(agentConnectionLabel(false, true, "suspended", "filter"), "Suspended by the server's safety filter")
  assert.equal(agentConnectionLabel(false, true, "suspended", "membership"), "Suspended: Leaf Discord membership required")
  assert.ok(isRelaySuspension(agentConnectionLabel(false, true, "suspended", "host")))
})

test("the owner's own switch-off is just off", () => {
  assert.equal(agentConnectionLabel(false, true, "suspended", "owner"), "Off")
  assert.equal(agentConnectionLabel(false, true, "suspended", null), "Off")
  assert.equal(isRelaySuspension("Off"), false)
})

test("an nsfw outfit says why the Agent avatar shows, or why nothing changed", () => {
  assert.equal(avatarNotice("synced", "outfit_nsfw")?.tone, "notice")
  assert.equal(avatarNotice("current", "outfit_nsfw")?.tone, "notice")
  assert.match(avatarNotice("current", "outfit_nsfw")!.text, /Agent avatar instead/)
  assert.equal(avatarNotice("failed", "outfit_nsfw")?.tone, "error")
  assert.match(avatarNotice("failed", "outfit_nsfw")!.text, /keeps the previous avatar/)
  assert.deepEqual(avatarNotice("failed", "outfit_not_selected"), { tone: "error", text: "Avatar sync failed: outfit_not_selected." })
  assert.equal(avatarNotice("synced", null), null)
})

test("only an active override gets a neutral custom-relay marker", () => {
  assert.equal(customRelayBadge(false), null)
  assert.equal(customRelayBadge(true), "Custom relay")
})

test("a custom image standing in for an nsfw outfit says so, and its failures keep the previous avatar", () => {
  assert.equal(avatarNotice("synced", "outfit_nsfw_custom")?.tone, "notice")
  assert.match(avatarNotice("current", "outfit_nsfw_custom")!.text, /custom image instead/)
  for (const reason of ["custom_avatar_missing", "custom_avatar_asset_not_found", "custom_avatar_asset_not_image"]) {
    const notice = avatarNotice("failed", reason)
    assert.equal(notice?.tone, "error")
    assert.ok(notice!.text.includes(`(${reason})`), notice!.text)
    assert.match(notice!.text, /keeps the previous avatar/)
  }
})

test("a custom image previews from its Asset id or its /api/assets URL only", () => {
  assert.equal(customAvatarPreview("5d0e4f1a.png"), "/api/assets/5d0e4f1a.png")
  assert.equal(customAvatarPreview(" /api/assets/5d0e4f1a.png "), "/api/assets/5d0e4f1a.png")
  assert.equal(customAvatarPreview("https://example.com/me.png"), null)
  assert.equal(customAvatarPreview("..\\secret.png"), null)
  assert.equal(customAvatarPreview("/api/assets/..%2F..%2Fx"), null)
  assert.equal(customAvatarPreview("/api/assets/a/../../x"), null)
  assert.equal(customAvatarPreview("/api/assets/C%3A%5Cx.png"), null)
  assert.equal(customAvatarPreview("/api/assets/%E0%A4%A"), null)
  assert.equal(customAvatarPreview("a..b"), null)
  assert.equal(customAvatarPreview("/api/assets/a%20b.png"), "/api/assets/a%20b.png")
  assert.equal(customAvatarPreview(""), null)
  assert.equal(customAvatarPreview(null), null)
})

test("removing the custom image leaves a configuration the server accepts", () => {
  // Under Custom image, an empty image is refused on save (custom_avatar_missing): back to the Agent avatar.
  assert.deepEqual(removeCustomAvatar({ avatarSource: "custom", customAvatarAsset: "5d0e4f1a.png", enabled: true }),
    { avatarSource: "agent-avatar", customAvatarAsset: "", enabled: true })
  // Under Current outfit, the image is only the optional nsfw stand-in: the source stays.
  assert.deepEqual(removeCustomAvatar({ avatarSource: "outfit", customAvatarAsset: "5d0e4f1a.png" }),
    { avatarSource: "outfit", customAvatarAsset: "" })
})
