'use strict';
/**
 * Windows update signatures, pinned to the certificate that signed the running app.
 *
 * The same file is electron-app/windows-signature.js (the Snacks server app) and
 * players/desktop/electron/windows-signature.cjs (Snacks Player); keep them identical.
 *
 * electron-updater's own Windows check installs an update only when Windows reports its Authenticode signature Valid
 * (trusted chain) and issued to a configured publisher name. Snacks is signed with its own certificate, which users'
 * machines do not trust, so that check would refuse every update. This replaces it with a stricter one that does not
 * depend on trust: the downloaded installer must be signed by the SAME certificate as the running app (its SHA-1
 * thumbprint), or by one listed in package.json "snacksUpdater".windowsSignerThumbprints (a renewed certificate taking
 * over).
 *
 *   - Windows' verdict (PowerShell Get-AuthenticodeSignature, plus the signer's chain status): Valid is accepted; the
 *     untrusted-root result (Status UnknownError, chain status exactly UntrustedRoot) is accepted only with the pinned
 *     thumbprint AND this module's own integrity check below. HashMismatch, NotSigned, NotTrusted (explicitly
 *     distrusted), NotSupportedFileFormat, Incompatible, any other status or chain problem, a missing signer, and a
 *     running app that is itself unsigned (a development build) are refused.
 *   - The integrity check (verifyAuthenticodeFile) re-does what Windows does before it looks at the chain, in Node and
 *     independent of any trust store: the PE image hash over the whole file except the checksum, the certificate-table
 *     entry and the table itself equals the digest the signature covers; the PKCS#7 signature over that digest verifies
 *     with the signer certificate's key; the signer's thumbprint is the pinned one; and nothing is hidden in or after
 *     the certificate table (the table must end the file, hold exactly one signature and pad only with zeros).
 *
 * Pure parts (decideUpdateSignature, parseProbeOutput, the PE/PKCS#7 parsing) are unit-tested; the PowerShell calls run
 * on Windows only.
 */

const crypto = require('node:crypto');
const fs = require('node:fs');
const path = require('node:path');
const { execFile } = require('node:child_process');

/** System.Management.Automation.SignatureStatus, as ConvertTo-Json writes it (a number). */
const SIGNATURE_STATUS = Object.freeze({
  Valid: 0, UnknownError: 1, NotSigned: 2, HashMismatch: 3, NotTrusted: 4, NotSupportedFileFormat: 5, Incompatible: 6,
});

/** X509ChainStatusFlags.UntrustedRoot: the chain ends in a root this machine does not trust (a self-made certificate). */
const CHAIN_UNTRUSTED_ROOT = 32;

const OID = Object.freeze({
  signedData: '1.2.840.113549.1.7.2',
  spcIndirectData: '1.3.6.1.4.1.311.2.1.4',
  contentType: '1.2.840.113549.1.9.3',
  messageDigest: '1.2.840.113549.1.9.4',
  rsassaPss: '1.2.840.113549.1.1.10',
});

const HASH_BY_OID = Object.freeze({
  '1.3.14.3.2.26': 'sha1',
  '2.16.840.1.101.3.4.2.1': 'sha256',
  '2.16.840.1.101.3.4.2.2': 'sha384',
  '2.16.840.1.101.3.4.2.3': 'sha512',
});

class SignatureError extends Error {}

/******************************************************************
 *  DER (only what Authenticode's PKCS#7 needs)
 ******************************************************************/

function tlv(buf, off) {
  if (off + 2 > buf.length) throw new SignatureError('truncated DER');
  const tag = buf[off];
  if ((tag & 0x1f) === 0x1f) throw new SignatureError('unsupported DER tag');
  let len = buf[off + 1];
  let hdr = 2;
  if (len & 0x80) {
    const n = len & 0x7f;
    if (n === 0 || n > 4 || off + 2 + n > buf.length) throw new SignatureError('unsupported DER length');
    len = 0;
    for (let i = 0; i < n; i++) len = len * 256 + buf[off + 2 + i];
    hdr = 2 + n;
  }
  const start = off + hdr;
  const end = start + len;
  if (end > buf.length) throw new SignatureError('DER value overruns its container');
  return { tag, off, start, end };
}

