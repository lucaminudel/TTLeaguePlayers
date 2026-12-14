import type { Ref } from 'react';

interface StandingsTeamButtonProps {
    teamName: string;
    league: string;
    season: string;
    division?: string;
    selected?: boolean;
    ref?: Ref<HTMLButtonElement>;
    onClick: () => void;
}

export function StandingsTeamButton({ teamName, league, season, division, selected, ref, onClick }: StandingsTeamButtonProps) {
    return (
        <button ref={ref} type="button"
            className={`w-full bg-primary border border-gray-600 rounded-lg relative flex justify-center items-center focus-visible:outline-2 focus-visible:outline-offset-2 ${selected ? 'cursor-pointer' : 'hover:bg-gray-700 transition'}`}
            onClick={onClick}
            aria-expanded={Boolean(selected)}
            data-testid={selected ? 'active-season-header' : undefined}
        >
            <span className="text-center">
                <span className="block text-lg font-bold text-main-text">{teamName}</span>{' '}
                <span className="block text-sm text-secondary-text">{league} - {season}{division && ` · ${division}`}</span>
            </span>
            {selected && <span aria-hidden="true" className="absolute right-4 text-2xl text-secondary-text">▶</span>}
        </button>
    );
}
