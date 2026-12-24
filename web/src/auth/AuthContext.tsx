import { createContext, useContext, useEffect, useMemo, useRef, useState, type ReactNode } from 'react';
import { apiClient, setUnauthorizedHandler } from '../api/client';
import type { AuthResponse, LoginRequest, RegisterRequest } from '../api/types';

interface AuthState {
  token: string | null;
  userId: string | null;
  email: string | null;
  displayName: string | null;
  roles: string[];
}

interface AuthContextValue extends AuthState {
  login: (request: LoginRequest, remember?: boolean) => Promise<void>;
  register: (request: RegisterRequest) => Promise<void>;
  logout: () => void;
  hasRole: (role: string) => boolean;
}

const STORAGE_KEY = 'aireap.auth';
const EMPTY_STATE: AuthState = { token: null, userId: null, email: null, displayName: null, roles: [] };

const AuthContext = createContext<AuthContextValue | undefined>(undefined);

const isStringOrNull = (value: unknown): value is string | null => value === null || typeof value === 'string';

/**
 * The stored session, only if it has the shape saveState writes. Anything else (edited by hand, written
 * by another build, corrupted) would crash the screens that read it (roles.length, roles.join), so it is
 * rejected rather than repaired.
 */
function parseState(raw: string): AuthState | null {
  let value: unknown;
  try {
    value = JSON.parse(raw);
  } catch {
    return null;
  }
  if (typeof value !== 'object' || value === null || Array.isArray(value)) return null;
  const s = value as Record<string, unknown>;
  if (typeof s.token !== 'string' || s.token === '') return null;
  if (!Array.isArray(s.roles) || !s.roles.every((r) => typeof r === 'string')) return null;
  if (!isStringOrNull(s.userId) || !isStringOrNull(s.email) || !isStringOrNull(s.displayName)) return null;
  return { token: s.token, userId: s.userId, email: s.email, displayName: s.displayName, roles: [...s.roles] };
}

function loadState(): AuthState {
  // sessionStorage (unchecked "remember me") wins if present; otherwise fall back to a
  // persisted localStorage session.
  const raw = sessionStorage.getItem(STORAGE_KEY) ?? localStorage.getItem(STORAGE_KEY);
  if (raw === null) {
    return EMPTY_STATE;
  }
  const state = parseState(raw);
  if (state) {
    return state;
  }
  // An unusable session is dropped from both storages, so the next load starts signed out too.
  localStorage.removeItem(STORAGE_KEY);
  sessionStorage.removeItem(STORAGE_KEY);
  return EMPTY_STATE;
}

function saveState(response: AuthResponse, remember: boolean): AuthState {
  const state: AuthState = {
    token: response.token,
    userId: response.userId,
    email: response.email,
    displayName: response.displayName,
    roles: response.roles,
  };
  const json = JSON.stringify(state);
  if (remember) {
    localStorage.setItem(STORAGE_KEY, json);
    sessionStorage.removeItem(STORAGE_KEY);
  } else {
    sessionStorage.setItem(STORAGE_KEY, json);
    localStorage.removeItem(STORAGE_KEY);
  }
  return state;
}

export function AuthProvider({ children }: { children: ReactNode }) {
  const [state, setState] = useState<AuthState>(loadState);
  const stateRef = useRef(state);
  stateRef.current = state;

  useEffect(() => {
    setUnauthorizedHandler(() => {
      localStorage.removeItem(STORAGE_KEY);
      sessionStorage.removeItem(STORAGE_KEY);
      setState(EMPTY_STATE);
    });
    return () => setUnauthorizedHandler(null);
  }, []);

  // Another tab of this browser signed in as someone else, or signed out. Without this, a tab opened
  // earlier keeps sending the previous user's token while the person believes they switched accounts
  // (e.g. a Reviewer's approval refused as "you are its author" because the tab is still the BA's).
  // A tab with its own session (unchecked "remember me", sessionStorage) keeps it: loadState prefers it.
  useEffect(() => {
    const onStorage = (event: StorageEvent) => {
      if (event.storageArea !== localStorage || (event.key !== STORAGE_KEY && event.key !== null)) return;
      const next = loadState();
      const current = stateRef.current;
      if (next.userId === current.userId && next.token === current.token) return;
      // A different person: reload so no project data or open card from the previous user survives.
      if (current.userId && next.userId && next.userId !== current.userId) {
        window.location.reload();
        return;
      }
      setState(next);
    };
    window.addEventListener('storage', onStorage);
    return () => window.removeEventListener('storage', onStorage);
  }, []);

  const value = useMemo<AuthContextValue>(
    () => ({
      ...state,
      login: async (request, remember = true) => {
        const response = await apiClient.post<AuthResponse>('/api/auth/login', request);
        setState(saveState(response, remember));
      },
      register: async (request) => {
        const response = await apiClient.post<AuthResponse>('/api/auth/register', request);
        setState(saveState(response, true));
      },
      logout: () => {
        localStorage.removeItem(STORAGE_KEY);
        sessionStorage.removeItem(STORAGE_KEY);
        setState(EMPTY_STATE);
      },
      hasRole: (role) => state.roles.includes(role),
    }),
    [state],
  );

  return <AuthContext.Provider value={value}>{children}</AuthContext.Provider>;
}

export function useAuth(): AuthContextValue {
  const ctx = useContext(AuthContext);
  if (!ctx) {
    throw new Error('useAuth must be used within an AuthProvider');
  }
  return ctx;
}