function kids(buf, node) {
  const out = [];
  let p = node.start;
  while (p < node.end) {
    const child = tlv(buf, p);
    if (child.end > node.end) throw new SignatureError('DER child overruns its parent');
    out.push(child);
    p = child.end;
  }
  return out;
}

function expect(node, tag, what) {
  if (!node || node.tag !== tag) throw new SignatureError(`unexpected structure: ${what}`);
  return node;
}

const whole = (buf, node) => buf.subarray(node.off, node.end);
const inner = (buf, node) => buf.subarray(node.start, node.end);

function oidOf(buf, node) {
  expect(node, 0x06, 'OID');
  const b = inner(buf, node);
  if (b.length === 0) throw new SignatureError('empty OID');
  const arcs = [];
  let v = 0;
  for (let i = 0; i < b.length; i++) {
    v = v * 128 + (b[i] & 0x7f);
    if (!(b[i] & 0x80)) {
      if (arcs.length === 0) arcs.push(v < 80 ? Math.floor(v / 40) : 2, v < 80 ? v % 40 : v - 80);
      else arcs.push(v);
      v = 0;
    }
  }
  return arcs.join('.');
}

function hashNameOf(buf, algorithmIdentifier) {
  const name = HASH_BY_OID[oidOf(buf, kids(buf, expect(algorithmIdentifier, 0x30, 'AlgorithmIdentifier'))[0])];
  if (!name) throw new SignatureError('unsupported digest algorithm');
  return name;
}

/******************************************************************
 *  PE layout and the certificate table
 ******************************************************************/

/**
 * Where the PE checksum, the certificate-table directory entry and the table are.
 * @param {(offset: number, length: number) => Buffer} read
 * @param {number} size  file size
 */
function peLayout(read, size) {
  if (size < 0x40) throw new SignatureError('not a PE file');
  const dos = read(0, 0x40);
  if (dos.readUInt16LE(0) !== 0x5a4d) throw new SignatureError('not a PE file');
  const peOff = dos.readUInt32LE(0x3c);
  if (peOff + 24 + 2 > size) throw new SignatureError('not a PE file');
  const coff = read(peOff, 26);
  if (coff.readUInt32LE(0) !== 0x00004550) throw new SignatureError('not a PE file');
  const optSize = coff.readUInt16LE(20);
  const opt = peOff + 24;
  const magic = coff.readUInt16LE(24);
  let rvaCountOff;
  let dirs;
  if (magic === 0x10b) { rvaCountOff = opt + 92; dirs = opt + 96; }
  else if (magic === 0x20b) { rvaCountOff = opt + 108; dirs = opt + 112; }
  else throw new SignatureError('unknown PE optional header');
  const certDirOff = dirs + 4 * 8;
  if (certDirOff + 8 > opt + optSize || certDirOff + 8 > size) throw new SignatureError('PE has no certificate directory');
  if (read(rvaCountOff, 4).readUInt32LE(0) < 5) throw new SignatureError('PE has no certificate directory');
  const entry = read(certDirOff, 8);
  return {
    checksumOff: opt + 64,
    certDirOff,
    certOff: entry.readUInt32LE(0),
    certLen: entry.readUInt32LE(4),
    size,
  };
}

/**
 * The PKCS#7 blob of the one Authenticode signature, after checking that the table ends the file, holds exactly one
 * WIN_CERTIFICATE (revision 2.0, PKCS_SIGNED_DATA) and pads it only with zeros — nothing can hide inside or after it.
 */
