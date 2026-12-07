// Only what the checkout needs: turn the server's base64 transaction into an object Phantom can sign, and back.
import { Buffer } from 'buffer';
import { VersionedTransaction } from '@solana/web3.js';

globalThis.Buffer ??= Buffer;

window.YotillSolana = {
    fromBase64(b64) {
        return VersionedTransaction.deserialize(Buffer.from(b64, 'base64'));
    },
    toBase64(tx) {
        return Buffer.from(tx.serialize()).toString('base64');
    },
};
