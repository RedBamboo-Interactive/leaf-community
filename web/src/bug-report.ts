export const BUG_REPORTS_PATH = "/api/apps/leaf-commons/bug-reports"

export type BugReportState = "waiting" | "sending" | "unconfirmed" | "sent" | "discarded" | "replaced"

export type BugReport = {
  id: string
  state: BugReportState
  version: string
  createdAt: string
  title: string
  whatHappens: string
  steps: string[]
  since?: string | null
  errorText?: string | null
  environment: string
  images: { url: string; description?: string | null }[]
  channel: string
  url?: string | null
  problem?: string | null
  review: { available: boolean; held: boolean; signals: (string | null)[] }
}

export type NoticeRow = { timestamp: string }

/** The last message that had started when the report was written, or -1 when it is not loaded. */
export function reportRow(rows: readonly NoticeRow[], createdAt: string): number {
  const written = Date.parse(createdAt)
  return rows.findLastIndex(row => Date.parse(row.timestamp) <= written)
}

/** Whether the card can still change without this page doing anything. */
export function isOpen(state: BugReportState): boolean {
  return state === "waiting" || state === "sending" || state === "unconfirmed"
}

const SECRET = ["credential", "image-credential"]
const WHY_REFUSED: Record<string, string> = {
  daily_budget: "This Agent reached its limit of posts for today. Try again tomorrow.",
  channel_read_only: "Nobody can post in this channel right now.",
  pii_phone: "it has something that looks like a phone number in it.",
  pii_email: "it has an email address in it.",
  link_not_allowed: "it has a link the community doesn't accept.",
}

/** What the person should know before deciding, or nothing when all is well. */
export function reportNotice(report: Pick<BugReport, "state" | "problem" | "review" | "images">): string {
  if (report.state === "unconfirmed") return "No answer came back, so it may be posted already. Trying again won't post it twice."
  if (report.state !== "waiting") return ""
  if (report.problem) {
    const why = WHY_REFUSED[report.problem]
    if (!why) return `The community refused this report (${report.problem}).`
    return /^[A-Z]/.test(why) ? why : `The community refused this report: ${why}`
  }
  if (!report.review.available) return "The safety check couldn't read this report. Read it closely before you send it."
  if (!report.review.held) return ""
  const signals = report.review.signals.filter((signal): signal is string => !!signal)
  if (signals.some(signal => SECRET.includes(signal))) return "The safety check thinks there is a password or key in this report."
  return signals.length > 0 && signals.every(signal => signal.startsWith("image-"))
    ? `The safety check thinks ${report.images.length > 1 ? "a picture" : "the picture"} shows private information.`
    : "The safety check thinks this report has private information in it."
}