function signatureBlob(read, layout) {
  const { certOff, certLen, certDirOff, size } = layout;
  if (certOff === 0 || certLen === 0) return null;
  if (certOff < certDirOff + 8 || certOff % 8 !== 0 || certLen < 8 || certOff + certLen !== size)
    throw new SignatureError('the certificate table is not the aligned end of the file');
  const table = read(certOff, certLen);
  const dwLength = table.readUInt32LE(0);
  if (table.readUInt16LE(4) !== 0x0200 || table.readUInt16LE(6) !== 0x0002) throw new SignatureError('not an Authenticode PKCS#7 signature');
  if (dwLength < 8 || ((dwLength + 7) & ~7) !== certLen) throw new SignatureError('the certificate table holds more than one signature');
  // dwLength usually counts the zero padding up to the next 8-byte boundary too (signtool's layout); either way only
  // fewer than 8 zero bytes may follow the PKCS#7 itself.
  const derEnd = 8 + tlv(table.subarray(8, dwLength), 0).end;
  if (certLen - derEnd >= 8) throw new SignatureError('data after the signature');
  for (let i = derEnd; i < certLen; i++) if (table[i] !== 0) throw new SignatureError('data after the signature');
  return table.subarray(8, derEnd);
}

/******************************************************************
 *  PKCS#7 SignedData (the primary signature)
 ******************************************************************/

function parseSignedData(der) {
  const contentInfo = kids(der, expect(tlv(der, 0), 0x30, 'ContentInfo'));
  if (oidOf(der, contentInfo[0]) !== OID.signedData) throw new SignatureError('not PKCS#7 SignedData');
  const signedData = kids(der, expect(kids(der, expect(contentInfo[1], 0xa0, 'SignedData wrapper'))[0], 0x30, 'SignedData'));

  let i = 2; // version, digestAlgorithms
  const encap = kids(der, expect(signedData[i++], 0x30, 'encapContentInfo'));
  if (oidOf(der, encap[0]) !== OID.spcIndirectData) throw new SignatureError('not an Authenticode signature');
  const spc = expect(kids(der, expect(encap[1], 0xa0, 'content wrapper'))[0], 0x30, 'SpcIndirectDataContent');
  const digestInfo = kids(der, expect(kids(der, spc)[1], 0x30, 'DigestInfo'));
  const imageDigest = { hash: hashNameOf(der, digestInfo[0]), value: Buffer.from(inner(der, expect(digestInfo[1], 0x04, 'image digest'))) };

  const certificates = [];
  if (signedData[i] && signedData[i].tag === 0xa0) certificates.push(...kids(der, signedData[i++]).filter((c) => c.tag === 0x30));
  if (signedData[i] && signedData[i].tag === 0xa1) i++;
  const signerInfos = kids(der, expect(signedData[i], 0x31, 'signerInfos'));
  if (signerInfos.length !== 1) throw new SignatureError('expected exactly one signer');

  const si = kids(der, expect(signerInfos[0], 0x30, 'SignerInfo'));
  const sid = kids(der, expect(si[1], 0x30, 'issuerAndSerialNumber'));
  const signerHash = hashNameOf(der, si[2]);
  const signedAttrs = expect(si[3], 0xa0, 'signed attributes');
  const signatureAlgorithm = oidOf(der, kids(der, expect(si[4], 0x30, 'signatureAlgorithm'))[0]);
  const signature = Buffer.from(inner(der, expect(si[5], 0x04, 'signature')));

  let messageDigest = null;
  let contentType = null;
  for (const attr of kids(der, signedAttrs)) {
    const [type, values] = kids(der, expect(attr, 0x30, 'attribute'));
    const first = kids(der, expect(values, 0x31, 'attribute values'))[0];
    const name = oidOf(der, type);
    if (name === OID.messageDigest) messageDigest = Buffer.from(inner(der, expect(first, 0x04, 'messageDigest')));
    else if (name === OID.contentType) contentType = oidOf(der, first);
  }

  const signer = certificates.find((cert) => {
    const tbs = kids(der, kids(der, cert)[0]);
    const at = tbs[0].tag === 0xa0 ? 1 : 0;
    return whole(der, tbs[at]).equals(whole(der, sid[1])) && whole(der, tbs[at + 2]).equals(whole(der, sid[0]));
  });
  if (!signer) throw new SignatureError('the signer certificate is missing');

  // The signed attributes are signed as a SET (tag 0x31), not as the [0] they are stored under.
  const attrsToVerify = Buffer.from(whole(der, signedAttrs));
  attrsToVerify[0] = 0x31;

  return {
    imageDigest,
    spcContent: Buffer.from(inner(der, spc)), // Authenticode hashes the SpcIndirectDataContent value without tag and length
    signerHash,
    signatureAlgorithm,
    signature,
    messageDigest,
    contentType,
    signedAttributes: attrsToVerify,
    signerCertificate: Buffer.from(whole(der, signer)),
  };
}

