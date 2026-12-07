// Yotill checkout, step 3: quote + eligibility for the selected token.
// Listens for 'yotill:token-selected' from pay.js. Quotes expire; an expired quote is never used, a fresh one is fetched.
(() => {
    'use strict';
    const root = document.getElementById('pay-app');
    if (!root) return;

    const el = (tag, cls, text) => { const e = document.createElement(tag); if (cls) e.className = cls; if (text != null) e.textContent = text; return e; };
    const fmt = (n, d) => Number(n).toLocaleString('en-NG', { maximumFractionDigits: d });
    const sol = lamports => `${fmt(lamports / 1e9, 6)} SOL`;

    const box = el('div', 'mt-3 d-none');
    root.append(box);

    let current = null;      // { invoiceId, publicKey, token }
    let quote = null;
    let timer = null;
    let seq = 0;

    root.addEventListener('yotill:token-selected', e => {
        current = e.detail.token && e.detail.publicKey ? e.detail : null;
        quote = null;
        clearInterval(timer);
        if (!current) { box.classList.add('d-none'); box.replaceChildren(); return; }
        load();
    });

    // Fetch a fresh quote when the tab becomes visible again and the old one has expired.
    document.addEventListener('visibilitychange', () => {
        if (!document.hidden && current && quote && Date.now() >= Date.parse(quote.expiresAt)) load();
    });

    async function load() {
        const my = ++seq;
        clearInterval(timer);
        box.classList.remove('d-none');
        box.replaceChildren(el('div', 'small text-muted', `Getting a quote for ${current.token.symbol}…`));
        try {
            const url = `/api/invoices/${current.invoiceId}/quote?token=${encodeURIComponent(current.token.mint)}&payer=${encodeURIComponent(current.publicKey)}`;
            const res = await fetch(url);
            const body = await res.json();
            if (my !== seq) return;            // a newer selection superseded this request
            if (!res.ok) throw new Error(body.detail || 'Could not get a quote.');
            quote = body.quote;
            render();
            startCountdown();
        } catch (err) {
            if (my !== seq) return;
            quote = null;
            const retry = el('button', 'btn btn-sm btn-outline-secondary ms-2', 'Try again');
            retry.type = 'button';
            retry.addEventListener('click', load);
            const a = el('div', 'alert alert-danger d-flex align-items-center justify-content-between', err.message);
            a.append(retry);
            box.replaceChildren(a);
        }
    }

    function row(label, value, cls) {
        const r = el('div', `d-flex justify-content-between small ${cls || ''}`);
        r.append(el('span', 'text-muted', label), el('span', 'text-end', value));
        return r;
    }

    function render() {
        const q = quote;
        const card = el('div', `card ${q.eligible ? 'border-success' : 'border-danger'}`);
        const body = el('div', 'card-body');
        card.append(body);

        if (!q.eligible) {
            body.append(el('div', 'fw-semibold text-danger mb-1', `Can't pay with ${q.symbol}`), el('div', null, q.reason));
            if (q.liquidity?.deepestPool) body.append(el('div', 'small text-muted mt-2',
                `Deepest pool ${q.liquidity.deepestPool.name}: $${fmt(q.liquidity.deepestPool.reserveUsd, 0)} liquidity.`));
            body.append(el('div', 'small text-muted mt-2', 'Data by CoinGecko API'));
            box.replaceChildren(card);
            return;
        }

        body.append(el('div', 'text-muted small', 'You pay'));
        body.append(el('div', 'fs-4 fw-semibold mb-2', `${fmt(q.inAmount, q.decimals)} ${q.symbol}`));
        body.append(row('Merchant receives at least', `${fmt(q.minUsdc, 6)} USDC`));
        body.append(row('Invoice amount', `${fmt(q.requiredUsdc, 6)} USDC`));
        if (q.kind === 'swap') {
            body.append(row('Expected to receive', `${fmt(q.expectedUsdc, 6)} USDC`));
            body.append(row('Price impact', `${fmt(q.priceImpactPercent, 3)}%`));
            body.append(row('CoinGecko price', `$${fmt(q.coinGeckoPriceUsd, 8)} per ${q.symbol}`));
            body.append(row('Jupiter vs CoinGecko', `${q.priceDeviationPercent > 0 ? '' : '+'}${fmt(-q.priceDeviationPercent, 2)}%`));
        }
        const f = q.fees;
        if (f) {
            if (f.jupiterFeeBps) body.append(row('Jupiter fee (included above)', `${fmt(f.jupiterFeeBps / 100, 2)}%`));
            body.append(row('Network fee', f.networkFeeLamports ? `${sol(f.networkFeeLamports)} (${f.networkFeePaidBy})` : 'shown by your wallet'));
            if (f.rentLamports) body.append(row('Account rent', `${sol(f.rentLamports)} (${f.rentPaidBy || 'you'})`));
            body.append(row('Yotill fee', 'none'));
            body.append(el('div', 'small text-muted mt-2', f.note));
        }
        if (q.warning) body.append(el('div', 'alert alert-warning py-1 px-2 small mt-2 mb-0', q.warning));

        const expiry = el('div', 'small text-muted mt-2');
        expiry.dataset.role = 'expiry';
        body.append(expiry);

        const pay = el('button', 'btn btn-success w-100 mt-3', 'Pay');
        pay.type = 'button';
        pay.dataset.role = 'pay';
        pay.disabled = true;
        pay.title = 'Payment is being built in the next step.';
        body.append(pay, el('div', 'small text-muted mt-1', 'Paying is not switched on yet (step 4).'));
        body.append(el('div', 'small text-muted mt-2', 'Data by CoinGecko API · Route by Jupiter'));
        box.replaceChildren(card);

        root.dispatchEvent(new CustomEvent('yotill:quote-ready', { detail: { ...current, quote: q } }));
    }

    function startCountdown() {
        const tick = () => {
            const left = Math.max(0, Math.round((Date.parse(quote.expiresAt) - Date.now()) / 1000));
            const exp = box.querySelector('[data-role=expiry]');
            if (exp) exp.textContent = left > 0 ? `Quote valid for ${left}s` : 'Quote expired. Getting a fresh one…';
            if (left <= 0) {
                clearInterval(timer);
                const pay = box.querySelector('[data-role=pay]');
                if (pay) pay.disabled = true;
                if (!document.hidden) load();   // never use an expired quote
            }
        };
        tick();
        timer = setInterval(tick, 1000);
    }
})();
