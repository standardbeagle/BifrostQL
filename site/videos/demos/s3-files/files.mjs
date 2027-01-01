// The files this take is about, and the real clients that move them.
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import {spawnSync} from 'node:child_process';
import {runClient, runRefused} from '../../stage/doors.mjs';

const AWS = 'amazon/aws-cli:2.44.10';
const RCLONE = 'rclone/rclone:1.74.0';

export const md5 = (bytes) => crypto.createHash('md5').update(bytes).digest('hex');

// A one-page PDF with these lines of text on it.
export function invoicePdf(lines) {
  const text = `BT /F1 22 Tf 34 TL 24 180 Td ${lines.map((l) => `(${l}) '`).join(' ')} ET`;
  const objects = ['<< /Type /Catalog /Pages 2 0 R >>', '<< /Type /Pages /Kids [3 0 R] /Count 1 >>',
    '<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 200] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>',
    `<< /Length ${text.length} >>\nstream\n${text}\nendstream`, '<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>'];
  let pdf = '%PDF-1.4\n';
  const at = objects.map((o, i) => { const offset = pdf.length; pdf += `${i + 1} 0 obj\n${o}\nendobj\n`; return offset; });
  const xref = pdf.length;
  return Buffer.from(`${pdf}xref\n0 6\n0000000000 65535 f \n${at.map((a) => `${String(a).padStart(10, '0')} 00000 n \n`).join('')}trailer\n<< /Size 6 /Root 1 0 R >>\nstartxref\n${xref}\n%%EOF\n`, 'latin1');
}

// The AWS CLI and rclone from their own images, on the runner's network, both
// at home in `home` (their config files, with this take's keys) and working in
// `desk`. `endpoint`: the S3 address; `keys`: {region: {id, secret}}.
export function clients({home, desk, endpoint, keys}) {
  const put = (rel, text) => { const f = path.join(home, rel); fs.mkdirSync(path.dirname(f), {recursive: true}); fs.writeFileSync(f, text, {mode: 0o600}); };
  put('.aws/config', Object.keys(keys).map((r) => `[profile ${r}]\nregion = us-east-1\n`).join(''));
  put('.aws/credentials', Object.entries(keys).map(([r, k]) => `[${r}]\naws_access_key_id = ${k.id}\naws_secret_access_key = ${k.secret}\n`).join(''));
  const conf = ({id, secret}) => `[shop]
type = s3
provider = Other
access_key_id = ${id}
secret_access_key = ${secret}
region = us-east-1
endpoint = ${endpoint}
force_path_style = true
list_version = 2
no_check_bucket = true
`;
  put('.config/rclone/rclone.conf', conf(keys.west));
  for (const image of [AWS, RCLONE]) {
    const pull = spawnSync('docker', ['pull', '-q', image], {encoding: 'utf8', timeout: 300000});
    if (pull.status !== 0) throw new Error(`docker pull ${image}: ${pull.stderr}`);
  }
  const client = (name, image) => (args, {refused = false} = {}) => (refused ? runRefused : runClient)(`${name} ${args}`, 'docker',
    ['run', '--rm', '--network', 'host', '--memory', '512m', '--user', `${process.getuid()}:${process.getgid()}`, '-e', 'HOME=/home/shop', '-e', 'AWS_ENDPOINT_URL',
      '-v', `${home}:/home/shop`, '-v', `${desk}:/desk`, '-w', '/desk', image, ...args.replace(/\\\n/g, ' ').split(/\s+/)],
    {env: {AWS_ENDPOINT_URL: endpoint}});
  return {
    aws: client('aws', AWS), rclone: client('rclone', RCLONE),
    inDesk: (cmd) => runClient(cmd, 'bash', ['-c', `cd "$DESK" && ${cmd}`], {env: {DESK: desk}}),
    rcloneConf: fs.readFileSync(path.join(home, '.config/rclone/rclone.conf'), 'utf8').replace(/^(access_key_id|secret_access_key) = .*$/gm, '$1 = ••••••••••••'),
  };
}

// The first page of a PDF, drawn from the file itself (poppler).
export function drawPdf(file) {
  const r = spawnSync('pdftoppm', ['-png', '-r', '216', '-singlefile', file], {maxBuffer: 32 << 20});
  if (r.status !== 0 || !r.stdout.length) throw new Error(`pdftoppm ${path.basename(file)}: ${r.stderr || r.error?.message}`);
  return r.stdout;
}