/** SHA-1 of the certificate, upper-case hex: what Windows calls its thumbprint. */
function thumbprintOf(certificateDer) {
  return crypto.createHash('sha1').update(certificateDer).digest('hex').toUpperCase();
}

/** Checks the signature chain from the signer's key to the image digest. Returns the signer thumbprint. */
function verifySignedData(sd) {
  if (sd.contentType !== OID.spcIndirectData) throw new SignatureError('the signed content type is not Authenticode');
  if (!sd.messageDigest) throw new SignatureError('no messageDigest attribute');
  if (!crypto.createHash(sd.signerHash).update(sd.spcContent).digest().equals(sd.messageDigest))
    throw new SignatureError('the signed digest does not match the signature content');
  if (sd.signatureAlgorithm === OID.rsassaPss) throw new SignatureError('RSASSA-PSS signatures are not supported');
  const key = new crypto.X509Certificate(sd.signerCertificate).publicKey;
  if (!crypto.verify(sd.signerHash, sd.signedAttributes, key, sd.signature))
    throw new SignatureError("the signature does not verify with the signer certificate's key");
  return thumbprintOf(sd.signerCertificate);
}

/** The byte ranges the Authenticode image hash covers: all but the checksum, the table's directory entry and the table. */
function imageRanges(layout) {
  return [
    [0, layout.checksumOff],
    [layout.checksumOff + 4, layout.certDirOff],
    [layout.certDirOff + 8, layout.certOff],
  ];
}

/******************************************************************
 *  Files
 ******************************************************************/

function syncReader(fd) {
  return (offset, length) => {
    const out = Buffer.alloc(length);
    const n = fs.readSync(fd, out, 0, length, offset);
    if (n !== length) throw new SignatureError('unexpected end of file');
    return out;
  };
}

/**
 * The signer of a PE file without hashing it (cheap: headers and the certificate table only). For "is the running app
 * signed, and by what" — the running app's image is not re-hashed.
 * @returns {{ signed: boolean, thumbprint: string|null, reason: string|null }}
 */
function readSignerSync(filePath) {
  let fd;
  try {
    fd = fs.openSync(filePath, 'r');
    const read = syncReader(fd);
    const layout = peLayout(read, fs.fstatSync(fd).size);
    const blob = signatureBlob(read, layout);
    if (!blob) return { signed: false, thumbprint: null, reason: 'not signed' };
    return { signed: true, thumbprint: verifySignedData(parseSignedData(blob)), reason: null };
  } catch (error) {
    return { signed: false, thumbprint: null, reason: error instanceof SignatureError ? error.message : `unreadable: ${error.message}` };
  } finally {
    if (fd !== undefined) try { fs.closeSync(fd); } catch { /* ignore */ }
  }
}

/**
 * The full chain-independent Authenticode check of a PE file (see the header).
 * @returns {Promise<{ intact: boolean, thumbprint: string|null, reason: string|null }>}
 */
