// Static SVG icons (Lucide, ISC licence) used by the checkout scripts. Fixed markup only: never put external data here.
window.YotillIcons = (() => {
    const s = (size, body) => `<svg xmlns="http://www.w3.org/2000/svg" width="${size}" height="${size}" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">${body}</svg>`;
    return {
        wallet: s(19, '<path d="M19 7V4a1 1 0 0 0-1-1H5a2 2 0 0 0 0 4h15a1 1 0 0 1 1 1v4h-3a2 2 0 0 0 0 4h3a1 1 0 0 0 1-1v-2a1 1 0 0 0-1-1"/><path d="M3 5v14a2 2 0 0 0 2 2h15a1 1 0 0 0 1-1v-4"/>'),
        chevron: s(14, '<path d="m9 18 6-6-6-6"/>'),
        check: s(16, '<path d="M20 6 9 17l-5-5"/>'),
        checkSmall: s(13, '<path d="M20 6 9 17l-5-5"/>'),
        clock: s(16, '<circle cx="12" cy="12" r="10"/><path d="M12 6v6l4 2"/>'),
        clockSmall: s(13, '<circle cx="12" cy="12" r="10"/><path d="M12 6v6l4 2"/>'),
        alert: s(16, '<circle cx="12" cy="12" r="10"/><line x1="12" x2="12" y1="8" y2="12"/><line x1="12" x2="12.01" y1="16" y2="16"/>'),
        x: s(16, '<path d="M18 6 6 18"/><path d="m6 6 12 12"/>'),
        arrow: s(17, '<path d="M7 7h10v10"/><path d="M7 17 17 7"/>'),
    };
})();

// Background of the checkout card's stage, by state (same gradients as the design).
window.YotillStage = state => {
    const g = {
        default: 'linear-gradient(118deg, #EDF5FA 0%, #D9EEF3 48%, #F3EFE6 100%)',
        verified: 'linear-gradient(118deg, #E2F4EC 0%, #D5EFE8 50%, #F3EFE6 100%)',
        swapping: 'linear-gradient(118deg, #D9EEF3 0%, #E0F2FE 50%, #EDF5FA 100%)',
        rejected: 'linear-gradient(118deg, #FEE2E2 0%, #FCE8E5 52%, #F3EFE6 100%)',
    };
    const stage = document.querySelector('.checkout-shell .ambient-stage');
    if (!stage) return;
    stage.style.backgroundImage = g[state] || g.default;
    stage.classList.toggle('stage-rejected', state === 'rejected');
    stage.classList.toggle('stage-swapping', state === 'swapping');
};
