// One bulk generation run per project at a time, in this browser tab: "Generate Missing Artifacts", "Generate all
// test cases" and "Generate Missing Acceptance Criteria" each claim the project before they start, so two of them
// can't plan the same gap and both fill it. (User stories and criteria are also locked per requirement on the
// server; test cases and source-level design/tasks rely on this and on re-checking right before each request.)
type Listener = () => void;

const active = new Map<string, string>();
const listeners = new Set<Listener>();

const emit = () => listeners.forEach((l) => l());

/** The label of the bulk run active on this project, or null. */
export function activeBulkRun(projectId: string): string | null {
  return active.get(projectId) ?? null;
}

/** Claims the project for a bulk run; returns a release function, or null when another run holds it. */
export function claimBulkRun(projectId: string, label: string): (() => void) | null {
  if (active.has(projectId)) return null;
  active.set(projectId, label);
  emit();
  let released = false;
  return () => {
    if (released) return;
    released = true;
    if (active.get(projectId) === label) active.delete(projectId);
    emit();
  };
}

export function subscribeBulkRuns(listener: Listener): () => void {
  listeners.add(listener);
  return () => listeners.delete(listener);
}

/** "Generate all test cases is already running for this project. Wait for it to finish, then try again." */
export const busyText = (label: string) => `${label} is already running for this project. Wait for it to finish, then try again.`;