async function verifyAuthenticodeFile(filePath) {
  let handle;
  try {
    handle = await fs.promises.open(filePath, 'r');
    const { size } = await handle.stat();
    const fd = handle.fd;
    const read = syncReader(fd);
    const layout = peLayout(read, size);
    const blob = signatureBlob(read, layout);
    if (!blob) return { intact: false, thumbprint: null, reason: 'not signed' };
    const sd = parseSignedData(blob);
    const thumbprint = verifySignedData(sd);

    const hash = crypto.createHash(sd.imageDigest.hash);
    const chunk = Buffer.alloc(4 * 1024 * 1024);
    for (const [from, to] of imageRanges(layout)) {
      for (let at = from; at < to;) {
        const want = Math.min(chunk.length, to - at);
        const { bytesRead } = await handle.read(chunk, 0, want, at);
        if (bytesRead !== want) throw new SignatureError('unexpected end of file');
        hash.update(chunk.subarray(0, want));
        at += want;
      }
    }
    if (!hash.digest().equals(sd.imageDigest.value)) return { intact: false, thumbprint, reason: 'the file does not match its signature' };
    return { intact: true, thumbprint, reason: null };
  } catch (error) {
    return { intact: false, thumbprint: null, reason: error instanceof SignatureError ? error.message : `unreadable: ${error.message}` };
  } finally {
    if (handle) await handle.close().catch(() => {});
  }
}

/******************************************************************
 *  Windows' verdict (PowerShell)
 ******************************************************************/

/** A path inside a single-quoted PowerShell string: quotes doubled (electron-updater's own escaping). */
const psQuote = (value) => `'${String(value).replace(/'/g, "''")}'`;

/**
 * Get-AuthenticodeSignature of one file plus its signer's chain status (revocation not checked), as one JSON line:
 * { Status, StatusMessage, Path, Thumbprint, ChainStatus: "32" }. Single quotes only.
 */
function probeScript(filePath) {
  return [
    '[Console]::OutputEncoding = [Text.Encoding]::UTF8',
    `$s = Get-AuthenticodeSignature -LiteralPath ${psQuote(filePath)}`,
    '$flags = @()',
    "if ($s.SignerCertificate) { $c = New-Object System.Security.Cryptography.X509Certificates.X509Chain; $c.ChainPolicy.RevocationMode = 'NoCheck'; [void]$c.Build($s.SignerCertificate); $flags = @($c.ChainStatus | ForEach-Object { [int]$_.Status }) }",
    '$t = $null; if ($s.SignerCertificate) { $t = [string]$s.SignerCertificate.Thumbprint }',
    "[pscustomobject]@{ Status = [int]$s.Status; StatusMessage = [string]$s.StatusMessage; Path = [string]$s.Path; Thumbprint = $t; ChainStatus = ($flags -join ',') } | ConvertTo-Json -Compress",
  ].join('; ');
}

/** Reads probeScript's output. Throws on anything else. */
function parseProbeOutput(stdout) {
  const data = JSON.parse(String(stdout).trim());
  if (!data || typeof data !== 'object' || !Number.isInteger(data.Status)) throw new SignatureError('unexpected Get-AuthenticodeSignature output');
  return {
    status: data.Status,
    statusMessage: typeof data.StatusMessage === 'string' ? data.StatusMessage : '',
    path: typeof data.Path === 'string' ? data.Path : '',
    thumbprint: normalizeThumbprint(data.Thumbprint),
    chain: String(data.ChainStatus ?? '').split(',').map((s) => s.trim()).filter(Boolean).map(Number),
  };
}

/** Upper-case 40-hex thumbprint, or null. */
function normalizeThumbprint(value) {
  if (typeof value !== 'string') return null;
  const t = value.replace(/[\s:]/g, '').toUpperCase();
  return /^[0-9A-F]{40}$/.test(t) ? t : null;
}

const STATUS_NAME = Object.fromEntries(Object.entries(SIGNATURE_STATUS).map(([k, v]) => [v, k]));

