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

function loadState(): AuthState {
  // sessionStorage (unchecked "remember me") wins if present; otherwise fall back to a
  // persisted localStorage session.
  const raw = sessionStorage.getItem(STORAGE_KEY) ?? localStorage.getItem(STORAGE_KEY);
  if (!raw) {
    return EMPTY_STATE;
  }
  try {
    return JSON.parse(raw) as AuthState;
  } catch {
    return EMPTY_STATE;
  }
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
