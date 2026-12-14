// Yotill checkout, step 3+4: liquidity gate + quote for the selected token, then prepare -> sign in Phantom -> submit.
// Listens for 'yotill:token-selected' from pay.js. Quotes expire; an expired quote is never used, a fresh one is fetched.
(() => {
    'use strict';
    const root = document.getElementById('pay-app');
    const box = document.getElementById('pay-quote');
    if (!root || !box) return;

    const el = (tag, cls, text) => { const e = document.createElement(tag); if (cls) e.className = cls; if (text != null) e.textContent = text; return e; };
    const fmt = (n, d) => Number(n).toLocaleString('en-US', { maximumFractionDigits: d });
    const usd = n => n >= 1e6 ? `$${(n / 1e6).toFixed(2)}M` : n >= 1e3 ? `$${(n / 1e3).toFixed(1)}K` : `$${fmt(n, 2)}`;
    const sol = lamports => `${fmt(lamports / 1e9, 6)} SOL`;
    const icons = window.YotillIcons;
    const stage = s => window.YotillStage?.(s);
    const ngnTotal = root.dataset.ngn;   // e.g. "₦50,000.00", server formatted

    let current = null;      // { invoiceId, publicKey, token }
    let quote = null;
    let timer = null;
    let seq = 0;

    root.addEventListener('yotill:token-selected', e => {
        current = e.detail.token && e.detail.publicKey ? e.detail : null;
        quote = null;
        clearInterval(timer);
        if (!current) { box.replaceChildren(); stage('default'); return; }
        load();
    });

    // Fetch a fresh quote when the tab becomes visible again and the old one has expired.
    document.addEventListener('visibilitychange', () => {
        if (!document.hidden && current && quote && Date.now() >= Date.parse(quote.expiresAt)) load();
    });

    function gate(kind, title, sub, extra) {
        const panel = el('section', `gate-panel gate-${kind}`);
        const head = el('div', 'gate-header');
        const icon = el('div', 'gate-state-icon');
        icon.innerHTML = kind === 'passed' ? icons.check : kind === 'checking' ? icons.clock : icons.x;   // static icons
        const text = el('div');
        text.append(el('b', null, title), el('small', null, sub));
        head.append(icon, text);
        if (extra) head.append(extra);
        panel.append(head);
        return panel;
    }

    function metrics(pairs) {
        const row = el('div', 'metrics-row');
        for (const [label, value] of pairs) {
            const d = el('div');
            d.append(el('span', null, label), el('b', null, value));
            row.append(d);
        }
        return row;
    }

    function credit(text) {
        const c = el('div', 'data-credit', 'Data by ');
        c.append(el('b', null, 'CoinGecko API'));
        if (text) c.append(document.createTextNode(text));
        return c;
    }

    async function load() {
        const my = ++seq;
        clearInterval(timer);
        stage('default');
        const checking = gate('checking', 'Checking liquidity…', `Confirming market depth for ${current.token.symbol} before creating a quote.`);
        checking.append(el('div', 'gate-message gate-check-message', 'Checking live liquidity and price impact…'), credit());
        box.replaceChildren(checking);
        try {
            const url = `/api/invoices/${current.invoiceId}/quote?token=${encodeURIComponent(current.token.mint)}&payer=${encodeURIComponent(current.publicKey)}`;
            const res = await fetch(url);
            const body = await res.json();
            if (my !== seq) return;            // a newer selection superseded this request
            if (!res.ok) throw new Error(body.detail || 'Could not get a quote.');
            quote = body.quote;
            render();
            if (quote.eligible) startCountdown();
        } catch (err) {
            if (my !== seq) return;
            quote = null;
            stage('rejected');
            const panel = gate('rejected', 'Couldn\'t get a quote', err.message);
            const retry = el('button', 'outline-button', 'Try again');
            retry.type = 'button';
            retry.addEventListener('click', load);
            const msg = el('div', 'gate-message');
            msg.append(retry);
            panel.append(msg);
            box.replaceChildren(panel);
        }
    }

    function liquidityMetrics(q) {
        const l = q.liquidity;
        if (q.kind === 'direct_usdc') return metrics([['PRICE', '$1.00'], ['ROUTE', 'Direct'], ['SWAP', 'None'], ['PRICE IMPACT', '0.00%']]);
        const impact = q.priceImpactPercent ?? l?.estimatedPriceImpactPercent;
        return metrics([
            ['PRICE', q.coinGeckoPriceUsd != null ? `$${fmt(q.coinGeckoPriceUsd, q.coinGeckoPriceUsd < 0.01 ? 8 : 4)}` : '—'],
            ['POOL LIQUIDITY', l?.deepestPool ? usd(l.deepestPool.effectiveReserveUsd) : '—'],
            ['24H VOLUME', l ? usd(l.totalVolume24hUsd) : '—'],
            ['PRICE IMPACT', impact != null ? `${fmt(impact, 2)}%` : '—'],
        ]);
    }

    function render() {
        const q = quote;
        root.dispatchEvent(new CustomEvent('yotill:quote-result', { detail: { mint: q.inputMint, eligible: q.eligible } }));

        if (!q.eligible) {
            stage('rejected');
            const panel = gate('rejected', 'Token rejected', 'This token doesn\'t meet Yotill\'s safety threshold for this invoice.');
            panel.append(liquidityMetrics(q));
            const msg = el('div', 'gate-message', q.reason || 'Pick another token.');
            const deep = q.liquidity?.deepestPool?.pool;
            if (deep) msg.append(el('small', 'gate-sub', `Deepest pool ${deep.name}: ${usd(deep.reserveUsd)} reported liquidity.`));
            panel.append(msg, credit());
            box.replaceChildren(panel);
            return;
        }

        stage('verified');
        const timerEl = el('div', 'quote-timer');
        const timerText = el('span');
        timerText.dataset.role = 'expiry';
        timerEl.innerHTML = icons.clockSmall;   // static icon
        timerEl.append(timerText);

        const panel = gate('passed', 'Eligible · Liquidity verified',
            q.kind === 'swap' ? `${q.symbol} can be routed safely to USDC for this invoice.` : 'Paying in USDC: no swap needed.', timerEl);
        panel.append(liquidityMetrics(q));

        const qrow = el('div', 'quote-row');
        const left = el('div');
        const pay = el('b', 'mono', `${fmt(q.inAmount, q.decimals)} `);
        pay.append(el('small', null, q.symbol));
        left.append(el('span', null, 'YOU\'LL PAY'), pay);
        const right = el('div', 'quote-right');
        right.append(el('span', null, 'MERCHANT RECEIVES'), el('b', null, `≥ ${fmt(q.minUsdc, 6)} USDC`));
        qrow.append(left, right);
        panel.append(qrow);

        // Full breakdown, folded away like the design's compact quote.
        const details = el('details', 'quote-details');
        details.append(el('summary', null, 'Fees and route details'));
        const row = (label, value) => { const r = el('div', 'detail-row'); r.append(el('span', null, label), el('b', null, value)); details.append(r); };
        row('Invoice amount', `${fmt(q.requiredUsdc, 6)} USDC`);
        if (q.kind === 'swap') {
            row('Expected to receive', `${fmt(q.expectedUsdc, 6)} USDC`);
            row('Jupiter vs CoinGecko', `${q.priceDeviationPercent > 0 ? '' : '+'}${fmt(-q.priceDeviationPercent, 2)}%`);
            if (q.router) row('Route', q.router);
        }
        const f = q.fees;
        if (f) {
            if (f.jupiterFeeBps) row('Jupiter fee (included above)', `${fmt(f.jupiterFeeBps / 100, 2)}%`);
            row('Network fee', f.networkFeeLamports ? `${sol(f.networkFeeLamports)} (${f.networkFeePaidBy})` : 'shown by your wallet');
            if (f.rentLamports) row('Account rent', `${sol(f.rentLamports)} (${f.rentPaidBy || 'you'})`);
            row('Yotill fee', 'none');
            details.append(el('p', 'detail-note', f.note));
        }
        panel.append(details);
        if (q.warning) panel.append(el('div', 'app-notice notice-warn small', q.warning));
        panel.append(credit(' · Route by Jupiter'));

        const status = el('p', 'form-error');
        status.dataset.role = 'pay-status';
        status.hidden = true;

        const payBtn = el('button', 'primary-button pay-button', `Pay ${ngnTotal} with ${q.symbol} `);
        payBtn.type = 'button';
        payBtn.dataset.role = 'pay';
        payBtn.insertAdjacentHTML('beforeend', icons.arrow);   // static icon
        payBtn.addEventListener('click', () => payNow(payBtn));

        box.replaceChildren(panel, status, payBtn);
        root.dispatchEvent(new CustomEvent('yotill:quote-ready', { detail: { ...current, quote: q } }));
    }

    // ---- prepare -> sign in Phantom -> submit ----
    let paying = false;

    function progress(step, kind) {
        const steps = ['Approve the payment in Phantom', kind === 'swap' ? 'Routing swap to USDC via Jupiter' : 'Sending USDC on Solana', 'Verifying USDC arrival on Solana'];
        const wrap = el('div', 'settlement-progress');
        wrap.setAttribute('aria-live', 'polite');
        const title = el('div', 'progress-title');
        title.append(el('span', 'loader-dot'), document.createTextNode(step >= 3 ? ' Verifying payment' : ' Processing payment'));
        wrap.append(title);
        steps.forEach((label, i) => {
            const s = el('div', `progress-step ${step >= i + 1 ? 'progress-active' : ''}`);
            const n = el('span');
            if (step > i + 1) n.innerHTML = icons.checkSmall; else n.textContent = String(i + 1);   // static icon
            s.append(n, document.createTextNode(label));
            wrap.append(s);
        });
        return wrap;
    }

    async function payNow(button) {
        if (paying || !quote?.eligible) return;
        const provider = window.phantom?.solana;
        const status = box.querySelector('[data-role=pay-status]');
        const fail = text => { status.textContent = text; status.hidden = false; };
        if (!provider?.isPhantom || !window.YotillSolana) { fail('Phantom is not available on this page.'); return; }

        paying = true;
        clearInterval(timer);                // a quote in flight must not refresh underneath the user
        button.disabled = true;
        status.hidden = true;
        const shown = quote;
        const steps = el('div');
        button.after(steps);
        const show = n => steps.replaceChildren(progress(n, shown.kind));
        try {
            stage('swapping');
            show(1);
            const prep = await postJson(`/api/invoices/${current.invoiceId}/prepare`, { token: current.token.mint, payer: current.publicKey });

            // The final quote may move slightly. If the customer would pay noticeably more, show it again instead of signing.
            if (Number(prep.quote.inAmount) > Number(shown.inAmount) * 1.01) {
                quote = prep.quote; render(); startCountdown();
                const s = box.querySelector('[data-role=pay-status]');
                s.textContent = 'The price moved. Check the new amount and tap Pay again.';
                s.hidden = false;
                return;
            }

            const tx = window.YotillSolana.fromBase64(prep.transaction);

            // Preferred: Phantom signs AND sends (it may add its own priority-fee/safety instructions, which is fine:
            // the server verifies the landed transaction on-chain). Only when the customer pays the network fee;
            // gasless routes need Jupiter's co-signature, so they keep the sign-then-relay path below.
            const feePayer = tx.message?.staticAccountKeys?.[0]?.toBase58?.();
            if (feePayer === current.publicKey && typeof provider.signAndSendTransaction === 'function') {
                let sent;
                try {
                    sent = await provider.signAndSendTransaction(tx);
                } catch (err) {
                    if (err?.code === 4001) { fail('You cancelled in Phantom. Nothing was sent.'); steps.remove(); stage('verified'); return; }
                    throw new Error('Phantom could not send the transaction. Nothing was paid.');
                }
                show(2);
                const signature = typeof sent === 'string' ? sent : sent?.signature;
                let result;
                for (let i = 0; i < 4 && !result; i++) {
                    try { result = await postJson(`/api/invoices/${current.invoiceId}/sent`, { attemptId: prep.attemptId, signature }); }
                    catch (err) { if (i === 3) { showSentButUnrecorded(signature); return; } await new Promise(r => setTimeout(r, 1500)); }
                }
                showSubmitted(result, show);
                return;
            }

            let signed;
            try {
                signed = await provider.signTransaction(tx);
            } catch (err) {
                if (err?.code === 4001) { fail('You cancelled in Phantom. Nothing was sent.'); steps.remove(); stage('verified'); return; }
                throw new Error('Phantom could not sign the transaction.');
            }

            show(2);
            const result = await postJson(`/api/invoices/${current.invoiceId}/submit`, {
                attemptId: prep.attemptId,
                signedTransaction: window.YotillSolana.toBase64(signed),
            });
            showSubmitted(result, show);
        } catch (err) {
            steps.remove();
            stage('rejected');
            fail(err.message || 'Something went wrong. Nothing was sent.');
        } finally {
            paying = false;
            if (button.isConnected && !box.querySelector('[data-role=submitted]')) {
                button.disabled = false;
                if (quote && Date.now() >= Date.parse(quote.expiresAt)) load();
                else if (quote) startCountdown();
            }
        }
    }

    function showSubmitted(r, show) {
        clearInterval(timer);
        root.dispatchEvent(new CustomEvent('yotill:submitted', { detail: { invoiceId: current.invoiceId, result: r } }));
        const wrap = el('div');
        wrap.dataset.role = 'submitted';
        const line = el('p', 'progress-note', r.message);
        if (r.status === 'failed') {
            stage('rejected');
            const err = el('p', 'form-error', r.message);
            const again = el('button', 'outline-button', 'Try again');
            again.type = 'button';
            again.addEventListener('click', load);
            wrap.append(err, again);
            box.replaceChildren(wrap);
            return;
        }
        const kind = quote?.kind;
        wrap.append(progress(3, kind), line);
        box.replaceChildren(wrap);
        window.YotillPollStatus?.(current.invoiceId, {
            onUpdate: text => { line.textContent = text; },
            onFailed: detail => {
                stage('rejected');
                const err = el('p', 'form-error', `The payment did not go through. Nothing was paid. ${detail || ''}`);
                const again = el('button', 'outline-button', 'Try again');
                again.type = 'button';
                again.addEventListener('click', load);
                wrap.replaceChildren(err, again);
            },
        });
    }

    // Phantom already broadcast the payment but our server couldn't be told. Never offer "Pay" again here.
    function showSentButUnrecorded(signature) {
        clearInterval(timer);
        const wrap = el('div');
        wrap.dataset.role = 'submitted';
        const msg = el('p', 'app-notice notice-warn', "Your payment was sent from Phantom, but we couldn't reach Yotill to record it. Don't pay again. Refresh this page in a minute, or send the merchant this transaction link: ");
        if (signature) {
            const a = el('a', 'receipt-link', 'View on Solscan');
            a.href = `https://solscan.io/tx/${encodeURIComponent(signature)}`;
            a.target = '_blank'; a.rel = 'noopener';
            msg.append(a);
        }
        wrap.append(msg);
        box.replaceChildren(wrap);
    }

    async function postJson(url, data) {
        const res = await fetch(url, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(data) });
        let body = {};
        try { body = await res.json(); } catch { }
        if (!res.ok) throw new Error(body.detail || body.title || 'Request failed.');
        return body;
    }

    function startCountdown() {
        clearInterval(timer);
        const tick = () => {
            const left = Math.max(0, Math.round((Date.parse(quote.expiresAt) - Date.now()) / 1000));
            const exp = box.querySelector('[data-role=expiry]');
            if (exp) exp.textContent = left > 0 ? `${left}s` : 'refreshing';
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
