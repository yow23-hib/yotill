// Yotill "Create an invoice": live preview, amount presets, wallet-format tick, busy state on submit.
(() => {
    'use strict';
    const form = document.getElementById('create-form');
    if (!form) return;

    const input = name => form.querySelector(`[data-preview="${name}"]`);
    const merchant = input('merchant'), description = input('description'), amount = input('amount');
    const pv = id => document.getElementById(id);
    const wallet = form.querySelector('input[name="Wallet"]');
    const tick = form.querySelector('.wallet-valid');
    const presets = [...form.querySelectorAll('.preset')];

    const parse = v => Number(String(v).replace(/[,₦\s]/g, ''));
    const money = n => n.toLocaleString('en-US', { minimumFractionDigits: 2, maximumFractionDigits: 2 });

    function update() {
        pv('pv-merchant').textContent = merchant.value.trim() || 'Gisuals Brand Studio';
        pv('pv-description').textContent = description.value.trim() || 'Brand Identity & Social Kit';
        const n = parse(amount.value);
        pv('pv-amount').textContent = Number.isFinite(n) && n > 0 ? money(n) : '0.00';
        presets.forEach(p => p.classList.toggle('active', Number(p.dataset.amount) === n));
    }

    presets.forEach(p => p.addEventListener('click', () => { amount.value = p.dataset.amount; update(); }));
    [merchant, description, amount].forEach(i => i.addEventListener('input', update));

    // Base58, 32-44 chars: a format hint only; the server does the real check.
    const base58 = /^[1-9A-HJ-NP-Za-km-z]{32,44}$/;
    const checkWallet = () => { tick.hidden = !base58.test(wallet.value.trim()); };
    wallet.addEventListener('input', checkWallet);

    form.addEventListener('submit', () => {
        const btn = form.querySelector('button[type=submit]');
        btn.disabled = true;
        btn.querySelector('[data-label]').textContent = 'Creating invoice…';
    });

    // Coming back with the browser's Back button must not leave the button stuck on "Creating invoice…".
    window.addEventListener('pageshow', () => {
        const btn = form.querySelector('button[type=submit]');
        btn.disabled = false;
        btn.querySelector('[data-label]').textContent = 'Generate payment link';
    });

    update();
    checkWallet();
})();
