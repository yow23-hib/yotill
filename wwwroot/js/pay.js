// Yotill customer checkout: Phantom connect/disconnect + wallet balances.
// Plain JS, no framework. Token names come from external data: always rendered with textContent.
(() => {
    'use strict';
    const root = document.getElementById('pay-app');
    if (!root) return;

    const invoiceId = root.dataset.invoice;
    const el = (tag, cls, text) => { const e = document.createElement(tag); if (cls) e.className = cls; if (text != null) e.textContent = text; return e; };
    const fmt = (n, d) => Number(n).toLocaleString('en-NG', { maximumFractionDigits: d });
    const short = pk => `${pk.slice(0, 4)}…${pk.slice(-4)}`;

    const ui = {
        status: el('div', 'small text-muted mb-2'),
        message: el('div', 'alert d-none', ''),
        connect: el('button', 'btn btn-primary w-100', 'Connect Phantom'),
        account: el('div', 'd-none d-flex justify-content-between align-items-center mb-2'),
        tokens: el('div', 'list-group mb-2'),
    };
    ui.connect.type = 'button';
    ui.message.setAttribute('role', 'alert');
    root.append(ui.message, ui.connect, ui.account, ui.status, ui.tokens);

    const state = { publicKey: null, tokens: [], selected: null };

    function showMessage(text, kind = 'warning') {
        ui.message.className = `alert alert-${kind}`;
        ui.message.textContent = text;
    }
    function clearMessage() { ui.message.className = 'alert d-none'; ui.message.textContent = ''; }

    const provider = (() => {
        const p = window.phantom?.solana;
        return p?.isPhantom ? p : null;
    })();

    if (!provider) {
        const isMobile = /Android|iPhone|iPad|iPod/i.test(navigator.userAgent);
        ui.connect.hidden = true;
        if (isMobile) {
            const url = encodeURIComponent(location.href);
            const ref = encodeURIComponent(location.origin);
            const a = el('a', 'btn btn-primary w-100', 'Open in Phantom');
            a.href = `https://phantom.app/ul/browse/${url}?ref=${ref}`;
            root.append(a);
            ui.status.textContent = 'Opens this page inside the Phantom app so you can pay.';
        } else {
            const a = el('a', 'btn btn-outline-primary w-100', 'Install Phantom');
            a.href = 'https://phantom.com/download';
            a.target = '_blank'; a.rel = 'noopener';
            root.append(a);
            ui.status.textContent = 'Phantom wallet was not found in this browser. Install it, then reload this page.';
        }
        return;
    }

    ui.connect.addEventListener('click', async () => {
        clearMessage();
        ui.connect.disabled = true;
        try {
            const res = await provider.connect();
            await onConnected(res.publicKey.toString());
        } catch (err) {
            if (err?.code === 4001) showMessage('You cancelled the connection. Tap Connect Phantom to try again.');
            else showMessage('Could not connect to Phantom. Unlock your wallet and try again.', 'danger');
        } finally {
            ui.connect.disabled = false;
        }
    });

    provider.on?.('disconnect', () => reset('Wallet disconnected.'));
    provider.on?.('accountChanged', pk => {
        if (pk) onConnected(pk.toString());
        else reset('Wallet disconnected.');   // Phantom sends null when switching to an account not yet connected
    });

    // Reconnect silently if this site is already trusted by the wallet.
    provider.connect({ onlyIfTrusted: true }).then(r => onConnected(r.publicKey.toString())).catch(() => { });

    function reset(text) {
        state.publicKey = null; state.tokens = []; state.selected = null;
        ui.account.classList.add('d-none');
        ui.account.replaceChildren();
        ui.tokens.replaceChildren();
        ui.status.textContent = '';
        ui.connect.classList.remove('d-none');
        if (text) showMessage(text, 'secondary');
        emitSelection();
    }

    async function onConnected(pk) {
        clearMessage();
        state.publicKey = pk;
        ui.connect.classList.add('d-none');
        const label = el('span', 'small', `Connected: ${short(pk)}`);
        label.title = pk;
        const btn = el('button', 'btn btn-sm btn-outline-secondary', 'Disconnect');
        btn.type = 'button';
        btn.addEventListener('click', async () => { try { await provider.disconnect(); } catch { } reset(); });
        ui.account.replaceChildren(label, btn);
        ui.account.classList.remove('d-none');
        await loadBalances();
    }

    async function loadBalances() {
        const pk = state.publicKey;
        ui.status.textContent = 'Reading your wallet…';
        ui.tokens.replaceChildren();
        try {
            const res = await fetch(`/api/wallet/${encodeURIComponent(pk)}/balances`);
            const body = await res.json();
            if (pk !== state.publicKey) return; // account changed meanwhile
            if (!res.ok) throw new Error(body.detail || 'Could not read your wallet.');
            state.tokens = body.tokens;
            renderTokens();
        } catch (err) {
            ui.status.textContent = '';
            showMessage(err.message || 'Could not read your wallet.', 'danger');
            const retry = el('button', 'btn btn-sm btn-outline-secondary', 'Try again');
            retry.type = 'button';
            retry.addEventListener('click', loadBalances);
            ui.tokens.replaceChildren(retry);
        }
    }

    function renderTokens() {
        ui.tokens.replaceChildren();
        if (state.tokens.length === 0) {
            ui.status.textContent = 'This wallet has no SOL or tokens. Add funds, then reload.';
            return;
        }
        ui.status.textContent = 'Pick the token you want to pay with:';
        for (const t of state.tokens) {
            const priced = t.priceUsd != null;
            const item = el('label', `list-group-item d-flex align-items-center gap-2 ${priced ? '' : 'text-muted'}`);
            const radio = el('input', 'form-check-input m-0');
            radio.type = 'radio'; radio.name = 'pay-token'; radio.value = t.mint; radio.disabled = !priced;
            radio.addEventListener('change', () => { state.selected = t; emitSelection(); });
            const img = el('img', 'rounded-circle');
            img.width = 24; img.height = 24; img.alt = ''; img.loading = 'lazy';
            if (t.imageUrl) img.src = t.imageUrl; else img.style.visibility = 'hidden';
            const name = el('div', 'flex-grow-1');
            name.append(el('div', 'fw-semibold', t.symbol), el('div', 'small text-muted', priced ? t.name : `${t.name} · no CoinGecko price, can't be used`));
            const amt = el('div', 'text-end');
            amt.append(el('div', null, fmt(t.uiAmount, 6)), el('div', 'small text-muted', t.valueUsd != null ? `$${fmt(t.valueUsd, 2)}` : ''));
            item.append(radio, img, name, amt);
            ui.tokens.append(item);
        }
    }

    // Step 3 (quote) listens for this.
    function emitSelection() {
        root.dispatchEvent(new CustomEvent('yotill:token-selected', {
            detail: { invoiceId, publicKey: state.publicKey, token: state.selected },
        }));
    }
})();
