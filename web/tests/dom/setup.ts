// Network guard for the DOM tests: no test may send a real request (the dev API listens on localhost:5299).
// fetch is replaced before any test file loads. A call never reaches the network: it is recorded and rejected,
// and the test that made it fails in afterEach, even if the code under test caught the error. A test that
// needs a response mocks the api module (vi.mock) or fetch itself (vi.spyOn / vi.stubGlobal); restoring
// those mocks brings back this guard, never the real fetch.
import { afterAll, afterEach } from 'vitest';

const blocked: string[] = [];

function describeRequest(input: RequestInfo | URL, init?: RequestInit): string {
  const url = typeof input === 'string' ? input : input instanceof URL ? input.href : input.url;
  const method = init?.method ?? (typeof input === 'object' && 'method' in input ? input.method : 'GET');
  return `${method.toUpperCase()} ${url}`;
}

function guardedFetch(input: RequestInfo | URL, init?: RequestInit): Promise<Response> {
  const request = describeRequest(input, init);
  blocked.push(request);
  return Promise.reject(new TypeError(`Network guard: blocked real request ${request} (mock it in the test)`));
}

globalThis.fetch = guardedFetch as typeof fetch;

function failOnBlocked(when: string) {
  if (blocked.length === 0) return;
  const requests = blocked.splice(0);
  throw new Error(`Network guard: ${requests.length} unmocked request(s) ${when}:\n  ${requests.join('\n  ')}`);
}

afterEach(() => failOnBlocked('in this test'));
afterAll(() => failOnBlocked('after the last test of this file'));
