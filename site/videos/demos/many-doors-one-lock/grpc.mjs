// grpcurl, for one take: one container per command, on the runner's network.
// The login's bearer token reaches it through its environment, so the command the
// film shows is the whole one and holds no token.
import {spawnSync} from 'node:child_process';
import {runClient} from '../../stage/doors.mjs';

const IMAGE = 'fullstorydev/grpcurl:v1.9.3';

// (user, {method, data, jq}) → {cmd, out}; `out` is what grpcurl
// printed. `jq` is the filter its output goes through, a row a line, when it has
// one. A failure stops the take.
export function grpcurl({port, tokens}) {
  const pull = spawnSync('docker', ['pull', '-q', IMAGE], {encoding: 'utf8', timeout: 300000});
  if (pull.status !== 0) throw new Error(`docker pull ${IMAGE}: ${pull.stderr}`);
  return (user, {method, data, jq}) => {
    const token = user.toUpperCase(), header = `authorization: Bearer \${${token}}`; // WEST, as in -H 'authorization: Bearer ${WEST}'
    const given = data ? ['-d', data] : [], to = [`127.0.0.1:${port}`, method];
    const {out} = runClient(method, 'docker', ['run', '--rm', '-i', '--network', 'host', '--memory', '200m', '-e', token, IMAGE,
      '-plaintext', '-expand-headers', '-H', header, ...given, ...to], {env: {[token]: tokens[user]}});
    return {cmd: [`grpcurl -plaintext -expand-headers -H '${header}'`, [...(data ? [`-d '${data}'`] : []), ...to].join(' '), ...(jq ? [`| jq -c '${jq}'`] : [])].join(' \\\n    '),
      out: jq ? runClient('jq', 'jq', ['-c', jq], {input: out}).out : out};
  };
}
