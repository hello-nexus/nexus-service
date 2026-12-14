#!/usr/bin/env node
// Signs a Nexus Linux release tarball with an ECDSA P-256 private key (PKCS8 PEM).
// Output: <file>.sig (or --output <path>) containing standard base64 IEEE P1363 (r||s).
//
// The message format must match Nexus.Service.Update.UpdateSignature.Message byte for byte:
//   nexus-release-signature-v1\n<version>\n<asset-filename>\n<lowercase-sha256>
//
// Usage:
//   LINUX_UPDATE_SIGNING_KEY="$(cat key.pem)" \
//     node installer/linux/sign-release.mjs --version v3.1.14 --file installer/output/Nexus-Linux-x64.tar.gz
//
//   node installer/linux/sign-release.mjs --version v3.1.14 --file Nexus-Linux-x64.tar.gz --key-file key.pem
//   node installer/linux/sign-release.mjs --print-spki --key-file key.pem

import { createHash, createPrivateKey, createPublicKey, createSign, createVerify } from 'node:crypto';
import { readFileSync, writeFileSync } from 'node:fs';
import { basename } from 'node:path';

const SIGNATURE_DOMAIN = 'nexus-release-signature-v1';

function parseArgs(argv) {
  const args = {};
  for (let i = 0; i < argv.length; i++) {
    const arg = argv[i];
    if (arg === '--print-spki') {
      args.printSpki = true;
    } else if (arg === '--version' || arg === '--file' || arg === '--output' || arg === '--key-file' || arg === '--asset-name') {
      const val = argv[++i];
      if (!val || val.startsWith('--')) {
        throw new Error(`Missing value for ${arg}`);
      }
      args[arg.slice(2)] = val;
    } else {
      throw new Error(`Unknown argument: ${arg}`);
    }
  }
  return args;
}

function loadPrivateKey(keyFile) {
  const raw = keyFile ? readFileSync(keyFile, 'utf8') : (process.env.LINUX_UPDATE_SIGNING_KEY ?? '');
  if (!raw.trim()) {
    throw new Error('LINUX_UPDATE_SIGNING_KEY is not set (or pass --key-file <pem>).');
  }
  const key = createPrivateKey(raw.replace(/\\n/g, '\n'));
  if (key.asymmetricKeyType !== 'ec' || key.asymmetricKeyDetails?.namedCurve !== 'prime256v1') {
    throw new Error(`Expected ECDSA P-256 (prime256v1) private key, got ${key.asymmetricKeyType}/${key.asymmetricKeyDetails?.namedCurve ?? 'unknown'}.`);
  }
  return key;
}

function main() {
  const args = parseArgs(process.argv.slice(2));
  const privateKey = loadPrivateKey(args['key-file']);
  const publicKey = createPublicKey(privateKey);

  if (args.printSpki) {
    const spkiDer = publicKey.export({ type: 'spki', format: 'der' });
    process.stdout.write(spkiDer.toString('base64') + '\n');
    return;
  }

  const version = args.version;
  const filePath = args.file;
  if (!version || !filePath) {
    throw new Error('Usage: sign-release.mjs --version <vX.Y.Z> --file <tarball> [--output <sig>] [--key-file <pem>]');
  }
  if (!/^v[0-9A-Za-z.-]+$/.test(version)) {
    throw new Error(`Invalid version tag: ${version}`);
  }

  const assetName = args['asset-name'] || basename(filePath);
  if (/[\r\n]/.test(assetName)) {
    throw new Error(`Invalid asset name: ${assetName}`);
  }
  const outPath = args.output || `${filePath}.sig`;

  const fileBytes = readFileSync(filePath);
  const sha256 = createHash('sha256').update(fileBytes).digest('hex').toLowerCase();
  const message = `${SIGNATURE_DOMAIN}\n${version}\n${assetName}\n${sha256}`;

  const signature = createSign('SHA256')
    .update(message, 'utf8')
    .sign({ key: privateKey, dsaEncoding: 'ieee-p1363' });

  const ok = createVerify('SHA256')
    .update(message, 'utf8')
    .verify({ key: publicKey, dsaEncoding: 'ieee-p1363' }, signature);

  if (!ok) {
    throw new Error('Self-verification of generated signature failed.');
  }

  const b64 = signature.toString('base64');
  writeFileSync(outPath, `${b64}\n`, 'utf8');
  console.log(`Signed ${assetName} (${version}, sha256=${sha256}) -> ${outPath}`);
}

try {
  main();
} catch (err) {
  console.error(`error: ${err instanceof Error ? err.message : String(err)}`);
  process.exit(1);
}
