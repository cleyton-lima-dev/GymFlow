import { createHash, generateKeyPairSync, sign } from 'node:crypto';
import { copyFileSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';

const [output, agentZip, buildInfo] = process.argv.slice(2);
if (!output || !agentZip || !buildInfo) throw Error('usage: prepare.mjs <output> <synthetic ZIP> <synthetic BUILD-INFO>');
mkdirSync(output, { recursive: true });
const sha = bytes => createHash('sha256').update(bytes).digest('hex');
const pair = () => generateKeyPairSync('ed25519');
const publicBytes = key => Buffer.from(key.export({ format: 'jwk' }).x, 'base64url');
const [root, old, replacement, stranger] = [pair(), pair(), pair(), pair()];
writeFileSync(join(output, 'root.pub'), publicBytes(root.publicKey));
writeFileSync(join(output, 'desktop-key.pub'), publicBytes(stranger.publicKey));
copyFileSync(agentZip, join(output, 'candidate.zip'));

const domain = { product: 'Avelri.AccessAgent.Upgrade.v1', channel: 'production' };
const legacy = new Map([
  ['gymflow.accessagent.exe', 'synthetic legacy executable'],
  ['legacy.dll', 'synthetic legacy dependency'],
]);
const baselines = [sha(Buffer.from([...legacy].sort().map(([path, bytes]) => path + '\t' + sha(bytes) + '\n').join('')))];
for (const [path, bytes] of legacy) writeFileSync(join(output, path), bytes);

const policyKey = (id, key, revoked) => ({ id, publicKey: publicBytes(key.publicKey).toString('base64'), revoked });
const oldKey = policyKey('old', old, false);
const nextKey = policyKey('next', replacement, false);
function encode(value) { return Buffer.from(JSON.stringify(value)); }
function policy(name, version, minimumSequence, keys, signer = root) {
  const bytes = encode({ ...domain, version, minimumSequence, baselines, keys });
  const signature = sign(null, bytes, signer.privateKey);
  writeFileSync(join(output, name + '.json'), encode({ payload: bytes.toString('base64'), signature: signature.toString('base64') }));
}
policy('policy-initial', 1, 12, [oldKey]);
policy('policy-rotated', 2, 12, [{ ...oldKey, revoked: true }, nextKey]);
policy('policy-resurrected', 3, 12, [oldKey, nextKey]);
policy('policy-lower-floor', 3, 11, [{ ...oldKey, revoked: true }, nextKey]);
policy('policy-desktop-key', 3, 12, [{ ...oldKey, revoked: true }, nextKey, policyKey('desktop', stranger, false)]);
policy('policy-untrusted', 3, 12, [{ ...oldKey, revoked: true }, nextKey], stranger);

const info = readFileSync(buildInfo, 'utf8');
const commit = /^SourceCommit=([0-9a-f]{40})\r?$/m.exec(info)?.[1];
const tree = /^SourceTree=([0-9a-f]{40})\r?$/m.exec(info)?.[1];
if (!commit || !tree) throw Error('Synthetic ZIP identity is missing.');
const release = { ...domain, keyId: 'old', sequence: 12, sha256: sha(readFileSync(agentZip)), commit, tree };
function approval(name, record, signer) {
  const bytes = encode(record);
  writeFileSync(join(output, name + '.json'), bytes);
  writeFileSync(join(output, name + '.sig'), sign(null, bytes, signer.privateKey));
}
approval('approval-old', release, old);
approval('approval-next', { ...release, keyId: 'next' }, replacement);
approval('approval-downgrade', { ...release, keyId: 'next', sequence: 11 }, replacement);
approval('approval-wrong-tree', { ...release, tree: '0'.repeat(40) }, old);
approval('approval-wrong-hash', { ...release, sha256: '0'.repeat(64) }, old);
