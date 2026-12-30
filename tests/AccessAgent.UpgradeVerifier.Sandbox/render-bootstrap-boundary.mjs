import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';

const [includePath, installerPath, output] = process.argv.slice(2);
const include = readFileSync(includePath, 'utf8');
const installer = readFileSync(installerPath, 'utf8');
const hash = path => createHash('sha256').update(readFileSync(path)).digest('hex').toUpperCase();
const boundary = include.match(/Result\s*:=\s*('-NoProfile[\s\S]*?\s*'\s*}\s*catch[\s\S]*?}\s*}"');/);
assert.ok(boundary, 'Could not locate the compiled PowerShell command expression');
const terms = boundary[1].match(/'(?:[^']|'')*'|PowerShellLiteral\(\w+\)/g);
assert.ok(terms?.length);
assert.equal(boundary[1].replace(/'(?:[^']|'')*'|PowerShellLiteral\(\w+\)|\+|\s+/g, ''), '');

const inputs = {
  ScriptPath: "C:\\BootstrapFocal\\bootstrap's script.ps1",
  ArchivePath: 'C:\\BootstrapFocal\\trust archive.zip',
  ScriptHash: hash(join(output, 'Install-AccessAgentUpgradeTrust.ps1')),
  ArchiveHash: hash(join(output, 'Avelri-AccessAgent-Trust.zip')),
};
const command = terms.map(term => {
  if (term.startsWith("'")) return term.slice(1, -1).replaceAll("''", "'");
  const param = /^PowerShellLiteral\((\w+)\)$/.exec(term)[1];
  assert.ok(inputs[param]);
  return "'" + inputs[param].replaceAll("'", "''") + "'";
}).join('');

assert.match(installer, /^PrivilegesRequired=lowest\r?$/m);
assert.match(installer, /Parameters := AccessAgentTrustCommand\(TrustBootstrapPath, TrustArchivePath,/);
const elevation = installer.slice(installer.indexOf('Parameters := AccessAgentTrustCommand('));
assert.match(elevation, /if not ShellExec\('runas'[\s\S]*?ExitCode\) then\s*begin[\s\S]*?cancelada\.';\s*Exit;\s*end;/);
assert.match(elevation, /if ExitCode <> 0 then\s*begin[\s\S]*?Exit;\s*end;/);
assert.doesNotMatch(command, /-ExecutionPolicy Bypass|-File /);
writeFileSync(join(output, 'arguments.txt'), command);
console.log('PRODUCTION_BOUNDARY_RENDERED_AND_CANCELLATION_BRANCH_CHECKED=PASS');
