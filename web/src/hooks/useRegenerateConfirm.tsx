import { useCallback, useEffect, useRef, useState, type ReactNode } from 'react';
import { ConfirmDialog } from '../components/ui/Dialog';
import { needsRegenerateConfirm, REGENERATE_CONFIRM_LABEL, REGENERATE_QUESTION, REGENERATE_TITLE } from '../lib/regenerateConfirm';

export interface RegenerateCheck {
  /** Saved artifacts the action would add to, or a read of them at click time. Unknown (a failed read) asks. */
  existing: number | (() => Promise<number>);
  /** Optional plain-words detail under the question (e.g. "12 user stories already exist."). */
  detail?: string;
}

/**
 * The shared "generate again?" confirmation. `confirmRegenerate(check)` resolves true when the action may go
 * ahead: straight away when nothing is saved yet, otherwise only after "Yes, Generate Again". Cancel (or Escape,
 * or the close button) resolves false and nothing is sent. While one confirmation is open, a second request
 * resolves false, so the same action never stacks two popups. Render `regenerateDialog` once in the component.
 */
export function useRegenerateConfirm() {
  const [pending, setPending] = useState<{ detail?: string } | null>(null);
  const resolver = useRef<((ok: boolean) => void) | null>(null);
  const checking = useRef(false);

  const settle = useCallback((ok: boolean) => {
    const resolve = resolver.current;
    resolver.current = null;
    setPending(null);
    resolve?.(ok);
  }, []);

  // A component unmounted with the popup open never runs the action.
  useEffect(() => () => resolver.current?.(false), []);

  const confirmRegenerate = useCallback(async (check: RegenerateCheck): Promise<boolean> => {
    if (resolver.current || checking.current) return false;
    let existing: number | null;
    if (typeof check.existing === 'number') {
      existing = check.existing;
    } else {
      checking.current = true;
      try {
        existing = await check.existing();
      } catch {
        existing = null; // could not tell what is saved: ask rather than risk an unconfirmed regeneration
      } finally {
        checking.current = false;
      }
    }
    if (existing !== null && !needsRegenerateConfirm(existing)) return true;
    if (resolver.current) return false;
    return new Promise<boolean>((resolve) => {
      resolver.current = resolve;
      setPending({ detail: check.detail });
    });
  }, []);

  const regenerateDialog: ReactNode = pending && (
    <ConfirmDialog
      title={REGENERATE_TITLE}
      description={
        <>
          {REGENERATE_QUESTION}
          {pending.detail && <span className="dialog-text-detail">{pending.detail}</span>}
        </>
      }
      confirmLabel={REGENERATE_CONFIRM_LABEL}
      onConfirm={() => settle(true)}
      onCancel={() => settle(false)}
    />
  );

  return { confirmRegenerate, regenerateDialog };
}
