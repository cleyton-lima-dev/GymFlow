// Export notice evidence or verify the final Desktop build against a reviewed inventory.
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {gunzipSync} from 'node:zlib';
import {createHash} from 'node:crypto';

const options = Object.fromEntries(process.argv.slice(2).reduce((pairs, value, i, all) => {
  if (i % 2 === 0) pairs.push([value, all[i + 1]]);
  return pairs;
}, []));
const verifyRun = options['--verify-run'];
const exportRun = options['--approved-run'];
const run = verifyRun || exportRun;
const out = options['--output'];
if (!run || (verifyRun && (exportRun || out)) || (!verifyRun && !out)) {
  throw new Error('Use --approved-run <run> --output <empty directory> or --verify-run <run> --approved-inventory <file> --inventory-sha256 <SHA256>');
}
const parseJson = bytes => JSON.parse(bytes.toString('utf8').replace(/^\uFEFF/, ''));
const json = p => parseJson(fs.readFileSync(p));
const sha = bytes => createHash('sha256').update(bytes).digest('hex').toUpperCase();
const evidence = json(path.join(run, 'local-build-evidence.json'));
if (evidence.Result !== 'PASS' || !/^[a-f0-9]{40}$/.test(evidence.SourceCommit)) {
  throw new Error('Expected successful build evidence with the exact SourceCommit');
}
if (out && fs.existsSync(out) && fs.readdirSync(out).length) throw new Error('Output must be empty; preserve earlier documentation');
const desktop = path.join(run, 'source/desktop');
const release = path.dirname(evidence.Executable.Path);
const pubspec = fs.readFileSync(path.join(desktop, 'pubspec.yaml'), 'utf8');
const desktopVersion = pubspec.match(/^version:[ \t]*(\d+\.\d+\.\d+\+\d+)[ \t]*\r?$/m)?.[1];
if (!desktopVersion || (evidence.DesktopVersion && evidence.DesktopVersion !== desktopVersion)) {
  throw new Error('Desktop build evidence and the isolated pubspec disagree on version');
}
if (verifyRun && (evidence.DesktopVersion !== desktopVersion ||
    evidence.Executable?.FileVersion !== desktopVersion ||
    !Number.isSafeInteger(evidence.Executable.Bytes) || evidence.Executable.Bytes <= 0 ||
    !/^[0-9A-F]{64}$/.test(evidence.SourceArchiveSHA256 ?? '') ||
    !/^[0-9a-f]{40}$/.test(evidence.Flutter?.engineRevision ?? ''))) {
  throw new Error('Final Desktop build identity or provenance evidence is missing');
}
if (evidence.Executable.FileVersion &&
    ![desktopVersion, desktopVersion.replace('+', '.')].includes(evidence.Executable.FileVersion)) {
  throw new Error('Compiled Desktop version differs from build evidence');
}
if (path.basename(evidence.Executable.Path).toLowerCase() !== 'avelri_gestao.exe' ||
    sha(fs.readFileSync(evidence.Executable.Path)) !== evidence.Executable.SHA256?.toUpperCase() ||
    (verifyRun && fs.statSync(evidence.Executable.Path).size !== evidence.Executable.Bytes)) {
  throw new Error('Compiled Desktop executable differs from build evidence');
}
if (evidence.SourceArchiveSHA256 &&
    sha(fs.readFileSync(path.join(run, 'desktop-source.zip'))) !== evidence.SourceArchiveSHA256) {
  throw new Error('Desktop source archive differs from build evidence');
}
const config = json(path.join(desktop, '.dart_tool/package_config.json'));
const graph = json(path.join(desktop, '.dart_tool/package_graph.json'));
const versions = new Map(graph.packages.map(p => [p.name, p.version]));
function walk(dir) {
  return fs.readdirSync(dir, {withFileTypes: true}).flatMap(e => e.isDirectory() ? walk(path.join(dir, e.name)) : [path.join(dir, e.name)]);
}
const depfiles = walk(path.join(desktop, '.dart_tool/flutter_build')).filter(p => path.basename(p) === 'kernel_snapshot_program.d');
if (depfiles.length !== 1) throw new Error('Expected one approved compiler input depfile');
const inputs = fs.readFileSync(depfiles[0], 'utf8').replaceAll('\\\\', '\\').toLowerCase();
const native = new Map([
  ['jni', 'dartjni.dll'], ['file_selector_windows', 'file_selector_windows_plugin.dll'],
  ['flutter_secure_storage_windows', 'flutter_secure_storage_windows_plugin.dll'], ['url_launcher_windows', 'url_launcher_windows_plugin.dll'],
]);
const packages = [];
const originals = [];
for (const pkg of config.packages) {
  if (!pkg.rootUri.startsWith('file:')) continue;
  const root = fileURLToPath(pkg.rootUri).replace(/[\\/]$/, '');
  const count = inputs.split(root.toLowerCase() + '\\').length - 1;
  const asset = pkg.name === 'cupertino_icons';
  if (!count && !native.has(pkg.name) && !asset) continue;
  if (verifyRun && !versions.get(pkg.name)) throw new Error(`Missing resolved dependency version: ${pkg.name}`);
  const composition = {package: pkg.name, version: versions.get(pkg.name) ?? `SDK ${evidence.Flutter.frameworkVersion}`,
    compiler_input_occurrences: count, shipped_native_library: native.get(pkg.name) ?? null, shipped_asset: asset};
  if (verifyRun) {
    packages.push(composition);
    continue;
  }
  let files = fs.readdirSync(root, {withFileTypes: true}).filter(e => e.isFile() && /^(license|copying|notice)/i.test(e.name)).map(e => path.join(root, e.name)).sort();
  if (!files.length && pkg.name.startsWith('flutter')) files = ['C:/flutter/LICENSE'];
  const refs = files.map(file => {
    const bytes = fs.readFileSync(file);
    const label = `${pkg.name}/${path.basename(file)}`;
    originals.push({label, bytes});
    return {original: label, sha256: sha(bytes)};
  });
  packages.push({...composition, original_license_files: refs});
  if (pkg.name === 'jni') {
    const bytes = fs.readFileSync(path.join(root, 'third_party/jni.h'));
    originals.push({label: 'jni/third_party/jni.h original attribution', bytes: bytes.subarray(0, bytes.indexOf('*/') + 2)});
  }
}
const noticeBytes = gunzipSync(fs.readFileSync(path.join(release, 'data/flutter_assets/NOTICES.Z')));
const files = walk(release).sort().map(file => {
  const bytes = fs.readFileSync(file);
  return {Path: path.relative(release, file).split(path.sep).join('/'), Length: bytes.length, SHA256: sha(bytes)};
});
function verifyApprovedInventory(files, packages, noticeBytes) {
  const inventoryPath = options['--approved-inventory'];
  const inventoryHash = options['--inventory-sha256'];
  if (!inventoryPath || !/^[0-9A-F]{64}$/.test(inventoryHash ?? '')) {
    throw new Error('Approved inventory and its approval-pinned SHA-256 are required');
  }
  const inventoryBytes = fs.readFileSync(inventoryPath);
  if (sha(inventoryBytes) !== inventoryHash) throw new Error('Approved inventory SHA-256 differs from the approval record');
  const approved = parseJson(inventoryBytes);
  if (approved.source_commit !== evidence.SourceCommit || approved.desktop_version !== desktopVersion ||
      approved.source_archive_sha256 !== evidence.SourceArchiveSHA256 ||
      approved.flutter_engine_revision !== evidence.Flutter.engineRevision) {
    throw new Error('Approved inventory differs from final source, version or Flutter engine');
  }

  const noticeNames = ['THIRD-PARTY-NOTICES.txt', 'COMPONENT-LICENSES.txt', 'FLUTTER-ENGINE-LICENSE.txt'];
  for (const name of noticeNames) {
    const bytes = fs.readFileSync(path.join(path.dirname(inventoryPath), name));
    if (sha(bytes) !== approved.generated_notice_files?.[name]) {
      throw new Error(`Approved notice differs from its inventory: ${name}`);
    }
    if (name === 'THIRD-PARTY-NOTICES.txt' && !noticeBytes.equals(bytes)) {
      throw new Error('Decompressed build NOTICES.Z differs from approved third-party notices');
    }
  }

  const noticePath = 'data/flutter_assets/NOTICES.Z';
  const approvedFiles = new Map(approved.files.map(file => [file.Path, file]));
  if (approvedFiles.size !== approved.files.length || files.length !== approvedFiles.size || !approvedFiles.has(noticePath)) {
    throw new Error('Final Desktop file composition differs from approved inventory');
  }
  for (const file of files) {
    const previous = approvedFiles.get(file.Path);
    if (!previous) throw new Error(`Unexpected final Desktop file: ${file.Path}`);
    // Gzip headers and compression can differ while the reviewed text stays identical.
    if (file.Path !== noticePath && (file.Length !== previous.Length || file.SHA256 !== previous.SHA256)) {
      throw new Error(`Final Desktop file differs from approved inventory: ${file.Path}`);
    }
  }

  const packageIdentity = items => items.map(item => {
    if (typeof item.package !== 'string' || !item.package || typeof item.version !== 'string' || !item.version ||
        typeof item.shipped_asset !== 'boolean' ||
        (item.shipped_native_library !== null && typeof item.shipped_native_library !== 'string')) {
      throw new Error('Invalid dependency evidence in Desktop inventory');
    }
    return JSON.stringify([item.package, item.version, item.shipped_native_library, item.shipped_asset]);
  }).sort();
  const finalPackages = packageIdentity(packages);
  const approvedPackages = packageIdentity(approved.compiler_and_native_packages);
  if (!finalPackages.length || new Set(packages.map(item => item.package)).size !== packages.length ||
      JSON.stringify(finalPackages) !== JSON.stringify(approvedPackages)) {
    throw new Error('Final Desktop dependencies differ from approved inventory');
  }

  const compressedNoticeHash = files.find(file => file.Path === noticePath).SHA256;
  console.log(`FINAL_DESKTOP_INVENTORY=PASS FILES=${files.length} PACKAGES=${packages.length} NOTICES_SHA256=${sha(noticeBytes)} NOTICES_Z_SHA256=${compressedNoticeHash}`);
}

