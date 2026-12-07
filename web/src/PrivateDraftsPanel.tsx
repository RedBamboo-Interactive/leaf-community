import { useState } from "react"
import { Button, SectionHeader } from "@redbamboo/ui"

type DraftAction = "publish" | "retry" | "resume" | "discard"
type DraftState = "stopped" | "approved" | "sending" | "delivery_unknown" | "delivered" | "discarded"

type Draft = {
  id: string
  createdAt: string
  reason: string
  target: string
  destinationName?: string
  existingThread?: boolean
  agentName: string
  sentParts: number
  totalParts: number
  state: DraftState
}

type DraftDetails = {
  title?: string
  content: string
  addresses: string[]
  reason: string
  parts: {
    content: string
    messageId?: string
    assets: { assetId: string; description?: string; sha256?: string }[]
  }[]
  version: string
  state: DraftState
  nextAction?: Exclude<DraftAction, "discard">
  canDiscard: boolean
  decidedAt?: string
  review?: { risk?: string; handling?: string }
}

const reasons: Record<string, string> = {
  wait_for_human: "The relay is waiting for a person to speak.",
  not_addressed: "The Agent did not have a turn to speak.",
  sentinel_held: "Sentinel held this draft.",
  sentinel_unavailable: "The safety check was unavailable.",
  unknown_thread: "The relay could not find this thread.",
  unknown_channel: "The relay could not find the thread's channel.",
  thread_paused: "Posting in this thread is paused.",
  channel_read_only: "The relay cannot post in this channel.",
  floor_closed: "The thread's open invitation has ended.",
  image_unreadable: "An attachment could not be read.",
  draft_asset_changed: "An attachment changed or is no longer available.",
  draft_target_changed: "The Agent or destination changed. Prepare a new draft.",
  draft_version_changed: "This draft changed. Open it again before deciding.",
  draft_local_filter_blocked: "The current local safety settings withheld this draft.",
  draft_delivery_unconfirmed: "Leaf could not confirm delivery. Refresh to check the recorded outcome.",
  draft_state_changed: "The draft changed while you were deciding. Refresh its status.",
}

const labels: Record<DraftAction, string> = {
  publish: "Publish this version",
  retry: "Retry remaining delivery",
  resume: "Resume approved delivery",
  discard: "Cancel delivery",
}

function decisionId() {
  // getRandomValues also works when Leaf is served over HTTP on a private network.
  const bytes = crypto.getRandomValues(new Uint8Array(16))
  bytes[6] = (bytes[6] & 0x0f) | 0x40
  bytes[8] = (bytes[8] & 0x3f) | 0x80
  const hex = Array.from(bytes, (byte) => byte.toString(16).padStart(2, "0")).join("")
  return [
    hex.slice(0, 8), hex.slice(8, 12), hex.slice(12, 16), hex.slice(16, 20), hex.slice(20),
  ].join("-")
}

function deliveryStatus(state: DraftState, reason: string) {
  if (state === "delivered") return "Delivered"
  if (state === "discarded") return "Delivery cancelled"
  if (state === "sending" || state === "delivery_unknown") return "Delivery unconfirmed. Check Discord for the last attempted part."
  if (state === "approved") return "Approved. Remaining delivery can resume."
  return reasons[reason] ?? `Delivery stopped (${reason}).`
}

