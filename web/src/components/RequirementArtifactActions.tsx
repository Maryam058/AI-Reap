// Analysis — on a functional requirement's card: a Generate button for each downstream artifact it is missing
// (user story, acceptance criteria), with its own loading, success, failure and Retry state. State and requests live
// in RequirementWorkspace; this only renders them. Nothing is shown when nothing is missing and nothing was just run.
import type { ArtifactSummary } from '../api/types';
import { GENERATE_LABEL, NEEDS_STORY_HINT, generatedText, type RequirementArtifactKind, type RequirementNeeds } from '../lib/requirementArtifacts';
import { IconAlert, IconCheck, IconSparkles } from './icons';

export interface RequirementGeneration {
  state: 'running' | 'failed' | 'done';
  /** The failure's message (failed). */
  error?: string;
  /** failed: Retry stays offered, even when the requirement no longer counts as missing (a partial criteria run). */
  retryable?: boolean;
  /** What was saved (done; and failed, for what a partial run saved before or around its failures). */
  created?: ArtifactSummary[];
  /** done, criteria only: the requirement turned out to be covered already; nothing was generated. */
  alreadyCovered?: boolean;
}

export function RequirementArtifactActions({
  code,
  needs,
  generation,
  blocked,
  onGenerate,
  onShow,
}: {
  /** The requirement's code, for accessible names. */
  code: string;
  needs: RequirementNeeds | null;
  generation: Partial<Record<RequirementArtifactKind, RequirementGeneration>>;
  /** Why a kind cannot be started now (another run producing it is in progress), or nothing. */
  blocked: Partial<Record<RequirementArtifactKind, string>>;
  onGenerate: (kind: RequirementArtifactKind) => void;
  /** Opens and scrolls to a generated artifact in its own section. */
  onShow: (artifact: ArtifactSummary) => void;
}) {
  const missing = (kind: RequirementArtifactKind) => (kind === 'story' ? needs?.story === 'missing' : !!needs && needs.criteria !== 'present');
  const kinds = (['story', 'criteria'] as const).filter((k) => missing(k) || generation[k]);
  if (kinds.length === 0) return null;

  return (
    <div className="req-gen" role="group" aria-label={`Missing artifacts for ${code}`}>
      {kinds.map((kind) => {
        const g = generation[kind];
        const running = g?.state === 'running';
        const needsStory = kind === 'criteria' && needs?.criteria === 'needs-story';
        const hint = needsStory ? NEEDS_STORY_HINT : blocked[kind];
        // A retryable failure keeps its button: after a partial criteria run the requirement counts as covered, yet
        // some of its stories still have no criterion.
        const offered = missing(kind) || (g?.state === 'failed' && !!g.retryable);
        return (
          <div key={kind} className="req-gen-row">
            {offered && (
              <button
                type="button"
                className="btn btn-secondary btn-sm"
                disabled={running || needsStory || !!blocked[kind]}
                aria-busy={running || undefined}
                onClick={() => onGenerate(kind)}
                title={hint}
              >
                {running ? <span className="btn-spinner" aria-hidden="true" /> : <IconSparkles width={14} height={14} />}
                {running ? 'Generating…' : g?.state === 'failed' ? `Retry: ${GENERATE_LABEL[kind]}` : GENERATE_LABEL[kind]}
              </button>
            )}
            {!running && hint && offered && <span className="req-gen-hint muted">{hint}</span>}
            {g?.state === 'failed' && (
              <p className="req-gen-error" role="alert">
                <IconAlert width={13} height={13} aria-hidden="true" /> <span>{g.error}</span>
                {(g.created ?? []).map((a) => (
                  <button key={a.id} type="button" className="btn btn-ghost btn-sm" onClick={() => onShow(a)}>
                    Show {a.code}
                  </button>
                ))}
              </p>
            )}
            {g?.state === 'done' && (
              <p className="req-gen-done" role="status">
                <IconCheck width={13} height={13} aria-hidden="true" />
                <span>
                  {g.alreadyCovered ? 'This requirement already has acceptance criteria, so nothing was generated.' : generatedText(kind, g.created ?? [])}
                </span>
                {(g.created ?? []).map((a) => (
                  <button key={a.id} type="button" className="btn btn-ghost btn-sm" onClick={() => onShow(a)}>
                    Show {a.code}
                  </button>
                ))}
              </p>
            )}
          </div>
        );
      })}
    </div>
  );
}
