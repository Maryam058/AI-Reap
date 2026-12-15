// A stored session is only used if it has the shape the app writes itself (AuthContext saveState).
// Anything else is dropped from both storages and the tab starts signed out, instead of crashing the
// screens that read roles/displayName. No server is involved.
import { cleanup, render, screen } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, test } from 'vitest';
import { AuthProvider, useAuth } from '../../src/auth/AuthContext';

const KEY = 'aireap.auth';
const VALID = { token: 't-ba', userId: 'u-ba', email: 'ba@example.invalid', displayName: 'Bea Analyst', roles: ['BusinessAnalyst'] };

function Probe() {
  const { token, userId, email, displayName, roles, hasRole } = useAuth();
  return (
    <span data-testid="auth">
      {JSON.stringify({ token, userId, email, displayName, roles, isAdmin: hasRole('Administrator') })}
    </span>
  );
}

const shown = () => JSON.parse(screen.getByTestId('auth').textContent ?? 'null');
const SIGNED_OUT = { token: null, userId: null, email: null, displayName: null, roles: [], isAdmin: false };
const stored = () => ({ local: localStorage.getItem(KEY), session: sessionStorage.getItem(KEY) });

const { roles: _roles, ...noRoles } = VALID;
const { displayName: _name, ...noDisplayName } = VALID;

const MALFORMED: [string, string][] = [
  ['invalid JSON', '{not json'],
  ['empty string', ''],
  ['JSON null', 'null'],
  ['JSON string', '"abc"'],
  ['JSON array', JSON.stringify([VALID])],
  ['empty object', '{}'],
  ['token missing', JSON.stringify({ ...VALID, token: undefined })],
  ['token empty', JSON.stringify({ ...VALID, token: '' })],
  ['token a number', JSON.stringify({ ...VALID, token: 42 })],
  ['token an object', JSON.stringify({ ...VALID, token: { t: 1 } })],
  ['roles missing', JSON.stringify(noRoles)],
  ['roles null', JSON.stringify({ ...VALID, roles: null })],
  ['roles a string', JSON.stringify({ ...VALID, roles: 'Administrators' })],
  ['roles an empty string', JSON.stringify({ ...VALID, roles: '' })],
  ['roles a number', JSON.stringify({ ...VALID, roles: 5 })],
  ['roles an object', JSON.stringify({ ...VALID, roles: { 0: 'BusinessAnalyst' } })],
  ['roles mixed types', JSON.stringify({ ...VALID, roles: ['BusinessAnalyst', 1, null] })],
  ['displayName missing', JSON.stringify(noDisplayName)],
  ['displayName a number', JSON.stringify({ ...VALID, displayName: 5 })],
  ['displayName an object', JSON.stringify({ ...VALID, displayName: { first: 'Bea' } })],
  ['userId a number', JSON.stringify({ ...VALID, userId: 7 })],
  ['email an array', JSON.stringify({ ...VALID, email: ['ba@example.invalid'] })],
];

describe('stored session validation', () => {
  beforeEach(() => {
    localStorage.clear();
    sessionStorage.clear();
  });
  afterEach(cleanup);

  for (const area of ['localStorage', 'sessionStorage'] as const) {
    describe(`in ${area}`, () => {
      test.each(MALFORMED)('%s: starts signed out and clears both storages', (_label, raw) => {
        window[area].setItem(KEY, raw);
        render(<AuthProvider><Probe /></AuthProvider>);
        expect(shown()).toEqual(SIGNED_OUT);
        expect(stored()).toEqual({ local: null, session: null });
      });

      test('a valid session is used as stored and kept', () => {
        const raw = JSON.stringify(VALID);
        window[area].setItem(KEY, raw);
        render(<AuthProvider><Probe /></AuthProvider>);
        expect(shown()).toEqual({ ...VALID, isAdmin: false });
        expect(window[area].getItem(KEY)).toBe(raw);
      });

      test('an empty roles array is valid (signed up, no role yet)', () => {
        const raw = JSON.stringify({ ...VALID, roles: [] });
        window[area].setItem(KEY, raw);
        render(<AuthProvider><Probe /></AuthProvider>);
        expect(shown()).toEqual({ ...VALID, roles: [], isAdmin: false });
        expect(window[area].getItem(KEY)).toBe(raw);
      });
    });
  }

  test('null userId, email and displayName are allowed', () => {
    localStorage.setItem(KEY, JSON.stringify({ ...VALID, userId: null, email: null, displayName: null }));
    render(<AuthProvider><Probe /></AuthProvider>);
    expect(shown()).toEqual({ ...VALID, userId: null, email: null, displayName: null, isAdmin: false });
  });

  test('a role string is not matched by substring', () => {
    // Before validation, roles: "Administrators" made hasRole('Administrator') true via String.includes.
    localStorage.setItem(KEY, JSON.stringify({ ...VALID, roles: 'Administrators' }));
    render(<AuthProvider><Probe /></AuthProvider>);
    expect(shown().isAdmin).toBe(false);
  });

  test('a malformed sessionStorage session is not replaced by the localStorage one: both are cleared', () => {
    sessionStorage.setItem(KEY, JSON.stringify({ ...VALID, roles: null }));
    localStorage.setItem(KEY, JSON.stringify(VALID));
    render(<AuthProvider><Probe /></AuthProvider>);
    expect(shown()).toEqual(SIGNED_OUT);
    expect(stored()).toEqual({ local: null, session: null });
  });
});
