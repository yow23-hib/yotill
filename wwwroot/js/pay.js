// Yotill customer checkout: Phantom connect/disconnect + wallet balances (token list).
// Plain JS, no framework. Token names come from external data: always rendered with textContent.
(() => {
    'use strict';
    const root = document.getElementById('pay-app');
    if (!root) return;

    const invoiceId = root.dataset.invoice;
    const el = (tag, cls, text) => { const e = document.createElement(tag); if (cls) e.className = cls; if (text != null) e.textContent = text; return e; };
    const fmt = (n, d) => Number(n).toLocaleString('en-US', { maximumFractionDigits: d });
    const short = pk => `${pk.slice(0, 4)}…${pk.slice(-4)}`;
    const svg = window.YotillIcons;

    // ---- static frame ----
    const connectRow = el('div', 'connect-row');
    const connectText = el('div');
    const connectLine = el('p', null, 'Connect to securely check your available tokens.');
    connectText.append(el('span', 'section-kicker', 'YOUR SOLANA WALLET'), connectLine);
    const connectedBtn = el('button', 'connected-button');
    connectedBtn.type = 'button';
    connectedBtn.hidden = true;
    connectedBtn.append(el('span', 'connected-dot'), document.createTextNode('Disconnect'));
    connectRow.append(connectText, connectedBtn);

    const message = el('p', 'form-error');
    message.setAttribute('role', 'alert');
    message.hidden = true;

    const prompt = el('div', 'wallet-connect-prompt');
    const promptIcon = el('span', 'wallet-prompt-icon');
    promptIcon.innerHTML = svg.wallet;   // static icon markup, no external data
    const promptTitle = el('h2', null, 'Connect Phantom wallet');
    const promptText = el('p', null, 'See your token balances and find a safe route for this payment.');
    const connect = el('button', 'primary-button', 'Connect Phantom');
    connect.type = 'button';
    prompt.append(promptIcon, promptTitle, promptText, connect);

    const tokensSection = el('div');
    tokensSection.hidden = true;
    const tokenHeading = el('div', 'token-heading');
    const headingText = el('div');
    const tokenHint = el('p', null, 'Select a token to check its liquidity.');
    headingText.append(el('span', 'section-kicker', 'PAY WITH WHAT YOU HOLD'), tokenHint);
    tokenHeading.append(headingText);
    const list = el('div', 'token-list');
    list.setAttribute('role', 'listbox');
    list.setAttribute('aria-label', 'Choose token to pay with');
    tokensSection.append(tokenHeading, list);

    root.append(connectRow, message, prompt, tokensSection);

    const state = { publicKey: null, tokens: [], selected: null };

    function showMessage(text) { message.textContent = text; message.hidden = false; }
    function clearMessage() { message.textContent = ''; message.hidden = true; }

    const provider = (() => {
        const p = window.phantom?.solana;
        return p?.isPhantom ? p : null;
    })();

    if (!provider) {
        const isMobile = /Android|iPhone|iPad|iPod/i.test(navigator.userAgent);
        connect.remove();
        const a = el('a', 'primary-button link-button');
        if (isMobile) {
            a.textContent = 'Open in Phantom';
            a.href = `https://phantom.app/ul/browse/${encodeURIComponent(location.href)}?ref=${encodeURIComponent(location.origin)}`;
            promptText.textContent = 'Opens this page inside the Phantom app so you can pay.';
        } else {
            a.textContent = 'Install Phantom';
            a.href = 'https://phantom.com/download';
            a.target = '_blank'; a.rel = 'noopener';
            promptText.textContent = 'Phantom wallet was not found in this browser. Install it, then reload this page.';
        }
        prompt.append(a);
        return;
    }

    connect.addEventListener('click', async () => {
        clearMessage();
        connect.disabled = true;
        try {
            const res = await provider.connect();
            await onConnected(res.publicKey.toString());
        } catch (err) {
            if (err?.code === 4001) showMessage('You cancelled the connection. Tap Connect Phantom to try again.');
            else showMessage('Could not connect to Phantom. Unlock your wallet and try again.');
        } finally {
            connect.disabled = false;
        }
    });

    connectedBtn.addEventListener('click', async () => { try { await provider.disconnect(); } catch { } reset(); });

    provider.on?.('disconnect', () => reset('Wallet disconnected.'));
    provider.on?.('accountChanged', pk => {
        if (pk) onConnected(pk.toString());
        else reset('Wallet disconnected.');   // Phantom sends null when switching to an account not yet connected
    });

    // Reconnect silently if this site is already trusted by the wallet.
    provider.connect({ onlyIfTrusted: true }).then(r => onConnected(r.publicKey.toString())).catch(() => { });

    function reset(text) {
        state.publicKey = null; state.tokens = []; state.selected = null;
        connectLine.textContent = 'Connect to securely check your available tokens.';
        connectedBtn.hidden = true;
        prompt.hidden = false;
        tokensSection.hidden = true;
        list.replaceChildren();
        if (text) showMessage(text); else clearMessage();
        emitSelection();
    }

    async function onConnected(pk) {
        clearMessage();
        state.publicKey = pk;
        state.selected = null;
        emitSelection();
        connectLine.replaceChildren(document.createTextNode('Connected as '), Object.assign(el('span', 'mono', short(pk)), { title: pk }));
        connectedBtn.hidden = false;
        prompt.hidden = true;
        await loadBalances();
    }

    async function loadBalances() {
        const pk = state.publicKey;
        tokensSection.hidden = false;
        tokenHint.textContent = 'Reading your wallet…';
        list.replaceChildren();
        try {
            const res = await fetch(`/api/wallet/${encodeURIComponent(pk)}/balances`);
            const body = await res.json();
            if (pk !== state.publicKey) return; // account changed meanwhile
            if (!res.ok) throw new Error(body.detail || 'Could not read your wallet.');
            state.tokens = body.tokens;
            renderTokens();
        } catch (err) {
            tokenHint.textContent = '';
            showMessage(err.message || 'Could not read your wallet.');
            const retry = el('button', 'outline-button', 'Try again');
            retry.type = 'button';
            retry.addEventListener('click', () => { clearMessage(); loadBalances(); });
            list.replaceChildren(retry);
        }
    }

    function tokenBadge(t) {
        const known = ['SOL', 'JUP', 'BONK'].includes(t.symbol?.toUpperCase());
        const badge = el('span', `token-symbol ${known ? 'token-' + t.symbol.toLowerCase() : 'token-generic'}`);
        if (t.imageUrl) {
            const img = el('img');
            img.src = t.imageUrl; img.alt = ''; img.loading = 'lazy'; img.width = 30; img.height = 30;
            img.addEventListener('error', () => { img.remove(); badge.textContent = (t.symbol || '?').slice(0, 1).toUpperCase(); });
            badge.append(img);
        } else {
            badge.textContent = (t.symbol || '?').slice(0, 1).toUpperCase();
        }
        return badge;
    }

    function renderTokens() {
        list.replaceChildren();
        if (state.tokens.length === 0) {
            tokenHint.textContent = 'This wallet has no SOL or tokens. Add funds, then reload.';
            return;
        }
        tokenHint.textContent = 'Select a token to check its liquidity.';
        for (const t of state.tokens) {
            const priced = t.priceUsd != null;
            const opt = el('button', 'token-option');
            opt.type = 'button';
            opt.setAttribute('role', 'option');
            opt.setAttribute('aria-selected', 'false');
            opt.dataset.mint = t.mint;
            opt.disabled = !priced;

            const name = el('span', 'token-name');
            name.append(el('b', null, t.symbol), el('small', null, t.name));
            const bal = el('span', 'token-balance');
            const amount = el('b', null, `${fmt(t.uiAmount, 6)} `);
            amount.append(el('small', null, t.symbol));
            bal.append(amount, el('small', null, t.valueUsd != null ? `$${fmt(t.valueUsd, 2)}` : 'Available'));
            const status = el('span', `token-status ${priced ? '' : 'status-bad'}`);
            status.append(el('i'), document.createTextNode(priced ? ' ' : ' No price'));
            const chev = el('span', 'token-chevron');
            chev.innerHTML = svg.chevron;

            opt.append(tokenBadge(t), name, bal, status, chev);
            if (priced) opt.addEventListener('click', () => select(t, opt));
            else opt.title = 'No CoinGecko price for this token, so it can\'t be used.';
            list.append(opt);
        }
    }

    function select(t, opt) {
        if (state.selected?.mint === t.mint) return;
        state.selected = t;
        for (const o of list.children) {
            const on = o === opt;
            o.classList.toggle('token-selected', on);
            o.setAttribute('aria-selected', on ? 'true' : 'false');
            o.querySelector('.token-active-indicator')?.remove();
        }
        opt.append(el('span', 'token-active-indicator'));
        emitSelection();
    }

    // The quote script reports the liquidity verdict; show it on the selected token.
    root.addEventListener('yotill:quote-result', e => {
        const { mint, eligible } = e.detail;
        const opt = [...list.children].find(o => o.dataset.mint === mint);
        const status = opt?.querySelector('.token-status');
        if (!status) return;
        status.className = `token-status ${eligible ? 'status-good' : 'status-bad'}`;
        status.replaceChildren(el('i'), document.createTextNode(eligible ? ' Liquid' : ' Blocked'));
    });

    // The quote script (pay-quote.js) listens for this.
    function emitSelection() {
        root.dispatchEvent(new CustomEvent('yotill:token-selected', {
            detail: { invoiceId, publicKey: state.publicKey, token: state.selected },
        }));
    }
})();
