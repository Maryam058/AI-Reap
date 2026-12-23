import { test as base, expect, type Route } from '@playwright/test';

/**
 * Network guard for REAL E2E tests. Nothing is mocked: allowed requests go to the real servers
 * untouched. It fails closed.
 *
 *  - POST http://localhost:5299/api/auth/login -> sent to the real API, at most once per test unless the
 *    test raises the cap with allowLogins(n). delayLogins(ms) holds a login before sending it on (to see the
 *    pending state); the answer is still the real API's.
 *  - GET/HEAD to the API                       -> sent to the real API.
 *  - OPTIONS to the API (CORS preflight)       -> sent to the real API (no side effects).
 *  - GET/HEAD to the frontend (5173)           -> sent (the app's own HTML/JS/CSS).
 *  - POST /api/auth/register                   -> NEVER sent. With holdBackRegister() it is aborted in the
 *    browser and counted (to prove the form would submit); without it, it is an unexpected write.
 *  - Anything else: every other POST/PUT/PATCH/DELETE, a second login, other hosts -> aborted.
 *
 * An aborted WRITE is treated as an emergency: it is recorded and the whole browser context is
 * closed immediately, so the test cannot take another step, then the test fails. With maxFailures: 1
 * in playwright.real.config.ts the run stops there too.
 * If the guard itself throws, the request is aborted, never let through.
 *
 * Only method + origin + path are recorded. Request bodies (the password) and headers (the token)
 * are never read or stored.
 */

export const FRONTEND_ORIGIN = 'http://localhost:5173';
export const API_ORIGIN = 'http://localhost:5299';
export const LOGIN_PATH = '/api/auth/login';
export const REGISTER_PATH = '/api/auth/register';

export interface RealGuard {
  /** Writes that were attempted and blocked. Must stay empty. */
  readonly blockedWrites: string[];
  /** Requests to other hosts that were aborted (e.g. web fonts). Informational. */
  readonly blockedExternal: string[];
  /** Every API request that was allowed through, as "METHOD /path". */
  readonly apiRequests: string[];
  /** Number of login POSTs sent to the real API. */
  loginRequests(): number;
  /** Raise the per-test cap on login POSTs (default 1). Logins never write to the database. */
  allowLogins(max: number): void;
  /** Hold each login POST this long before sending it to the real API (default 0). */
  delayLogins(ms: number): void;
  /** Abort register POSTs in the browser (never sent) and count them, instead of failing the test. */
  holdBackRegister(): void;
  /** Register POSTs that were held back (never reached the API). */
  heldBackRegisters(): number;
}

export const test = base.extend<{ realGuard: RealGuard }>({
  realGuard: [
    async ({ context }, use, testInfo) => {
      const blockedWrites: string[] = [];
      const blockedExternal: string[] = [];
      const apiRequests: string[] = [];
      let logins = 0;
      let maxLogins = 1;
      let loginDelayMs = 0;
      let holdRegister = false;
      let heldRegisters = 0;
      let tripped = false;

      const emergencyStop = async (where: string, route: Route) => {
        blockedWrites.push(where);
        await route.abort('blockedbyclient');
        if (!tripped) {
          tripped = true;
          // Close the context so the test cannot continue after an unexpected write.
          void context.close().catch(() => undefined);
        }
      };

      const handle = async (route: Route) => {
        const request = route.request();
        const method = request.method();
        const url = new URL(request.url());
        const where = `${method} ${url.origin}${url.pathname}`;
        const isApi = url.origin === API_ORIGIN;
        const isRead = method === 'GET' || method === 'HEAD';

        if (tripped) return route.abort('blockedbyclient');

        if (isApi) {
          if (method === 'OPTIONS') return route.continue();
          if (isRead) {
            apiRequests.push(`${method} ${url.pathname}`);
            return route.continue();
          }
          if (method === 'POST' && url.pathname === LOGIN_PATH && logins < maxLogins) {
            logins += 1;
            apiRequests.push(`${method} ${url.pathname}`);
            if (loginDelayMs > 0) await new Promise((resolve) => setTimeout(resolve, loginDelayMs));
            if (tripped) return route.abort('blockedbyclient');
            return route.continue();
          }
          if (method === 'POST' && url.pathname === REGISTER_PATH && holdRegister) {
            heldRegisters += 1;
            return route.abort('blockedbyclient');
          }
          return emergencyStop(where, route);
        }

        if (url.origin === FRONTEND_ORIGIN) {
          if (isRead) return route.continue();
          return emergencyStop(where, route);
        }

        // Other hosts: never contacted. Writes there count as unexpected writes too.
        if (!isRead) return emergencyStop(where, route);
        blockedExternal.push(where);
        return route.abort('blockedbyclient');
      };

      await context.route('**/*', async (route) => {
        try {
          await handle(route);
        } catch {
          await route.abort('failed').catch(() => undefined);
        }
      });

      await use({
        blockedWrites,
        blockedExternal,
        apiRequests,
        loginRequests: () => logins,
        allowLogins: (max) => {
          maxLogins = max;
        },
        delayLogins: (ms) => {
          loginDelayMs = ms;
        },
        holdBackRegister: () => {
          holdRegister = true;
        },
        heldBackRegisters: () => heldRegisters,
      });

      if (blockedExternal.length) testInfo.annotations.push({ type: 'blocked external', description: [...new Set(blockedExternal)].join('\n') });
      testInfo.annotations.push({ type: 'API requests sent', description: [...new Set(apiRequests)].join('\n') });
      expect(blockedWrites, 'UNEXPECTED WRITE REQUEST: run stopped').toEqual([]);
    },
    { auto: true },
  ],
});

export { expect };
