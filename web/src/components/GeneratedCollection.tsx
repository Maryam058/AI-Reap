import { Fragment, useId, useState, type ReactNode } from 'react';
import type { ArtifactSummary } from '../api/types';
import { BulkDisclosureContext, nextStamp, useDisclosure, type DisclosureRequest } from '../lib/disclosure';
import { BUCKET_LABEL, BUCKET_ORDER, countBuckets, type RequirementBucket } from '../lib/requirements';
import { IconChevronDown } from './icons';

/**
 * Shared presentation for AI-generated collections across the SDLC work areas: a collapsible section
 * (title, count, status summary, expand/collapse all) holding collapsible groups of compact cards.
 * Collapsed content stays mounted (only hidden), so in-progress input inside a card is never lost.
 */
export function CollectionSection({
  id,
  title,
  count,
  summary,
  description,
  actions,
  bulkControls = false,
  reveal,
  children,
}: {
  id?: string;
  title: string;
  count: number;
  summary?: ReactNode;
  /** A plain-language line saying what these items are, for readers new to the terms. */
  description?: string;
  actions?: ReactNode;
  /** Show "Expand all" / "Collapse all" for the groups and cards inside. */
  bulkControls?: boolean;
  reveal?: DisclosureRequest | null;
  children: ReactNode;
}) {
  const { open, toggle } = useDisclosure(true, reveal);
  const [bulk, setBulk] = useState<DisclosureRequest | null>(null);
  const bodyId = useId();

  return (
    <section className="req-section gen-section" id={id}>
      <div className="gen-section-head">
        <h3 className="gen-heading">
          <button type="button" className="gen-toggle" aria-expanded={open} aria-controls={bodyId} onClick={toggle}>
            <IconChevronDown width={16} height={16} className="gen-chevron" />
            <span className="gen-title">{title}</span>
            <span className="req-count">{count}</span>
          </button>
        </h3>
        {summary && <span className="gen-summary">{summary}</span>}
        {(actions || (bulkControls && open)) && (
          <div className="gen-tools">
            {actions}
            {bulkControls && open && (
              <>
                <button type="button" className="btn btn-ghost btn-sm" onClick={() => setBulk({ stamp: nextStamp(), open: true })}>
                  Expand all
                </button>
                <button type="button" className="btn btn-ghost btn-sm" onClick={() => setBulk({ stamp: nextStamp(), open: false })}>
                  Collapse all
                </button>
              </>
            )}
          </div>
        )}
      </div>
      {description && <p className="gen-desc">{description}</p>}
      <div id={bodyId} className="gen-section-body" hidden={!open}>
        <BulkDisclosureContext.Provider value={bulk}>{children}</BulkDisclosureContext.Provider>
      </div>
    </section>
  );
}

/** Stack of groups inside a section. */
export function CollectionGroups({ children }: { children: ReactNode }) {
  return <div className="gen-groups">{children}</div>;
}

