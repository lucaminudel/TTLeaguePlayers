import { lazy, Suspense } from 'react';
import { HashRouter, Routes, Route } from 'react-router-dom';
import { AuthProvider } from './contexts/AuthContext';
import { useAuth } from './hooks/useAuth';
import { Home } from './pages/Home';
import { Join } from './pages/Join';
import { Login } from './pages/Login';
import { Register } from './pages/Register';
import { ForgotPassword } from './pages/ForgotPassword';
import { Kudos } from './pages/Kudos';
import { MatchPlanning } from './pages/MatchPlanning';
import { AwardKudos } from './pages/AwardKudos';
import { KudosStandings } from './pages/KudosStandings';
import { ClubsAndTournaments } from './pages/ClubsAndTournaments';
import { AboutAndContactUs } from './pages/AboutAndContactUs';
import { MyClubStandings } from './pages/MyClubStandings';
import { PromoteMyClub } from './pages/PromoteMyClub';
import { PromoteMyTournaments } from './pages/PromoteMyTournaments';
import { MyClubTeams } from './pages/MyClubTeams';
import { InviteTeamMembers } from './pages/InviteTeamMembers';
import { ProtectedRoute } from './components/common/ProtectedRoute';
import { TeamCompare } from './pages/TeamCompare';
import { TableForecast } from './pages/TableForecast';

const ExternalContractsLiveTesting = import.meta.env.ENVIRONMENT !== 'prod'
  ? lazy(() => import('./pages/ExternalContractsLiveTesting').then(({ ExternalContractsLiveTesting: page }) => ({ default: page })))
  : null;

/**
 * InitializationGate shows a loading screen while the initial auth check is in progress.
 * Once auth is determined, it renders the routes.
 * This prevents race conditions where the router tries to decide route protection
 * before we know the user's authentication status.
 */
function InitializationGate() {
  const { isLoading } = useAuth();

  // While initial auth check is in progress, show loading screen
  if (isLoading) {
    return (
      <div className="flex items-center justify-center min-h-screen">
        <div className="text-center">
          <div className="inline-block animate-spin rounded-full h-12 w-12 border-b-2 border-blue-600"></div>
          <p className="mt-4 text-gray-600">Initializing...</p>
        </div>
      </div>
    );
  }

  // Only render routes after auth state is determined
  // ProtectedRoute only checks that the user is logged in; 
  // the role gating is inside the page itself

  return (
    <Routes>
      <Route path="/" element={<Home />} />
      <Route path="/:inviteId" element={<Home />} />
      <Route path="/join/:inviteId" element={<Join />} />
      <Route path="/login" element={<Login />} />
      <Route path="/register" element={<Register />} />
      <Route path="/forgot-password" element={<ForgotPassword />} />
      <Route
        path="/kudos"
        element={
          <ProtectedRoute>
            <Kudos />
          </ProtectedRoute>
        }
      />
      <Route path="/match-planning" element={<ProtectedRoute><MatchPlanning /></ProtectedRoute>} />
      <Route
        path="/award-kudos"
        element={
          <ProtectedRoute>
            <AwardKudos />
          </ProtectedRoute>
        }
      />
      <Route
        path="/kudos-standings"
        element={
          <ProtectedRoute>
            <KudosStandings />
          </ProtectedRoute>
        }
      />
      <Route
        path="/my-club-standings"
        element={
          <ProtectedRoute>
            <MyClubStandings />
          </ProtectedRoute>
        }
      />
      <Route
        path="/promote-my-club"
        element={
          <ProtectedRoute>
            <PromoteMyClub />
          </ProtectedRoute>
        }
      />
      <Route
        path="/promote-my-tournaments"
        element={
          <ProtectedRoute>
            <PromoteMyTournaments />
          </ProtectedRoute>
        }
      />
      <Route
        path="/my-club-teams"
        element={
          <ProtectedRoute>
            <MyClubTeams />
          </ProtectedRoute>
        }
      />
      <Route
        path="/invite-team-members"
        element={
          <ProtectedRoute>
            <InviteTeamMembers />
          </ProtectedRoute>
        }
      />
      <Route path="/team-compare" element={<ProtectedRoute><TeamCompare /></ProtectedRoute>} />
      <Route path="/table-forecast" element={<ProtectedRoute><TableForecast /></ProtectedRoute>} />
      <Route path="/clubs-and-tournaments" element={<ClubsAndTournaments />} />
      <Route path="/about-and-contact-us" element={<AboutAndContactUs />} />
      {ExternalContractsLiveTesting && (
        <Route
          path="/external-contracts-live"
          element={
            <Suspense fallback={<p>Loading external contract test…</p>}>
              <ExternalContractsLiveTesting />
            </Suspense>
          }
        />
      )}
    </Routes>
  );
}

function App() {
  return (
    <AuthProvider>
      <HashRouter>
        <InitializationGate />
      </HashRouter>
    </AuthProvider>
  );
}

export default App;
