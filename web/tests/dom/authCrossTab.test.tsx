// A tab opened before another tab signed in as someone else must not keep acting as the previous user
// (that made a Reviewer's approval come back as "you are its author": the old tab still sent the BA's token).
// A tab with its own session (unchecked "remember me") keeps it. No server is involved.
import { act, cleanup, render, screen } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import { AuthProvider, useAuth } from '../../src/auth/AuthContext';

const KEY = 'aireap.auth';
const session = (userId: string, email: string) =>
  JSON.stringify({ token: `t-${userId}`, userId, email, displayName: email, roles: ['Reviewer'] });

function Who() {
  const { email } = useAuth();
  return <span data-testid="who">{email ?? 'signed out'}</span>;
}

function otherTabWrites(value: string | null) {
  if (value === null) localStorage.removeItem(KEY);
  else localStorage.setItem(KEY, value);
  act(() => {
    window.dispatchEvent(new StorageEvent('storage', { key: KEY, newValue: value, storageArea: localStorage }));
  });
}

describe('auth across tabs', () => {
  const reload = vi.fn();

  beforeEach(() => {
    localStorage.clear();
    sessionStorage.clear();
    reload.mockReset();
    Object.defineProperty(window, 'location', { configurable: true, value: { ...window.location, reload } });
  });
  afterEach(cleanup);

  test('another tab signing in as a different user reloads this tab instead of keeping the old user', () => {
    localStorage.setItem(KEY, session('ba', 'maryam@aireap.com'));
    render(<AuthProvider><Who /></AuthProvider>);
    expect(screen.getByTestId('who').textContent).toBe('maryam@aireap.com');

    otherTabWrites(session('rev', 'arya@aireap.com'));
    expect(reload).toHaveBeenCalledTimes(1);
  });

  test('another tab signing out signs this tab out', () => {
    localStorage.setItem(KEY, session('ba', 'maryam@aireap.com'));
    render(<AuthProvider><Who /></AuthProvider>);

    otherTabWrites(null);
    expect(screen.getByTestId('who').textContent).toBe('signed out');
    expect(reload).not.toHaveBeenCalled();
  });

  test.each([
    ['roles missing', JSON.stringify({ token: 't-x', userId: 'x', email: 'x@aireap.com', displayName: 'x' })],
    ['roles not an array', JSON.stringify({ token: 't-x', userId: 'x', email: 'x@aireap.com', displayName: 'x', roles: 'Reviewer' })],
    ['displayName a number', JSON.stringify({ token: 't-x', userId: 'x', email: 'x@aireap.com', displayName: 5, roles: ['Reviewer'] })],
    ['invalid JSON', '{not json'],
  ])('another tab writing a malformed session (%s) signs this tab out and clears it', (_label, raw) => {
    localStorage.setItem(KEY, session('ba', 'maryam@aireap.com'));
    render(<AuthProvider><Who /></AuthProvider>);

    otherTabWrites(raw);
    expect(screen.getByTestId('who').textContent).toBe('signed out');
    expect(localStorage.getItem(KEY)).toBeNull();
    expect(sessionStorage.getItem(KEY)).toBeNull();
    expect(reload).not.toHaveBeenCalled();
  });

  test('a tab with its own valid session keeps it when another tab writes a malformed one', () => {
    sessionStorage.setItem(KEY, session('ba', 'maryam@aireap.com'));
    render(<AuthProvider><Who /></AuthProvider>);

    otherTabWrites(JSON.stringify({ token: 't-x', userId: 'x', email: 'x@aireap.com', displayName: 'x', roles: null }));
    expect(screen.getByTestId('who').textContent).toBe('maryam@aireap.com');
    expect(sessionStorage.getItem(KEY)).not.toBeNull();
    expect(reload).not.toHaveBeenCalled();
  });

  test('a tab with its own session keeps it when another tab signs in', () => {
    sessionStorage.setItem(KEY, session('ba', 'maryam@aireap.com'));
    render(<AuthProvider><Who /></AuthProvider>);

    otherTabWrites(session('rev', 'arya@aireap.com'));
    expect(screen.getByTestId('who').textContent).toBe('maryam@aireap.com');
    expect(reload).not.toHaveBeenCalled();
  });
});