export function CollectionGroup({
  code,
  eyebrow,
  label,
  count,
  countLabel,
  emptyLabel,
  summary,
  actions,
  defaultOpen = false,
  reveal,
  hidden = false,
  children,
}: {
  code?: string;
  /** What the grouping is, e.g. "Actor" or "Category". */
  eyebrow?: string;
  label: string;
  count: number;
  /** e.g. "5 test cases". */
  countLabel: string;
  /** Shown instead of the count when the group is empty; an empty group cannot be expanded. */
  emptyLabel?: string;
  summary?: string;
  actions?: ReactNode;
  defaultOpen?: boolean;
  reveal?: DisclosureRequest | null;
  /** Filtered out (e.g. by the draft filter): hidden but kept mounted, so open state and input survive. */
  hidden?: boolean;
  children?: ReactNode;
}) {
  const { open, toggle } = useDisclosure(defaultOpen, reveal);
  const bodyId = useId();
  const empty = count === 0;
  const isOpen = open && !empty;

  const heading = (
    <>
      <IconChevronDown width={15} height={15} className="gen-chevron" />
      {code && <span className="code">{code}</span>}
      <span className="gen-group-label">
        {eyebrow && <span className="gen-eyebrow">{eyebrow}</span>}
        <span className="gen-group-title" title={label}>
          {label}
        </span>
      </span>
      <span className={`gen-group-count ${empty ? 'is-empty' : ''}`}>{empty && emptyLabel ? emptyLabel : countLabel}</span>
    </>
  );

  return (
    <div className={`gen-group ${isOpen ? 'is-open' : ''} ${empty ? 'is-empty' : ''}`} hidden={hidden}>
      <div className="gen-group-head">
        {empty ? (
          <div className="gen-group-toggle is-static">{heading}</div>
        ) : (
          <button type="button" className="gen-group-toggle" aria-expanded={isOpen} aria-controls={bodyId} onClick={toggle}>
            {heading}
          </button>
        )}
        {summary && !empty && <span className="gen-summary gen-group-summary">{summary}</span>}
        {actions && <div className="gen-group-actions">{actions}</div>}
      </div>
      {!empty && (
        <div id={bodyId} className="gen-group-body" hidden={!isOpen}>
          {children}
        </div>
      )}
    </div>
  );
}

const BUCKET_HINT: Record<RequirementBucket, string> = {
  draft: 'AI generated or draft, not yet reviewed',
  review: 'submitted and waiting for a decision',
  approved: 'approved',
  completed: 'implemented or verified',
  rejected: 'rejected',
  retired: 'retired, kept as history',
};

/**
 * A section's review-status counts, e.g. "2 draft · 27 approved", after an optional lead-in. Each count is a
 * toggle: it filters the section to that status's items (and opens them). Empty buckets are omitted, except
 * the active one, so the filter can always be switched off. Counts always cover every item, filtered or not.
 */
export function StatusCounts({
  items,
  lead,
  active,
  onToggle,
}: {
  items: ArtifactSummary[];
  /** Text shown before the counts, e.g. "17 of 107 requirements covered". */
  lead?: string;
  /** The status the section is filtered to, or null. */
  active: RequirementBucket | null;
  onToggle: (bucket: RequirementBucket) => void;
}) {
  const counts = countBuckets(items);
  const parts: ReactNode[] = lead ? [lead] : [];
  for (const b of BUCKET_ORDER) {
    const n = counts[b];
    const on = active === b;
    if (n === 0 && !on) continue;
    const label = BUCKET_LABEL[b].toLowerCase();
    parts.push(
      <button
        key={b}
        type="button"
        className={`status-filter${on ? ' is-active' : ''}`}
        aria-pressed={on}
        title={
          on
            ? `Showing ${label} items only. Click to show all items again.`
            : `Show only the ${n} ${label} ${n === 1 ? 'item' : 'items'} (${BUCKET_HINT[b]}), opened in full.`
        }
        onClick={() => onToggle(b)}
      >
        {`${n} ${label}`}
      </button>,
    );
  }
  return (
    <>
      {parts.map((p, i) => (
        <Fragment key={i}>
          {i > 0 && ' · '}
          {p}
        </Fragment>
      ))}
    </>
  );
}

export interface OverviewItem {
  id: string;
  label: string;
  count: number;
}

/** First-level "what was generated" summary: one chip per section, jumping to (and opening) it. */
export function GeneratedOverview({ items, onJump }: { items: OverviewItem[]; onJump: (id: string) => void }) {
  if (items.length < 2) return null;
  return (
    <nav className="gen-overview" aria-label="Generated content">
      <span className="gen-overview-label">Generated</span>
      {items.map((i) => (
        <button key={i.id} type="button" className="gen-chip" onClick={() => onJump(i.id)}>
          {i.label}
          <span className="gen-chip-count">{i.count}</span>
        </button>
      ))}
    </nav>
  );
}
