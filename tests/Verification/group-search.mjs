// Run against the disposable --serve fixture only: node group-search.mjs PORT [chrome-path]
import { spawn } from 'node:child_process';
import { mkdtempSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import assert from 'node:assert/strict';

const port = Number(process.argv[2]);
assert(Number.isInteger(port) && port > 0 && port <= 65535);
const profile = mkdtempSync(join(tmpdir(), 'openui-groups-'));
const chrome = spawn(process.argv[3] ?? 'C:/Program Files/Google/Chrome/Application/chrome.exe', [
    '--headless=new', '--no-first-run', '--disable-background-networking', '--remote-debugging-pipe',
    '--user-data-dir=' + profile, 'about:blank'
], { stdio: ['ignore', 'ignore', 'ignore', 'pipe', 'pipe'] });

// Drive a real keyboard event without a browser automation package or a listening debug port.
let buffer = '', sequence = 0, sessionId;
const pending = new Map();
chrome.stdio[4].setEncoding('utf8').on('data', data => {
    const messages = (buffer + data).split('\0');
    buffer = messages.pop();
    for (const raw of messages) {
        const message = JSON.parse(raw);
        pending.get(message.id)?.(message);
        pending.delete(message.id);
    }
});
function send(method, params = {}) {
    return new Promise((resolve, reject) => {
        const id = ++sequence;
        pending.set(id, response => response.error ? reject(response.error) : resolve(response.result));
        chrome.stdio[3].write(JSON.stringify({ method, params, id, sessionId }) + '\0');
    });
}
async function evaluate(expression) {
    return (await send('Runtime.evaluate', { expression, returnByValue: true })).result.value;
}
async function wait(condition) {
    const deadline = Date.now() + 7000;
    while (!await evaluate(condition)) {
        if (Date.now() > deadline) throw Error(`${condition}: ${await evaluate('document.body.innerText')}`);
        await new Promise(resolve => setTimeout(resolve, 100));
    }
}
async function fill(selector, text) {
    await evaluate(`{ const input = document.querySelector('${selector}'); input.focus(); input.select(); }`);
    await send('Input.insertText', { text });
}
async function search(text) {
    await fill('input[type=search]', text);
    for (const type of ['keyDown', 'keyUp'])
        await send('Input.dispatchKeyEvent', { type, key: 'Enter', code: 'Enter', windowsVirtualKeyCode: 13, text: '\r' });
    await wait(`location.pathname !== '/part-groups/new' || document.querySelector('.alert') || document.querySelector('[role=status]')?.innerText.includes('${text}')`);
    assert.equal(await evaluate('location.pathname'), '/part-groups/new', 'Enter unexpectedly saved the group');
    assert.equal(await evaluate('document.querySelector("#name").value'), 'Keyboard test');
}
try {
    const { targetId } = await send('Target.createTarget', { url: 'about:blank' });
    ({ sessionId } = await send('Target.attachToTarget', { targetId, flatten: true }));
    if (process.argv.includes('--readiness') || process.argv.includes('--lifecycle')) await readiness();
    else if (process.argv.includes('--barcodes')) await barcodes();
    else await groups();
} finally {
    await send('Browser.close');
}

async function barcodes() {
    await send('Emulation.setDeviceMetricsOverride', { width: 375, height: 812, deviceScaleFactor: 1, mobile: true });
    await send('Page.navigate', { url: `https://localhost:${port}/parts` });
    await wait('document.querySelector("input[name=barcode]")');
    await fill('input[name=barcode]', '001a+B&#/');
    for (const type of ['keyDown', 'keyUp'])
        await send('Input.dispatchKeyEvent', { type, key: 'Enter', code: 'Enter', windowsVirtualKeyCode: 13, text: '\r' });
    await wait('document.body.innerText.includes("Roller bearing snapshot") && document.body.innerText.includes("Not selectable")');
    assert.equal(await evaluate('document.documentElement.scrollWidth'), 375);
    await evaluate(`document.querySelector('a[href$="/barcodes"]').click()`);
    await wait('document.querySelector(".records a")');
    assert.equal(await evaluate('document.documentElement.scrollWidth'), 375);
    await evaluate('document.querySelector(".records a").click()');
    await wait('document.querySelector("fieldset:enabled input")?.value === "001a+B&#/"');
    await evaluate('document.querySelectorAll("input[type=checkbox]")[1].click()');
    await evaluate('Array.from(document.querySelectorAll("button")).find(b => b.innerText === "Review save").click()');
    await wait('document.body.innerText.includes("Deactivate barcode")');
    assert.equal(await evaluate('document.documentElement.scrollWidth'), 375);
    console.log('PASS: 375px barcode Enter lookup, maintenance and deactivation review');
}

async function readiness() {
    await send('Emulation.setDeviceMetricsOverride', { width: 375, height: 812, deviceScaleFactor: 1, mobile: true });
    await send('Page.navigate', { url: `https://localhost:${port}/parts` });
    const follow = async selector => {
        await wait(`document.querySelector('${selector}')` + ' != null');
        await evaluate(`document.querySelector('${selector}').click()`);
    };
    const button = label => `Array.from(document.querySelectorAll('button:enabled')).find(b => b.innerText === '${label}')`;
    const click = async label => {
        await wait(`${button(label)} != null`);
        await evaluate(`${button(label)}.click()`);
    };
    const fits = async () => assert.equal(await evaluate('document.documentElement.scrollWidth'), 375);
    await follow('.records a[href^="/parts/"]');
    if (process.argv.includes('--lifecycle')) {
        await follow('a[href$="/lifecycle"]');
        await click('Review Deactivate');
        await wait('document.querySelector(".alert") != null');
        await fill('#Deactivate', ' Pause ');
        await click('Review Deactivate');
        await click('Confirm Deactivate');
        await wait(`${button('Review Return to Draft')} != null`);
        await fits();
        await follow('a[href$="/readiness"]');
        await wait('document.body.innerText.includes("Finance cannot refresh")');
        assert.equal(await evaluate(`${button('Review activation')} == null`), true);
        await follow('a[href$="/lifecycle"]');
        await click('Review Return to Draft');
        await click('Confirm Return to Draft');
        await wait('document.querySelector("dd")?.innerText === "Draft" && !document.querySelector("[role=status]")');
        await fits();
        await follow('a[href$="/readiness"]');
        await wait('document.body.innerText.includes("Review costing")');
        assert.equal(await evaluate(`${button('Review activation')} == null`), true);
        await click('Refresh readiness');
        await click('Review activation');
        await click('Confirm activation');
        await wait('document.querySelector("dd")?.innerText === "Active" && document.body.innerText.includes("Recertify costs")');
        await follow('a[href^="/parts/"]');
        await follow('a[href$="/lifecycle"]');
        await wait('document.querySelector("#Archive") != null');
        await fill('#Archive', 'Retire');
        await click('Review Archive');
        await click('Cancel');
        await click('Review Archive');
        await wait(`${button('Confirm Archive')} != null`);
        await fits();
        await click('Confirm Archive');
        await wait('document.querySelector("dd")?.innerText === "Archived" && !document.querySelector("textarea")');
        await fits();
        console.log('PASS: 375px deactivate, Inactive guidance, Draft return, fresh readiness, separate activation and irreversible archive');
        return;
    }
    await follow('a[href$="/readiness"]');
    await wait('document.querySelectorAll(".status li").length === 5');
    await fits();
    assert.equal(await evaluate('document.querySelectorAll(".status a").length'), 3);
    assert.equal(await evaluate(`${button('Review activation')} == null`), true);
    await click('Refresh readiness');
    await click('Review activation');
    await click('Cancel');
    await click('Review activation');
    await wait(`${button('Confirm activation')} != null`);
    await fits();
    await click('Confirm activation');
    await wait('document.querySelector("dd")?.innerText === "Active" && document.body.innerText.includes("Recertify costs")');
    await fits();
    assert.equal(await evaluate(`${button('Review activation')} == null`), true);
    console.log('PASS: 375px grouped issues, setup links, refresh, review, cancel and Active with new issues');
}

async function groups() {
    await send('Page.navigate', { url: `https://localhost:${port}/part-groups/new` });
    await wait('document.querySelector("#parentId") != null');
    await fill('#code', 'KEY');
    await fill('#name', 'Keyboard test');
    await wait('!document.querySelector(".actions button[type=submit]").disabled');
    await search('B & C');
    await wait('document.querySelector("#parentId").innerText.includes("FOUND")');
    await search('Malformed');
    await wait('document.querySelector(".alert")?.innerText.includes("unreadable")');
    await search('Retry');
    await wait('!document.querySelector(".alert") && document.querySelector("[role=status]").innerText.includes("Retry")');
    assert.equal(await evaluate('document.querySelector("#code").value'), 'KEY');
    await evaluate('document.querySelector(".actions button[type=submit]").click()');
    await wait('document.querySelector("h1")?.innerText === "Keyboard test"');
    console.log('PASS: Enter finds parents, malformed lookup preserves the draft, retry and explicit Save succeed');
}
