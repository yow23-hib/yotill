// Yotill: poll /api/invoices/{id}/status until the payment is verified on-chain (or fails).
// The server decides; when it confirms, the page reloads and the server renders the receipt.
(() => {
    'use strict';

    window.YotillPollStatus = function (invoiceId, { onUpdate, onFailed } = {}) {
        let tries = 0;
        const tick = async () => {
            tries++;
            try {
                const res = await fetch(`/api/invoices/${invoiceId}/status`, { cache: 'no-store' });
                const s = await res.json();
                if (res.ok && s.status === 'Confirmed') { location.reload(); return; }
                if (res.ok && s.status === 'Failed') { onFailed?.(s.detail || ''); return; }
                onUpdate?.(s.detail || 'Waiting for the transaction to confirm…');
            } catch {
                onUpdate?.('Connection problem. Still checking…');
            }
            setTimeout(tick, tries < 10 ? 3000 : 10000);
        };
        setTimeout(tick, 2000);
    };

    // Page opened while a payment is already being verified (server-rendered block).
    const pending = document.querySelector('[data-poll-invoice]');
    if (pending) {
        const line = pending.querySelector('[data-role=poll-line]');
        window.YotillPollStatus(pending.dataset.pollInvoice, {
            onUpdate: text => { if (line) line.textContent = text; },
            onFailed: () => location.reload(),   // the server shows the failure and the pay form again
        });
    }
})();