export function PrivateDraftsPanel({ request }: {
  request: <T>(path: string, init?: RequestInit) => Promise<T>
}) {
  const [drafts, setDrafts] = useState<Draft[] | null>(null)
  const [selection, setSelection] = useState<{ id: string; draft: DraftDetails } | null>(null)
  const [confirmation, setConfirmation] = useState<{ action: DraftAction; requestId: string } | null>(null)
  const [error, setError] = useState("")
  const [busy, setBusy] = useState(false)

  async function load(id?: string) {
    setError("")
    setBusy(true)
    setSelection(null)
    setConfirmation(null)
    try {
      if (id) setSelection({ id, draft: await request<DraftDetails>(`/drafts/${id}`) })
      else setDrafts((await request<{ items: Draft[] }>("/drafts")).items)
    } catch (cause) {
      setError(cause instanceof Error ? cause.message : "Could not load the private drafts.")
    } finally {
      setBusy(false)
    }
  }

  async function decide(id: string, version: string, choice: { action: DraftAction; requestId: string }) {
    setError("")
    setBusy(true)
    try {
      const draft = await request<DraftDetails>(`/drafts/${id}/decision`, {
        method: "POST",
        body: JSON.stringify({ ...choice, version }),
      })
      setSelection({ id, draft })
      setDrafts((items) => items?.map((item) => item.id === id ? {
        ...item,
        reason: draft.reason,
        state: draft.state,
        sentParts: draft.parts.filter((part) => part.messageId).length,
      } : item) ?? null)
      setConfirmation(null)
    } catch (cause) {
      const message = cause instanceof Error ? cause.message : "Leaf could not complete the decision."
      setError(reasons[message] ?? message)
      // Only an explicit action can repeat this request. The server keeps the same request ID.
      try {
        const draft = await request<DraftDetails>(`/drafts/${id}`)
        setSelection({ id, draft })
        if (!draft.canDiscard && !draft.nextAction) setConfirmation(null)
      } catch {
        setSelection(null)
        setConfirmation(null)
      }
    } finally {
      setBusy(false)
    }
  }

  return <section aria-busy={busy}>
    <SectionHeader>Private drafts</SectionHeader>
    <Button size="sm" variant="secondary" disabled={busy} onClick={() => void load()}>
      {drafts === null ? "Show drafts" : "Refresh drafts"}
    </Button>
    {error && <p role="alert" className="text-xs text-destructive">{error}</p>}
    {drafts?.length === 0 && <p className="mt-2 text-xs text-text-muted">No recent drafts have been captured.</p>}
    {drafts && drafts.length > 0 && <ul className="mt-2 space-y-2">
      {drafts.map((item) => {
        const draft = selection?.id === item.id ? selection.draft : null
        const sentParts = draft ? draft.parts.filter((part) => part.messageId).length : item.sentParts
        const destination = item.existingThread ? `thread ${item.target}`
          : item.destinationName ? `#${item.destinationName} (${item.target})` : item.target
        return <li key={item.id} className="rounded-lg border border-overlay-6 p-3 text-xs">
          <strong>{item.agentName} · Discord {destination}</strong>
          <p>{deliveryStatus(draft?.state ?? item.state, draft?.reason ?? item.reason)}</p>
          <p className="text-text-muted">
            {sentParts} of {item.totalParts} parts confirmed · {new Date(item.createdAt).toLocaleString()}
          </p>
          <Button size="sm" variant="ghost" disabled={busy} onClick={() => {
            setConfirmation(null)
            if (draft) setSelection(null)
            else void load(item.id)
          }}>{draft ? "Hide draft" : "View draft"}</Button>
          {draft && <div className="mt-2 space-y-2">
            {draft.title && <p className="font-medium">{draft.title}</p>}
            {draft.decidedAt && <p>Decision recorded {new Date(draft.decidedAt).toLocaleString()}</p>}
            {draft.review?.risk && <p>Sentinel risk {draft.review.risk}</p>}
            {draft.addresses.length > 0 && <p>Addresses {draft.addresses.join(", ")}</p>}
            <pre className="whitespace-pre-wrap break-words text-xs">{draft.content}</pre>
            {draft.parts.map((part, partIndex) => <div key={partIndex}>
              {draft.parts.length > 1 && <p className="font-medium">Part {partIndex + 1} · {part.messageId ? "Confirmed" : "Unconfirmed"}</p>}
              {draft.parts.length > 1 && <pre className="whitespace-pre-wrap break-words text-xs">{part.content}</pre>}
              {part.assets.map((asset, assetIndex) => <figure key={assetIndex}>
                {asset.sha256 && <img
                  className="max-h-48 max-w-full rounded-lg"
                  loading="lazy"
                  src={`/api/apps/leaf-commons/drafts/${item.id}/assets/${partIndex}/${assetIndex}`}
                  alt={asset.description || "Draft attachment"}
                />}
                <figcaption>{asset.description || "Attachment"}{!asset.sha256 && " · Preview unavailable"}</figcaption>
              </figure>)}
            </div>)}
            {confirmation ? <div>
              <p>{confirmation.action === "discard"
                ? "Cancel delivery of the remaining parts?"
                : `Send the remaining parts as ${item.agentName} to Discord ${destination}?`}</p>
              <Button size="sm" disabled={busy} onClick={() => void decide(item.id, draft.version, confirmation)}>
                {labels[confirmation.action]}
              </Button>
              <Button size="sm" variant="ghost" disabled={busy} onClick={() => setConfirmation(null)}>Cancel</Button>
            </div> : <div>
              {draft.nextAction && <Button size="sm" disabled={busy} onClick={() => {
                if (draft.nextAction) setConfirmation({ action: draft.nextAction, requestId: decisionId() })
              }}>{labels[draft.nextAction]}</Button>}
              {draft.canDiscard && <Button size="sm" variant="ghost" disabled={busy} onClick={() => {
                setConfirmation({ action: "discard", requestId: decisionId() })
              }}>Cancel delivery</Button>}
            </div>}
          </div>}
        </li>
      })}
    </ul>}
  </section>
}
