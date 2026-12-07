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

        const pay = el('button', 'btn btn-success w-100 mt-3', `Pay ${fmt(q.inAmount, q.decimals)} ${q.symbol}`);
        pay.type = 'button';
        pay.dataset.role = 'pay';
        pay.addEventListener('click', () => payNow(pay));
        const status = el('div', 'small mt-2');
        status.dataset.role = 'pay-status';
        body.append(pay, status);
        body.append(el('div', 'small text-muted mt-2', 'You approve the exact transaction in Phantom. Yotill never signs for you. Data by CoinGecko API · Route by Jupiter'));
        box.replaceChildren(card);

        root.dispatchEvent(new CustomEvent('yotill:quote-ready', { detail: { ...current, quote: q } }));
    }

    // ---- Step 4: prepare -> sign in Phantom -> submit ----
    let paying = false;

    async function payNow(button) {
        if (paying || !quote?.eligible) return;
        const provider = window.phantom?.solana;
        const status = box.querySelector('[data-role=pay-status]');
        const say = (text, cls = 'text-muted') => { status.className = `small mt-2 ${cls}`; status.textContent = text; };
        if (!provider?.isPhantom || !window.YotillSolana) { say('Phantom is not available on this page.', 'text-danger'); return; }

        paying = true;
        clearInterval(timer);                // a quote in flight must not refresh underneath the user
        button.disabled = true;
        const shown = quote;
        try {
            say('Preparing your transaction…');
            const prep = await postJson(`/api/invoices/${current.invoiceId}/prepare`, { token: current.token.mint, payer: current.publicKey });

            // The final quote may move slightly. If the customer would pay noticeably more, show it again instead of signing.
            if (Number(prep.quote.inAmount) > Number(shown.inAmount) * 1.01) {
                quote = prep.quote; render(); startCountdown();
                box.querySelector('[data-role=pay-status]').textContent = 'The price moved. Check the new amount and tap Pay again.';
                return;
            }

            say('Approve the payment in Phantom…');
            const tx = window.YotillSolana.fromBase64(prep.transaction);
            let signed;
            try {
                signed = await provider.signTransaction(tx);
            } catch (err) {
                if (err?.code === 4001) { say('You cancelled in Phantom. Nothing was sent.', 'text-warning'); return; }
                throw new Error('Phantom could not sign the transaction.');
            }

            say('Sending…');
            const result = await postJson(`/api/invoices/${current.invoiceId}/submit`, {
                attemptId: prep.attemptId,
                signedTransaction: window.YotillSolana.toBase64(signed),
            });
            showSubmitted(result);
        } catch (err) {
            say(err.message || 'Something went wrong. Nothing was sent.', 'text-danger');
        } finally {
            paying = false;
            if (button.isConnected && !box.querySelector('[data-role=submitted]')) {
                button.disabled = false;
                if (quote && Date.now() >= Date.parse(quote.expiresAt)) load();
                else if (quote) startCountdown();
            }
        }
    }

    function showSubmitted(r) {
        clearInterval(timer);
        const card = el('div', `alert ${r.status === 'failed' ? 'alert-danger' : 'alert-info'}`);
        card.dataset.role = 'submitted';
        card.append(el('div', 'fw-semibold', r.message));
        if (r.signature) {
            const a = el('a', 'small d-block mt-1', 'View transaction on Solscan');
            a.href = `https://solscan.io/tx/${encodeURIComponent(r.signature)}`;
            a.target = '_blank'; a.rel = 'noopener';
            card.append(a);
        }
        box.replaceChildren(card);
        root.dispatchEvent(new CustomEvent('yotill:submitted', { detail: { invoiceId: current.invoiceId, result: r } }));
        const addRetry = target => {
            const again = el('button', 'btn btn-outline-secondary btn-sm mt-2', 'Try again');
            again.type = 'button';
            again.addEventListener('click', load);
            target.append(again);
        };
        if (r.status === 'failed') addRetry(card);
        else if (window.YotillPollStatus) window.YotillPollStatus(current.invoiceId, card, addRetry);
    }

    async function postJson(url, data) {
        const res = await fetch(url, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(data) });
        let body = {};
        try { body = await res.json(); } catch { }
        if (!res.ok) throw new Error(body.detail || body.title || 'Request failed.');
        return body;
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
