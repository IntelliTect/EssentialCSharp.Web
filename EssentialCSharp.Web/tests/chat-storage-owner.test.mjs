// Shared-browser isolation of AI chat history kept in browser storage (PR #1738).
// Runs with Node's built-in test runner, no npm install:  npm run test:js  (or node --test tests/)
// Imports the real chat-module.js; its bare imports (vue, marked, dompurify) are replaced by tiny stubs
// through a module resolve hook, and window/localStorage/sessionStorage are in-memory fakes.
import { test, beforeEach } from 'node:test';
import assert from 'node:assert/strict';
import { register } from 'node:module';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const stubs = {
    vue: `export const ref = (v) => ({ value: v });
          export const watch = () => {};
          export const nextTick = (fn) => Promise.resolve().then(fn);
          export const onMounted = () => {};
          export const onUnmounted = () => {};`,
    marked: `export const marked = { parse: (s) => s, use() {} };`,
    dompurify: `export default { sanitize: (s) => s };`,
};
register('data:text/javascript,' + encodeURIComponent(`
    const stubs = ${JSON.stringify(stubs)};
    export async function resolve(specifier, context, next) {
        if (Object.hasOwn(stubs, specifier)) {
            return { url: 'data:text/javascript,' + encodeURIComponent(stubs[specifier]), shortCircuit: true };
        }
        return next(specifier, context);
    }`));

class MemoryStorage {
    #map = new Map();
    getItem(k) { return this.#map.has(k) ? this.#map.get(k) : null; }
    setItem(k, v) { this.#map.set(k, String(v)); }
    removeItem(k) { this.#map.delete(k); }
    clear() { this.#map.clear(); }
}

const local = new MemoryStorage();
const session = new MemoryStorage();
const win = {};
for (const [name, value] of Object.entries({ window: win, localStorage: local, sessionStorage: session })) {
    Object.defineProperty(globalThis, name, { value, configurable: true, writable: true });
}

const here = path.dirname(fileURLToPath(import.meta.url));
const modulePath = process.env.CHAT_MODULE_PATH
    ?? path.resolve(here, '../wwwroot/js/chat-module.js');
const { readOwnedChatState, useChatWidget } = await import(pathToFileURL(modulePath).href);

const HISTORY = 'aiChatHistory';
const RESPONSE = 'aiChatLastResponseId';
const OWNER_A = 'A'.repeat(32);
const OWNER_B = 'B'.repeat(32);
const NOW = 1_700_000_000_000;
const messagesA = [{ role: 'user', content: 'secret question from A' }];

function storeFor(owner, { timestamp = NOW - 60_000, responseId = 'resp_A' } = {}) {
    local.setItem(HISTORY, JSON.stringify({ owner, messages: messagesA, timestamp }));
    session.setItem(RESPONSE, JSON.stringify({ owner, id: responseId }));
}

function assertCleared() {
    assert.equal(local.getItem(HISTORY), null, 'history should be removed from localStorage');
    assert.equal(session.getItem(RESPONSE), null, 'response ID should be removed from sessionStorage');
}

/** Simulates a page load with the server-rendered globals from _Layout.cshtml. */
function loadPage({ authenticated, owner }) {
    win.IS_AUTHENTICATED = authenticated;
    win.CHAT_STORAGE_OWNER = owner;
    return useChatWidget();
}

beforeEach(() => {
    local.clear();
    session.clear();
    for (const k of Object.keys(win)) delete win[k];
});

test('same owner: stored history and response ID are loaded', () => {
    storeFor(OWNER_A);
    assert.deepEqual(readOwnedChatState(OWNER_A, local, session, NOW), { messages: messagesA, lastResponseId: 'resp_A' });
    assert.notEqual(local.getItem(HISTORY), null);
});

test('same owner via page load: widget shows the stored messages', () => {
    storeFor(OWNER_A, { timestamp: Date.now() - 60_000 });
    const widget = loadPage({ authenticated: true, owner: OWNER_A });
    assert.deepEqual(widget.chatMessages.value, messagesA);
});

test('different owner: nothing is loaded and storage is cleared', () => {
    storeFor(OWNER_A);
    assert.deepEqual(readOwnedChatState(OWNER_B, local, session, NOW), { messages: [], lastResponseId: null });
    assertCleared();
});

test('different owner via page load: user B does not see user A history', () => {
    storeFor(OWNER_A, { timestamp: Date.now() - 60_000 });
    const widget = loadPage({ authenticated: true, owner: OWNER_B });
    assert.deepEqual(widget.chatMessages.value, []);
    assertCleared();
});

test('history owned by B but response ID owned by A: neither is reused', () => {
    local.setItem(HISTORY, JSON.stringify({ owner: OWNER_B, messages: messagesA, timestamp: NOW - 1000 }));
    session.setItem(RESPONSE, JSON.stringify({ owner: OWNER_A, id: 'resp_A' }));
    assert.deepEqual(readOwnedChatState(OWNER_B, local, session, NOW), { messages: [], lastResponseId: null });
    assertCleared();
});

test('legacy unowned data (pre-PR format) is not loaded and is cleared', () => {
    local.setItem(HISTORY, JSON.stringify({ messages: messagesA, timestamp: NOW - 1000 }));
    session.setItem(RESPONSE, 'resp_legacy'); // old format: bare string
    assert.deepEqual(readOwnedChatState(OWNER_A, local, session, NOW), { messages: [], lastResponseId: null });
    assertCleared();
});

test('legacy unowned history alone (no response ID) is not loaded', () => {
    local.setItem(HISTORY, JSON.stringify({ messages: messagesA, timestamp: NOW - 1000 }));
    assert.deepEqual(readOwnedChatState(OWNER_A, local, session, NOW).messages, []);
    assertCleared();
});

test('signed out (owner null): nothing is loaded and storage is cleared', () => {
    storeFor(OWNER_A);
    assert.deepEqual(readOwnedChatState(null, local, session, NOW), { messages: [], lastResponseId: null });
    assertCleared();
});

test('signed out via page load: storage left by user A is cleared', () => {
    storeFor(OWNER_A, { timestamp: Date.now() - 60_000 });
    const widget = loadPage({ authenticated: false, owner: null });
    assert.deepEqual(widget.chatMessages.value, []);
    assertCleared();
});

test('IS_AUTHENTICATED false wins even if an owner marker is present', () => {
    storeFor(OWNER_A, { timestamp: Date.now() - 60_000 });
    const widget = loadPage({ authenticated: false, owner: OWNER_A });
    assert.deepEqual(widget.chatMessages.value, []);
    assertCleared();
});

test('expired history (older than 2 hours) is not loaded and is cleared', () => {
    storeFor(OWNER_A, { timestamp: NOW - (2 * 60 * 60 * 1000 + 1) });
    assert.deepEqual(readOwnedChatState(OWNER_A, local, session, NOW), { messages: [], lastResponseId: null });
    assertCleared();
});

test('history without a timestamp is treated as expired', () => {
    local.setItem(HISTORY, JSON.stringify({ owner: OWNER_A, messages: messagesA }));
    assert.deepEqual(readOwnedChatState(OWNER_A, local, session, NOW).messages, []);
    assertCleared();
});

test('corrupt stored JSON is cleared, not thrown', () => {
    local.setItem(HISTORY, '{not json');
    assert.deepEqual(readOwnedChatState(OWNER_A, local, session, NOW), { messages: [], lastResponseId: null });
    assertCleared();
});