/** Windows' untrusted-root verdict: status UnknownError and a chain whose only problem is the untrusted root. */
function isUntrustedRootOnly(probe) {
  return probe.status === SIGNATURE_STATUS.UnknownError && probe.chain.length > 0 && probe.chain.every((f) => f === CHAIN_UNTRUSTED_ROOT);
}

function acceptableRunning(probe) {
  return probe && probe.thumbprint && (probe.status === SIGNATURE_STATUS.Valid || isUntrustedRootOnly(probe));
}

/**
 * The decision. Pure.
 * @param {object} input
 * @param {object|null} input.installer   parseProbeOutput of the downloaded installer
 * @param {object|null} input.running     parseProbeOutput of the running app (process.execPath)
 * @param {string[]}    [input.allowedThumbprints]  package.json "snacksUpdater".windowsSignerThumbprints
 * @param {{ intact: boolean, thumbprint: string|null, reason: string|null }|null} [input.integrity]  verifyAuthenticodeFile
 * @returns {string|null}  null to accept, otherwise why the update is refused
 */
function decideUpdateSignature({ installer, running, allowedThumbprints = [], integrity = null }) {
  if (!acceptableRunning(running)) return 'this build is not signed, so it does not install updates (download the new version instead)';
  if (!installer) return 'the update could not be checked';
  if (!installer.thumbprint) return `the update is not signed (${STATUS_NAME[installer.status] ?? installer.status})`;

  const pinned = new Set([running.thumbprint, ...allowedThumbprints.map(normalizeThumbprint).filter(Boolean)]);
  if (!pinned.has(installer.thumbprint)) return `the update is signed by another certificate (${installer.thumbprint})`;

  if (installer.status === SIGNATURE_STATUS.Valid) return null;
  if (isUntrustedRootOnly(installer)) {
    if (!integrity || !integrity.intact) return `the update does not match its signature (${integrity?.reason ?? 'not checked'})`;
    if (integrity.thumbprint !== installer.thumbprint) return 'the update was signed by another certificate than Windows reported';
    return null;
  }
  return `Windows refused the update's signature (${STATUS_NAME[installer.status] ?? installer.status}${installer.statusMessage ? `: ${installer.statusMessage}` : ''})`;
}

/** PowerShell from System32 (not whatever "powershell.exe" the PATH finds), with PSModulePath unset like electron-updater. */
function runPowerShell(script, { timeoutMs = 20 * 1000 } = {}) {
  const exe = path.join(process.env.SystemRoot || 'C:\\Windows', 'System32', 'WindowsPowerShell', 'v1.0', 'powershell.exe');
  const env = Object.fromEntries(Object.entries(process.env).filter(([k]) => k.toLowerCase() !== 'psmodulepath'));
  return new Promise((resolve) => {
    execFile(exe, ['-NoProfile', '-NonInteractive', '-InputFormat', 'None', '-Command', script],
      { env, timeout: timeoutMs, windowsHide: true, encoding: 'utf8', maxBuffer: 1024 * 1024 },
      (error, stdout, stderr) => resolve({ code: error ? (Number.isInteger(error.code) ? error.code : -1) : 0, stdout: stdout || '', stderr: stderr || '', error }));
  });
}

/**
 * electron-updater's verifyUpdateCodeSignature replacement: (publisherNames, installerPath) → null | reason.
 * publisherNames are ignored (the pin is the running app's certificate).
 */
