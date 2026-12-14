import React, { useState } from 'react';
import { Link, useNavigate } from 'react-router-dom';
import { useAuth } from '../../hooks/useAuth';
import { drainFrontendEvents } from '../../service/frontend-diagnostics/FrontendEventQueue';

interface MenuItem {
    label: string;
    path?: string;
    testId?: string;
    visibleToAuthenticatedPlayerOrCaptain: boolean;
    visibleToAllAuthenticated: boolean;
    visibleToAuthenticatedClubManager: boolean;
    visibleToAuthenticatedCaptain: boolean;
    visibleToUnauthenticated: boolean;
}

export const MainMenu: React.FC = () => {
    const [isOpen, setIsOpen] = useState(false);
    const navigate = useNavigate();
    const { isAuthenticated, isPlayerOrCaptain, isClubManager, isCaptain, username, activeSeasons, managedClubs, userAttributesLoadFailed, signOut } = useAuth();

    const menuItems: MenuItem[] = [
        {
            label: 'Home',
            path: '/',
            visibleToAuthenticatedPlayerOrCaptain: true,
            visibleToAuthenticatedClubManager: true,
            visibleToAuthenticatedCaptain: true,
            visibleToAllAuthenticated: true,
            visibleToUnauthenticated: true
        },
        {
            label: 'Matches',
            path: '/kudos',
            testId: 'main-menu-nav-matches-and-kudos',
            visibleToAuthenticatedPlayerOrCaptain: true,
            visibleToAllAuthenticated: false,
            visibleToAuthenticatedClubManager: false,
            visibleToAuthenticatedCaptain: false,
            visibleToUnauthenticated: false
        },
        {
            label: 'Match Planning',
            path: '/match-planning',
            testId: 'main-menu-nav-match-planning',
            visibleToAuthenticatedPlayerOrCaptain: true,
            visibleToAllAuthenticated: false,
            visibleToAuthenticatedClubManager: false,
            visibleToAuthenticatedCaptain: false,
            visibleToUnauthenticated: false
        },
        {
            label: 'Kudos Standings',
            path: '/kudos-standings',
            visibleToAuthenticatedPlayerOrCaptain: true,
            visibleToAllAuthenticated: false,
            visibleToAuthenticatedClubManager: false,
            visibleToAuthenticatedCaptain: false,
            visibleToUnauthenticated: false
        },
        {
            label: 'Invite Teammates',
            path: '/invite-team-members',
            testId: 'main-menu-nav-invite-team-members',
            visibleToAuthenticatedPlayerOrCaptain: false,
            visibleToAllAuthenticated: false,
            visibleToAuthenticatedClubManager: false,
            visibleToAuthenticatedCaptain: true,
            visibleToUnauthenticated: false
        },
        {
            label: 'My Club',
            path: '/my-club-teams',
            testId: 'main-menu-nav-my-club-teams',
            visibleToAuthenticatedPlayerOrCaptain: false,
            visibleToAllAuthenticated: false,
            visibleToAuthenticatedClubManager: true,
            visibleToAuthenticatedCaptain: false,
            visibleToUnauthenticated: false
        },
        {
            label: 'My Club Standings',
            path: '/my-club-standings',
            visibleToAuthenticatedPlayerOrCaptain: false,
            visibleToAllAuthenticated: false,
            visibleToAuthenticatedClubManager: true,
            visibleToAuthenticatedCaptain: false,
            visibleToUnauthenticated: false
        },
        {
            label: 'Promote My Club',
            path: '/promote-my-club',
            visibleToAuthenticatedPlayerOrCaptain: false,
            visibleToAllAuthenticated: false,
            visibleToAuthenticatedClubManager: true,
            visibleToAuthenticatedCaptain: false,
            visibleToUnauthenticated: false
        },
        {
            label: 'Promote My Tournaments',
            path: '/promote-my-tournaments',
            visibleToAuthenticatedPlayerOrCaptain: false,
            visibleToAllAuthenticated: false,
            visibleToAuthenticatedClubManager: true,
            visibleToAuthenticatedCaptain: false,
            visibleToUnauthenticated: false
        },
        {
            label: 'Clubs & Tournaments',
            path: '/clubs-and-tournaments',
            visibleToAuthenticatedPlayerOrCaptain: true,
            visibleToAllAuthenticated: true,
            visibleToAuthenticatedClubManager: true,
            visibleToAuthenticatedCaptain: true,
            visibleToUnauthenticated: true
        },
        {
            label: 'About & Contact Us',
            path: '/about-and-contact-us',
            visibleToAuthenticatedPlayerOrCaptain: true,
            visibleToAllAuthenticated: true,
            visibleToAuthenticatedClubManager: true,
            visibleToAuthenticatedCaptain: true,
            visibleToUnauthenticated: true
        }
    ];

    const toggleMenu = () => {
        if (!isOpen && isAuthenticated) void drainFrontendEvents();
        setIsOpen(!isOpen);
    };

    const handleLogout = () => {
        setIsOpen(false);
        try {
            signOut();
        } catch (error) {
            console.error('Failed to clear the Cognito session during sign-out:', error);
            void navigate('/login', {
                replace: true,
                state: {
                    errorFromPreviousPage: 'There was a problem signing out from your session. Please refresh the page and try again. If the problem persists, contact us.'
                }
            });
            return;
        }

        // Then override navigation to Home after auth state updates
        setTimeout(() => void navigate('/'), 0);
    };

    const hasActiveSeasons = activeSeasons.length > 0;
    const firstSeason = hasActiveSeasons ? activeSeasons[0] : null;
    
    const hasManagedClubs = managedClubs.length > 0;
    const firstClub = hasManagedClubs ? managedClubs[0] : null;

    const welcomeName = firstSeason?.person_name ?? firstClub?.manager_name ?? username;

    return (
        <>
            {/* Hamburger Icon Button */}
            <button
                onClick={toggleMenu}
                className="p-2 text-main-text hover:text-action-accent focus:outline-none z-50 relative"
                aria-label="Toggle Menu"
                data-testid="main-menu-toggle"
            >
                <div className="space-y-1.5">
                    <span className={`block w-8 h-1 bg-current transition-transform duration-300 ${isOpen ? 'rotate-45 translate-y-2.5' : ''}`}></span>
                    <span className={`block w-8 h-1 bg-current transition-opacity duration-300 ${isOpen ? 'opacity-0' : ''}`}></span>
                    <span className={`block w-8 h-1 bg-current transition-transform duration-300 ${isOpen ? '-rotate-45 -translate-y-2.5' : ''}`}></span>
                </div>
            </button>

            {/* Menu Overlay */}
            <div
                data-testid="main-menu-overlay"
                className={`
                fixed inset-0 bg-primary-base z-40 flex flex-col items-center justify-center overflow-y-auto py-8 transition-opacity duration-300 ease-in-out
                ${isOpen ? 'opacity-100 pointer-events-auto' : 'opacity-0 pointer-events-none'}
            `}
            >
                <nav className="w-full">
                    <ul className="flex flex-col space-y-1 text-center">
                        {!isAuthenticated ? (
                            <li>
                                <Link
                                    to="/login"
                                    className="text-2xl font-bold text-main-text hover:text-action-accent transition-colors block py-0.5"
                                    onClick={toggleMenu}
                                    data-testid="main-menu-login-link"
                                >
                                    Log in
                                </Link>
                            </li>
                        ) : (
                            <li className="text-center">
                                {userAttributesLoadFailed && (
                                    <div
                                        role="status"
                                        aria-live="polite"
                                        className="mx-auto mb-4 max-w-md rounded border border-amber-300 bg-amber-950 px-4 py-3 text-base font-semibold leading-snug text-amber-200"
                                        data-testid="main-menu-user-attributes-warning"
                                    >
                                        ⚠️ There is a temporary problem loading your account details. Please refresh the page later. If the problem persists, contact us.
                                    </div>
                                )}
                                <div className="text-red-600 mb-4" data-testid="main-menu-user-info">
                                    <div className="text-lg" data-testid="main-menu-welcome-message">
                                        Welcome,{` ${welcomeName ?? ''}`}
                                    </div>

                                    {managedClubs.map((club, index) => (
                                        <div key={`${club.league}-${club.season}-${club.club_name}-${String(index)}`} className="text-base mt-1" data-testid="main-menu-managed-club">
                                            MANAGER: {' ' + club.club_name}, {club.club_location} ({club.league} {club.season})
                                            {(firstClub?.manager_name && club.manager_name !== firstClub.manager_name) ? ` (${club.manager_name})` : ''}
                                        </div>
                                    ))}
                                    {firstSeason && (
                                        <div className="text-base mt-1" data-testid="main-menu-first-season">
                                            {firstSeason.league} {firstSeason.season} - {firstSeason.team_name}, {firstSeason.team_division}
                                        </div>
                                    )}
                                    {activeSeasons.slice(1).map((season, index) => (
                                        <div key={`${season.league}-${season.season}-${season.team_name}-${season.person_name}-${String(index)}`} className="text-base mt-0.5" data-testid="main-menu-additional-season">
                                            {season.league} {season.season} - {season.team_name}, {season.team_division}
                                            {(firstSeason?.person_name && season.person_name !== firstSeason.person_name) ? ` (${season.person_name})` : ''}
                                        </div>
                                    ))}
                                </div>
                                <button
                                    onClick={handleLogout}
                                    className="text-2xl font-bold text-main-text hover:text-action-accent transition-colors block py-0.5 mx-auto"
                                    data-testid="main-menu-logout-button"
                                >
                                    Log out
                                </button>
                            </li>
                        )}
                        {menuItems.map((item) => {
                            const isVisible = isAuthenticated
                                ? item.visibleToAllAuthenticated || (isPlayerOrCaptain && item.visibleToAuthenticatedPlayerOrCaptain) || (isClubManager && item.visibleToAuthenticatedClubManager) || (isCaptain && item.visibleToAuthenticatedCaptain)

                                : item.visibleToUnauthenticated;

                            if (!isVisible) return null;

                            const isClubManagerOnly = item.visibleToAuthenticatedClubManager
                                && !item.visibleToAuthenticatedPlayerOrCaptain
                                && !item.visibleToAllAuthenticated
                                && !item.visibleToAuthenticatedCaptain
                                && !item.visibleToUnauthenticated;

                            return (
                                <li key={item.label}>
                                    <Link
                                        to={item.path ?? '#'}
                                        className={`text-2xl font-bold transition-colors block py-0.5 ${isClubManagerOnly ? 'text-club-manager-accent hover:text-action-accent' : 'text-main-text hover:text-action-accent'}`}
                                        onClick={toggleMenu}
                                        data-testid={item.testId ?? `main-menu-nav-${item.label.toLowerCase().replace(/\s*&\s*/g, '-and-').replace(/\s+/g, '-')}`}
                                    >
                                        {item.label}
                                    </Link>
                                </li>
                            );
                        })}
                    </ul>
                </nav>
            </div>
        </>
    );
};
