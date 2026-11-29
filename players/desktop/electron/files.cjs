'use strict';
// Small file helpers for userData state: atomic writes (temp file + rename) with private modes.

const fs = require('node:fs/promises');
const path = require('node:path');
const crypto = require('node:crypto');

async function ensurePrivateDir(directory) {
  await fs.mkdir(directory, { recursive: true, mode: 0o700 });
}

async function writeFileAtomic(file, data, mode = 0o600) {
  await ensurePrivateDir(path.dirname(file));
  const temporary = `${file}.${crypto.randomBytes(6).toString('hex')}.tmp`;
  try {
    const handle = await fs.open(temporary, 'wx', mode);
    try {
      await handle.writeFile(data);
      await handle.sync();
    } finally {
      await handle.close();
    }
    await fs.rename(temporary, file);
  } catch (error) {
    await fs.rm(temporary, { force: true }).catch(() => {});
    throw error;
  }
}

// Reads a small JSON file; returns null when missing, oversized or malformed.
async function readJsonFile(file, maxBytes) {
  try {
    const stat = await fs.stat(file);
    if (!stat.isFile() || stat.size > maxBytes) return null;
    return JSON.parse(await fs.readFile(file, 'utf8'));
  } catch {
    return null;
  }
}

// Serialises async operations (one writer at a time per file).
function createQueue() {
  let tail = Promise.resolve();
  return task => {
    const run = tail.then(task, task);
    tail = run.catch(() => {});
    return run;
  };
}

module.exports = { ensurePrivateDir, writeFileAtomic, readJsonFile, createQueue };
