import { test as base, expect, type Route } from '@playwright/test';

/**
 * Network guard for mocked AI-REAP tests. It fails closed: every request the browser makes is
 * intercepted, and nothing reaches the AI-REAP backend.
 *
 *  - POST /api/auth/login and POST /api/auth/register -> fulfilled from the mock the test sets
 *    (aborted and recorded as a blocked write if none is set). Neither ever reaches the backend.
 *  - Any other POST/PUT/PATCH/DELETE (anywhere) -> aborted and recorded; the test then fails.
 *  - GET to the backend -> fulfilled from stubs (unknown paths get a 404 stub, never the real API).
 *  - GET to the Vite dev server -> allowed (the app's own HTML/JS/CSS).
 *  - Anything else (other hosts) -> aborted.
 *
 * Only method + origin + path are recorded. Request bodies (which carry the password) and
 * headers (which could carry a token) are never read or stored.
 */

export const FRONTEND_ORIGIN = 'http://localhost:5173';
export const API_ORIGIN = 'http://localhost:5299';
export const LOGIN_PATH = '/api/auth/login';
export const REGISTER_PATH = '/api/auth/register';

export interface LoginMock {
  status: number;
  /** A string is sent as text/plain (the API's error text); anything else as JSON. */
  body: unknown;
  headers?: Record<string, string>;
  /** When set, the response is held until this promise resolves. */
  gate?: Promise<void>;
  /** Fail the request as a network error instead of answering (status/body are then ignored). */
  networkError?: boolean;
}

/** Same shape as LoginMock. The real API answers a failed sign-up with a JSON array of messages. */
export type RegisterMock = LoginMock;

export interface ApiGuard {
  setLoginResponse(mock: LoginMock): void;
  /** Number of login requests the page sent (mocked or not). */
  loginRequests(): number;
  setRegisterResponse(mock: RegisterMock): void;
  /** Number of registration requests the page sent (mocked or not). */
  registerRequests(): number;
  /** Non-GET requests that were blocked. Must stay empty. */
  readonly blockedWrites: string[];
  /** Backend GETs with no stub (answered 404 locally). Informational. */
  readonly unstubbedGets: string[];
  /**
   * Override the local answer to a backend GET (exact path), e.g. a 401 to simulate an expired token.
   * Still answered by the guard: GETs never reach the backend either way.
   */
  setGetResponse(path: string, response: { status: number; body: unknown }): void;
  /**
   * Answer backend GETs from a function (for paths with ids or query strings). Return undefined to
   * fall through to setGetResponse / built-in stubs / a local 404. Only ever consulted for GET.
   */
  setGetResolver(resolve: GetResolver): void;
  /** Backend GETs answered so far, as "path" (no query, no headers). */
  readonly answeredGets: string[];
  /** Requests to other hosts that were aborted. Informational. */
  readonly blockedExternal: string[];
}

export type GetResolver = (path: string, query: URLSearchParams) => { status: number; body: unknown } | undefined;

const CORS_HEADERS = {
  'access-control-allow-origin': FRONTEND_ORIGIN,
  'access-control-allow-headers': 'content-type, authorization',
  'access-control-allow-methods': 'GET, POST, PUT, PATCH, DELETE, OPTIONS',
  'access-control-expose-headers': 'retry-after',
};

/** Backend GET stubs, by exact path. Empty data keeps the dashboard and shell rendering. */
const GET_STUBS: Record<string, unknown> = {
  '/api/projects': [],
  '/api/notifications': [],
};

