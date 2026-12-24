import { useEffect, type ReactNode } from 'react';
import { Navigate, useLocation, useNavigate } from 'react-router-dom';
import { useAuth } from '../auth/AuthContext';
import { Layout } from './Layout';

export function ProtectedRoute({ children, role }: { children: ReactNode; role?: string }) {
  const { token, roles, hasRole, logout } = useAuth();
  const navigate = useNavigate();
  const location = useLocation();

  // Signed out: redirect on every location change, not only when this component first renders.
  // A Back pressed just after sign-out can return to the same history entry (same location.key)
  // while the sign-out navigation is still pending; the router then hands us a new location
  // object, so depending on the object itself makes the redirect run again instead of leaving a
  // blank page. /login is outside ProtectedRoute, so this cannot loop.
  // Back/Forward to an entry opened by a full page load (no router key, still a POP) gives an
  // identical location object, so this effect would not re-run; while signed out, also redirect on
  // popstate. The listener exists only while signed out and is removed on unmount or sign-in.
  useEffect(() => {
    if (token) return;
    navigate('/login', { replace: true });
    const onPopState = () => navigate('/login', { replace: true });
    window.addEventListener('popstate', onPopState);
    return () => window.removeEventListener('popstate', onPopState);
  }, [token, location, navigate]);

  if (!token) {
    return null;
  }

  // Signed up but not yet given a role: the API refuses everything for this account, so say why.
  if (roles.length === 0) {
    return (
      <Layout>
        <div className="card">
          <h2>Waiting for a role</h2>
          <p>
            Your account has been created but has no role yet, so you cannot open projects. Ask an administrator to
            assign you one, then sign in again.
          </p>
          <button
            type="button"
            onClick={() => {
              logout();
              navigate('/login');
            }}
          >
            Sign out
          </button>
        </div>
      </Layout>
    );
  }

  // UI convenience only — the backend enforces the role on every request.
  if (role && !hasRole(role)) {
    return <Navigate to="/projects" replace />;
  }

  return <>{children}</>;
}