function createInstallerVerifier({ execPath = process.execPath, allowedThumbprints = [], run = runPowerShell, verifyFile = verifyAuthenticodeFile, log = () => {} } = {}) {
  async function probe(file) {
    const result = await run(probeScript(file));
    if (result.code !== 0 || result.stderr.trim()) throw new SignatureError(`Get-AuthenticodeSignature failed: ${(result.stderr || result.error?.message || '').trim().slice(0, 200)}`);
    return parseProbeOutput(result.stdout);
  }
  return async function verify(_publisherNames, installerPath) {
    try {
      const [installer, running, integrity] = await Promise.all([probe(installerPath), probe(execPath), verifyFile(installerPath)]);
      if (installer.path && path.win32.normalize(installer.path).toLowerCase() !== path.win32.normalize(installerPath).toLowerCase())
        return `Windows checked another file (${installer.path})`;
      const verdict = decideUpdateSignature({ installer, running, allowedThumbprints, integrity });
      log(verdict ? `update signature refused: ${verdict}` : `update signature accepted (${installer.thumbprint})`);
      return verdict;
    } catch (error) {
      const reason = `the update's signature could not be checked: ${error.message}`;
      log(reason);
      return reason;
    }
  };
}

/**
 * Makes an electron-updater NsisUpdater run `verify` on every download. Setting verifyUpdateCodeSignature alone is not
 * enough: NsisUpdater.verifySignature skips the check entirely when app-update.yml names no publisherName (the Player's
 * build names none), so that method is replaced on the instance too.
 */
function installVerifier(autoUpdater, verify) {
  if (!autoUpdater || typeof autoUpdater.verifySignature !== 'function') return false;
  autoUpdater.verifyUpdateCodeSignature = verify;
  autoUpdater.verifySignature = (tempUpdateFile) => verify([], tempUpdateFile);
  return true;
}

/******************************************************************
 *  Elevation
 ******************************************************************/

/**
 * Whether installing into the app's folder needs an administrator (a per-machine install under Program Files). Tried by
 * creating a file there: Node's fs.access does not consult Windows ACLs.
 */
function installNeedsElevation(appDir = path.dirname(process.execPath)) {
  const probe = path.join(appDir, `.snacks-write-test-${process.pid}-${Date.now()}`);
  try {
    fs.closeSync(fs.openSync(probe, 'wx'));
    fs.unlinkSync(probe);
    return false;
  } catch (error) {
    return error.code === 'EPERM' || error.code === 'EACCES';
  }
}

/** Start-Process -Verb RunAs: Windows asks for an administrator's OK; a refusal or failure exits non-zero. */
function elevationScript(installerPath, args) {
  const list = args.map(psQuote).join(',');
  return `try { $p = Start-Process -FilePath ${psQuote(installerPath)} -ArgumentList ${list} -Verb RunAs -PassThru -ErrorAction Stop; if ($p) { exit 0 } else { exit 2 } } catch { [Console]::Error.WriteLine($_.Exception.Message); exit 1 }`;
}

/**
 * Starts the installer elevated and reports whether it really started. The caller quits the app only after
 * { started: true }; on a refused or unanswered prompt the app keeps running.
 * @returns {Promise<{ started: boolean, reason: string|null }>}
 */
async function startElevated(installerPath, args, { run = runPowerShell, timeoutMs = 10 * 60 * 1000 } = {}) {
  const result = await run(elevationScript(installerPath, args), { timeoutMs });
  if (result.code === 0) return { started: true, reason: null };
  return { started: false, reason: elevationRefusal(result) };
}

/** Why the elevated start did not happen, in the notice's words. Pure. */
function elevationRefusal(result) {
  if (result?.error?.killed || result?.error?.signal) return 'nobody approved the administrator prompt in time';
  return 'Windows did not get an administrator\'s OK to install the update';
}

module.exports = {
  SIGNATURE_STATUS,
  CHAIN_UNTRUSTED_ROOT,
  SignatureError,
  peLayout,
  signatureBlob,
  parseSignedData,
  verifySignedData,
  imageRanges,
  thumbprintOf,
  readSignerSync,
  verifyAuthenticodeFile,
  probeScript,
  parseProbeOutput,
  normalizeThumbprint,
  decideUpdateSignature,
  createInstallerVerifier,
  installVerifier,
  installNeedsElevation,
  elevationScript,
  startElevated,
  elevationRefusal,
  runPowerShell,
};
