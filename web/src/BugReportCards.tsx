import { useCallback, useEffect, useLayoutEffect, useRef, useState } from "react"
import { createPortal } from "react-dom"
import { ApprovalCard, type ApprovalCardOutcome } from "@redbamboo/chat/approval-card"
import { Button, ImageLightbox } from "@redbamboo/ui"
import { BUG_REPORTS_PATH, isOpen, reportNotice, reportRow, type BugReport, type BugReportState, type NoticeRow } from "./bug-report"

type Placement = { rows: readonly NoticeRow[]; root: { readonly current: HTMLElement | null } }

const STATUS: Partial<Record<BugReportState, string>> = { sending: "Sending", unconfirmed: "Not confirmed" }

function outcomeOf(report: BugReport): ApprovalCardOutcome | null {
  switch (report.state) {
    case "sent": return { icon: "ph-paper-plane-tilt", tone: "text-accent-teal", label: `Sent to #${report.channel}` }
    case "discarded": return { icon: "ph-prohibit", tone: "text-text-muted", label: "Discarded" }
    case "replaced": return { icon: "ph-arrow-bend-down-right", tone: "text-text-muted", label: "Replaced by a newer version" }
    default: return null
  }
}

// The decision belongs to the signed-in person, so these calls use their own session.
async function call<T>(path: string, init?: RequestInit): Promise<T> {
  const response = await fetch(`${BUG_REPORTS_PATH}${path}`, { credentials: "include", ...init })
  if (!response.ok) {
    const body = await response.json().catch(() => null) as { message?: string } | null
    throw Object.assign(new Error(body?.message ?? "Something went wrong. Try again."), { status: response.status })
  }
  return await response.json() as T
}

/** The bug reports written in the open discussion, each in the turn that wrote it. */
export function BugReportNotices({ context }: { context?: Readonly<Record<string, unknown>> }) {
  const discussionId = context?.discussionId
  if (typeof discussionId !== "string" || !discussionId) return null
  return <DiscussionBugReports key={discussionId} discussionId={discussionId} isStreaming={context?.isStreaming === true}
    placement={Array.isArray(context?.rows) && context?.root ? context as unknown as Placement : undefined} />
}

function DiscussionBugReports({ discussionId, isStreaming, placement }: {
  discussionId: string
  isStreaming: boolean
  placement?: Placement
}) {
  const [reports, setReports] = useState<BugReport[]>([])
  const [loadError, setLoadError] = useState("")
  const [anchors, setAnchors] = useState<Record<string, HTMLElement | null>>({})
  const request = useRef<AbortController | null>(null)

  const refresh = useCallback(async () => {
    request.current?.abort()
    const controller = new AbortController()
    request.current = controller
    try {
      const { items } = await call<{ items: BugReport[] }>(`?discussionId=${encodeURIComponent(discussionId)}`, { signal: controller.signal })
      if (controller.signal.aborted) return
      setReports(items)
      setLoadError("")
    } catch (error) {
      if (controller.signal.aborted) return
      // Someone else's discussion has no cards for this person, and that is not an error.
      const denied = [401, 403, 404].includes((error as { status?: number }).status ?? 0)
      if (denied) setReports([])
      setLoadError(denied ? "" : "Bug reports couldn't be loaded.")
    }
  }, [discussionId])

  useEffect(() => {
    void refresh()
    return () => request.current?.abort()
  }, [isStreaming, refresh])

  const watching = isStreaming || reports.some(report => isOpen(report.state))
  useEffect(() => {
    if (!watching) return
    const timer = window.setInterval(() => { if (!document.hidden) void refresh() }, 4000)
    return () => window.clearInterval(timer)
  }, [watching, refresh])

  useLayoutEffect(() => {
    if (!placement) return
    const nodes = Array.from(placement.root.current?.querySelectorAll<HTMLElement>("[data-discussion-notice-anchor]") ?? [])
    const next = Object.fromEntries(reports.map(report => {
      const row = String(reportRow(placement.rows, report.createdAt))
      return [report.id, nodes.findLast(node => node.dataset.discussionNoticeAnchor?.split(" ").includes(row)) ?? null]
    }))
    setAnchors(previous => Object.keys(previous).length === Object.keys(next).length
      && Object.entries(next).every(([id, node]) => previous[id] === node) ? previous : next)
  }, [reports, placement])

  return (
    <>
      {/* A failed refresh keeps the cards that are already here. */}
      {loadError && reports.length === 0 && <p role="alert" className="text-xs text-text-muted">{loadError}</p>}
      {reports.map(report => {
        const card = <BugReportCard key={report.id} report={report} onChanged={refresh} />
        const anchor = anchors[report.id]
        return anchor?.isConnected ? createPortal(card, anchor, report.id) : card
      })}
    </>
  )
}