if (verifyRun) {
  verifyApprovedInventory(files, packages, noticeBytes);
} else {
  exportNotices();
}

function exportNotices() {
  originals.push({label: 'Dart SDK/LICENSE', bytes: fs.readFileSync('C:/flutter/bin/cache/dart-sdk/LICENSE')});
  const engine = fs.readFileSync('C:/flutter/bin/cache/pkg/sky_engine/LICENSE');
  fs.mkdirSync(out, {recursive: true});
  fs.writeFileSync(path.join(out, 'FLUTTER-ENGINE-LICENSE.txt'), engine);
  // This file is a byte-for-byte decompression of the bundled original notice.
  fs.writeFileSync(path.join(out, 'THIRD-PARTY-NOTICES.txt'), noticeBytes);
  const parts = [Buffer.from(`Avelri Gestao Desktop ${desktopVersion} - original component license texts\nSourceCommit=${evidence.SourceCommit}\n\n`)];
  for (const {label, bytes} of originals) parts.push(Buffer.from(`\n${'='.repeat(80)}\n${label}\n\n`), bytes);
  fs.writeFileSync(path.join(out, 'COMPONENT-LICENSES.txt'), Buffer.concat(parts));
  const blocks = noticeBytes.toString('utf8').split(/^-{80}\r?$/m);
  const attributions = blocks.map((block, i) => ({block: i + 1, attribution: block.trim().split('\n\n', 1)[0], sha256: sha(Buffer.from(block))}));
  const inventory = {
    source_commit: evidence.SourceCommit, desktop_version: desktopVersion, status: 'DOCUMENTATION_FOR_REVIEW_NOT_COMMERCIAL_RELEASE',
    source_archive_sha256: evidence.SourceArchiveSHA256 ?? null,
    compiled_file_version: evidence.Executable.FileVersion ?? null,
    scope: 'All compiled Release files, native/asset dependencies, compiler-input packages and all bundled notice blocks. Compiler input does not assert retention of every source function after tree shaking. Build/dev-only resolved packages excluded from compiler package inventory.',
    approved_executable_sha256: evidence.Executable.SHA256, files, compiler_and_native_packages: packages,
    flutter_engine_revision: evidence.Flutter.engineRevision, embedded_engine_fonts_icu_and_other_attributions: attributions,
    external_system_requirements: ['Windows x64-compatible', 'Microsoft Visual C++ x64 runtime; approved package 14.52.37029.0, licensing gate unchanged', 'Windows API and UCRT system libraries'],
    jni_note: 'dartjni.dll imports jvm.dll, but the application has no direct import and NativeAssetsManifest has no entries. JVM is not bundled; no Java runtime permission or requirement is inferred.',
    access_agent_in_desktop_release_directory: false,
    branding_assets: {status: 'Existing product assets; no new rights attestation', files: files.filter(f => /branding/.test(f.Path)).map(f => f.Path)},
    original_text_hashes: originals.map(o => ({source: o.label, sha256: sha(o.bytes)})),
    generated_notice_files: Object.fromEntries(fs.readdirSync(out).filter(n => n.endsWith('.txt')).map(n => [n, sha(fs.readFileSync(path.join(out, n)))])),
  };
  fs.writeFileSync(path.join(out, 'inventory.json'), JSON.stringify(inventory, null, 2) + '\n');
  console.log(`SHIPPED_FILES=${files.length}\nCOMPILER_NATIVE_ASSET_PACKAGES=${packages.length}\nORIGINAL_NOTICE_BLOCKS=${blocks.length}\nORIGINAL_NOTICE_BYTES_PRESERVED=${fs.readFileSync(path.join(out, 'THIRD-PARTY-NOTICES.txt')).equals(noticeBytes)}\nOUTPUT=${out}`);
}
