import { useEffect, useId, useRef, useState, type ReactNode } from 'react';
import './StrategyInfo.css';

export function StrategyInfo({ children }: { children: ReactNode }) {
    const [open, setOpen] = useState(false);
    const contentId = useId();
    const explanation = useRef<HTMLDivElement>(null);

    useEffect(() => {
        if (open) {
            const reducedMotion = window.matchMedia('(prefers-reduced-motion: reduce)').matches;
            explanation.current?.scrollIntoView({ behavior: reducedMotion ? 'instant' : 'smooth', block: 'start' });
        }
    }, [open]);

    return (
        <div className="strategy-explanation" ref={explanation}>
            <button
                type="button"
                className="strategy-info-button"
                aria-expanded={open}
                aria-controls={contentId}
                onClick={() => { setOpen(value => !value); }}
            >
                {open ? 'Close' : 'Info'}
            </button>
            <div id={contentId} className="strategy-explanation-content" hidden={!open}>{children}</div>
        </div>
    );
}