export function BugReportCard({ report, onChanged }: { report: BugReport; onChanged: () => Promise<void> }) {
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState("")
  const outcome = outcomeOf(report)

  async function decide(action: "send" | "discard") {
    setBusy(true)
    setError("")
    try {
      await call(`/${report.id}/${action}`, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ version: report.version }),
      })
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : "Something went wrong. Try again.")
    } finally {
      await onChanged()
      setBusy(false)
    }
  }

  return (
    <ApprovalCard
      role={outcome ? "status" : "group"}
      aria-label={`Bug report: ${report.title}`}
      aria-busy={busy || report.state === "sending"}
      data-slot="bug-report-approval"
      data-status={report.state}
      icon="ph-bug"
      kind="Bug report"
      status={STATUS[report.state]}
      title={outcome
        ? report.url
          ? <a className="underline underline-offset-2 hover:text-text-primary" href={report.url} target="_blank" rel="noreferrer">{report.title}</a>
          : report.title
        : `Post in #${report.channel} on the Leaf Discord`}
      reason={reportNotice(report)}
      outcome={outcome}
      error={error}
      actions={report.state === "waiting" ? <>
        <Button size="sm" disabled={busy} onClick={() => void decide("send")}>{report.problem ? "Try again" : "Send"}</Button>
        <Button size="sm" variant="ghost" disabled={busy} onClick={() => void decide("discard")}>Discard</Button>
      </> : report.state === "unconfirmed"
        && <Button size="sm" variant="secondary" disabled={busy} onClick={() => void decide("send")}>Try again</Button>}
    >
      <BugReportContent report={report} />
    </ApprovalCard>
  )
}

/** Every word and picture that is sent, in the order readers get them. */
function BugReportContent({ report }: { report: BugReport }) {
  const [open, setOpen] = useState<number | null>(null)
  const shown = open === null ? null : report.images[open]
  return (
    <div className="flex min-w-0 flex-col gap-2 break-words">
      <p className="text-[13px] font-semibold">{report.title}</p>
      <p className="whitespace-pre-wrap">{report.whatHappens}</p>
      {report.steps.length > 0 && <div>
        <p className="font-semibold">Steps</p>
        <ol className="list-decimal pl-4">{report.steps.map((step, index) => <li key={index}>{step}</li>)}</ol>
      </div>}
      {report.since && <p><span className="font-semibold">Since</span> {report.since}</p>}
      {report.errorText && <div>
        <p className="font-semibold">Error</p>
        <pre className="mt-1 max-h-48 overflow-auto whitespace-pre-wrap break-words rounded-sm bg-overlay-6 px-2 py-1.5 font-mono text-[11px]">{report.errorText}</pre>
      </div>}
      <p className="text-[11px] text-text-muted">{report.environment}</p>
      {report.images.length > 0 && <ul aria-label="Pictures" className={report.images.length > 1 ? "grid grid-cols-2 gap-2" : ""}>
        {report.images.map((image, index) => <li key={image.url} className="min-w-0">
          <button type="button" onClick={() => setOpen(index)} title="Open full size"
            className="block max-w-full cursor-zoom-in overflow-hidden rounded-md outline-none focus-visible:ring-2 focus-visible:ring-ring-a50">
            <img src={image.url} alt={image.description || `Picture ${index + 1}`} className="max-h-72 max-w-full object-contain" />
          </button>
          {image.description && <p className="mt-1 text-[11px] text-text-muted">{image.description}</p>}
        </li>)}
      </ul>}
      {shown && <ImageLightbox src={shown.url} alt={shown.description ?? undefined} onClose={() => setOpen(null)} />}
    </div>
  )
}
