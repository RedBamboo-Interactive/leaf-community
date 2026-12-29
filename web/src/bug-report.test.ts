import assert from "node:assert/strict"
import test from "node:test"
import { isOpen, reportNotice, reportRow, type BugReport } from "./bug-report.ts"

const clean = { available: true, held: false, signals: [] }
const report = (change: Partial<BugReport> = {}) => ({ state: "waiting" as const, problem: null, review: clean, images: [], ...change })
const held = (...signals: string[]) => ({ available: true, held: true, signals })

test("a card sits after the message that was being written", () => {
  const rows = [{ timestamp: "2026-12-29T10:00:00Z" }, { timestamp: "2026-12-29T10:00:05Z" }, { timestamp: "2026-12-29T10:02:00Z" }]
  assert.equal(reportRow(rows, "2026-12-29T10:00:30Z"), 1)
  assert.equal(reportRow(rows, "2026-12-29T10:05:00Z"), 2)
  assert.equal(reportRow(rows, "2026-12-29T09:00:00Z"), -1)
})

test("a clean report asks nothing extra of its person", () => {
  assert.equal(reportNotice(report()), "")
  assert.equal(reportNotice(report({ state: "sent", review: held("credential") })), "")
})

test("a warning says what to look at", () => {
  const image = { url: "/x" }
  assert.match(reportNotice(report({ review: { ...clean, available: false } })), /couldn't read/)
  assert.match(reportNotice(report({ review: held("credential") })), /password or key/)
  assert.match(reportNotice(report({ review: held("image-private-screenshot"), images: [image] })), /the picture shows/)
  assert.match(reportNotice(report({ review: held("image-private-screenshot"), images: [image, image] })), /a picture shows/)
  assert.match(reportNotice(report({ review: held("personal-data", "image-personal-data") })), /this report has/)
})

test("a refusal and a lost answer are explained", () => {
  assert.equal(reportNotice(report({ problem: "pii_phone" })), "The community refused this report: it has something that looks like a phone number in it.")
  assert.equal(reportNotice(report({ problem: "discord_error" })), "The community refused this report (discord_error).")
  assert.match(reportNotice(report({ state: "unconfirmed" })), /won't post it twice/)
})

test("only undecided reports are watched", () => {
  assert.deepEqual((["waiting", "sending", "unconfirmed", "sent", "discarded", "replaced"] as const).map(isOpen),
    [true, true, true, false, false, false])
})
