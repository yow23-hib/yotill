// Yotill: poll /api/invoices/{id}/status until the payment is verified on-chain (or fails).
// The server decides; this page only shows what the server verified.
(() => {
    'use strict';
    const el = (tag, cls, text) => { const e = document.createElement(tag); if (cls) e.className = cls; if (text != null) e.textContent = text; return e; };

    function solscan(sig) {
        const a = el('a', 'small d-block mt-1', 'View transaction on Solscan');
        a.href = `https://solscan.io/tx/${encodeURIComponent(sig)}`;
        a.target = '_blank'; a.rel = 'noopener';
        return a;
    }

    window.YotillPollStatus = function (invoiceId, container, onFailed) {
        const line = el('div', 'small mt-1', 'Checking the Solana blockchain…');
        container.append(line);
        let tries = 0;
        const tick = async () => {
            tries++;
            try {
                const res = await fetch(`/api/invoices/${invoiceId}/status`, { cache: 'no-store' });
                const s = await res.json();
                if (res.ok && s.status === 'Confirmed') {
                    container.className = 'alert alert-success';
                    container.replaceChildren(
                        el('div', 'fw-semibold', 'Paid. Verified on the Solana blockchain.'),
                        el('div', 'small', `Merchant received ${s.usdcReceived} USDC.`));
                    if (s.signature) container.append(solscan(s.signature));
                    return;
                }
                if (res.ok && s.status === 'Failed') {
                    container.className = 'alert alert-danger';
                    container.replaceChildren(el('div', 'fw-semibold', 'The payment did not go through. Nothing was paid.'), el('div', 'small', s.detail || ''));
                    if (onFailed) onFailed(container);
                    return;
                }
                line.textContent = s.detail || 'Waiting for the transaction to confirm…';
            } catch {
                line.textContent = 'Connection problem. Still checking…';
            }
            setTimeout(tick, tries < 10 ? 3000 : 10000);
        };
        setTimeout(tick, 2000);
    };

    // Page opened while a payment is already being verified.
    const pending = document.querySelector('[data-poll-invoice]');
    if (pending) window.YotillPollStatus(pending.dataset.pollInvoice, pending, () => {
        const again = el('a', 'btn btn-outline-secondary btn-sm mt-2', 'Try again');
        again.href = location.pathname;
        pending.append(again);
    });
})();