export const test = base.extend<{ apiGuard: ApiGuard }>({
  apiGuard: [
    async ({ context }, use, testInfo) => {
      // The only writes the guard answers (locally, from mocks). Everything else non-GET is blocked.
      const mockedWrites: Record<string, { mock: LoginMock | null; count: number }> = {
        [LOGIN_PATH]: { mock: null, count: 0 },
        [REGISTER_PATH]: { mock: null, count: 0 },
      };
      const blockedWrites: string[] = [];
      const unstubbedGets: string[] = [];
      const answeredGets: string[] = [];
      const getOverrides = new Map<string, { status: number; body: unknown }>();
      let getResolver: GetResolver | null = null;
      const blockedExternal: string[] = [];

      const handle = async (route: Route) => {
        const request = route.request();
        const method = request.method();
        const url = new URL(request.url());
        const where = `${method} ${url.origin}${url.pathname}`;
        const isApi = url.origin === API_ORIGIN;

        // CORS preflight for the cross-origin API calls: answered locally.
        if (isApi && method === 'OPTIONS') {
          return route.fulfill({ status: 204, headers: CORS_HEADERS });
        }

        const mocked = isApi && method === 'POST' && Object.hasOwn(mockedWrites, url.pathname) ? mockedWrites[url.pathname] : null;
        if (mocked) {
          mocked.count += 1;
          const mock = mocked.mock;
          if (!mock) {
            blockedWrites.push(`${where} (no mock set)`);
            return route.abort('blockedbyclient');
          }
          if (mock.gate) await mock.gate;
          // Simulated network failure: dropped locally, never sent on.
          if (mock.networkError) return route.abort('failed');
          const isJson = typeof mock.body !== 'string';
          return route.fulfill({
            status: mock.status,
            headers: { ...CORS_HEADERS, ...(mock.headers ?? {}) },
            contentType: isJson ? 'application/json' : 'text/plain; charset=utf-8',
            body: isJson ? JSON.stringify(mock.body) : String(mock.body),
          });
        }

        if (method !== 'GET' && method !== 'HEAD') {
          blockedWrites.push(where);
          return route.abort('blockedbyclient');
        }

        if (isApi) {
          answeredGets.push(url.pathname);
          const override = getResolver?.(url.pathname, url.searchParams) ?? getOverrides.get(url.pathname);
          if (override) {
            const isJson = typeof override.body !== 'string';
            return route.fulfill({
              status: override.status,
              headers: CORS_HEADERS,
              contentType: isJson ? 'application/json' : 'text/plain; charset=utf-8',
              body: isJson ? JSON.stringify(override.body) : String(override.body),
            });
          }
          if (url.pathname in GET_STUBS) {
            return route.fulfill({ status: 200, headers: CORS_HEADERS, json: GET_STUBS[url.pathname] });
          }
          unstubbedGets.push(where);
          return route.fulfill({ status: 404, headers: CORS_HEADERS, contentType: 'text/plain', body: 'Not stubbed in mocked E2E' });
        }

        if (url.origin === FRONTEND_ORIGIN) {
          return route.continue();
        }

        blockedExternal.push(where);
        return route.abort('blockedbyclient');
      };

      await context.route('**/*', async (route) => {
        try {
          await handle(route);
        } catch {
          // Fail closed: if the guard itself breaks, the request is dropped, never let through.
          await route.abort('failed').catch(() => undefined);
        }
      });

      await use({
        setLoginResponse: (mock) => {
          mockedWrites[LOGIN_PATH].mock = mock;
        },
        loginRequests: () => mockedWrites[LOGIN_PATH].count,
        setRegisterResponse: (mock) => {
          mockedWrites[REGISTER_PATH].mock = mock;
        },
        registerRequests: () => mockedWrites[REGISTER_PATH].count,
        setGetResponse: (path, response) => {
          getOverrides.set(path, response);
        },
        setGetResolver: (resolve) => {
          getResolver = resolve;
        },
        answeredGets,
        blockedWrites,
        unstubbedGets,
        blockedExternal,
      });

      if (unstubbedGets.length) testInfo.annotations.push({ type: 'unstubbed GET (404 locally)', description: [...new Set(unstubbedGets)].join('\n') });
      if (blockedExternal.length) testInfo.annotations.push({ type: 'blocked external', description: [...new Set(blockedExternal)].join('\n') });
      expect(blockedWrites, 'Unexpected write requests were blocked by the guard').toEqual([]);
    },
    { auto: true },
  ],
});

export { expect };
